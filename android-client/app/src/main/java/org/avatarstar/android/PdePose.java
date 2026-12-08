package org.avatarstar.android;

import android.opengl.Matrix;

import java.io.IOException;
import java.nio.BufferUnderflowException;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.FloatBuffer;
import java.nio.charset.StandardCharsets;
import java.util.HashMap;
import java.util.Map;

/** Reads the original Skeleton and AnimationTrack caches and applies their joint palette. */
final class PdePose {
    private static final int STRIDE = PdeMesh.FLOATS_PER_VERTEX;
    private static final int COMPONENTS = 7;
    private static final int FRAME_RATE = 96;
    private final int[] parents;
    private final boolean[] upperBody;
    private final Map<String, Integer> jointIds = new HashMap<>();
    private final float[][] bindLocal;
    private final float[][] bindInverse;
    private final float[][] world;
    private final float[][] palette;
    private final float[][] tracks;
    private final float[] sample = new float[COMPONENTS];
    private final float[] local = new float[16];
    private int frames;

    PdePose(byte[] skeleton, byte[] animation) throws IOException {
        try {
            ByteBuffer input = stream(skeleton, 0x600);
            int count = bounded(input.getInt(), 1, 1024);
            parents = new int[count];
            upperBody = new boolean[count];
            bindLocal = new float[count][COMPONENTS];
            bindInverse = new float[count][16];
            world = new float[count][16];
            palette = new float[count][16];
            tracks = new float[count][];
            for (int joint = 0; joint < count; joint++) {
                parents[joint] = bounded(input.getInt(), -1, joint - 1);
                String name = string(input);
                jointIds.put(name, joint);
                upperBody[joint] = name.equals("back_a") || name.endsWith("_rig_back_a")
                        || name.startsWith("handweapon_") || name.startsWith("wristIK_")
                        || parents[joint] >= 0 && upperBody[parents[joint]];
            }
            if (input.getInt() != count) throw new IOException("PDE skeleton bind pose count");
            for (int joint = 0; joint < count; joint++) {
                for (int i = 0; i < COMPONENTS; i++) bindLocal[joint][i] = finite(input.getFloat());
                accumulate(joint, bindLocal[joint]);
                if (!Matrix.invertM(bindInverse[joint], 0, world[joint], 0)) {
                    throw new IOException("Singular PDE bind transform");
                }
            }
            if (animation == null) frames = 1;
            else readTrack(animation);
        } catch (BufferUnderflowException error) {
            throw new IOException("Truncated PDE skeleton or animation", error);
        }
    }

    private void readTrack(byte[] animation) throws IOException {
        ByteBuffer input = stream(animation, 0x500);
        int count = bounded(input.getInt(), 1, 1024);
        for (int i = 0; i < count; i++) {
            Integer joint = jointIds.get(string(input));
            int frameCount = bounded(input.getInt(), 1, 20000);
            int components = input.getInt();
            if (components != frameCount * COMPONENTS || components > input.remaining() / Float.BYTES) {
                throw new IOException("PDE animation track data length");
            }
            if (joint == null) {
                input.position(input.position() + components * Float.BYTES);
                continue;
            }
            float[] track = new float[components];
            for (int index = 0; index < components; index++) track[index] = finite(input.getFloat());
            tracks[joint] = track;
            frames = Math.max(frames, frameCount);
        }
        if (frames == 0) throw new IOException("PDE animation has no tracks for this skeleton");
    }

    long durationMillis() { return Math.max(1, (frames - 1) * 1000L / FRAME_RATE); }

    void evaluate(long elapsedMillis) {
        evaluateFrame(frameAt(elapsedMillis, true));
    }

    int frameAt(long elapsedMillis, boolean loop) {
        long index = Math.max(0, elapsedMillis) * FRAME_RATE / 1000;
        return (int) (loop ? index % Math.max(1, frames - 1) : Math.min(index, frames - 1));
    }

    void evaluateFrame(int frame) { evaluateFrame(frame, null, 0); }

    void evaluateFrame(int frame, PdePose overlay, int overlayFrame) {
        for (int joint = 0; joint < parents.length; joint++) {
            boolean useOverlay = overlay != null && upperBody[joint] && overlay.tracks[joint] != null;
            float[] track = (useOverlay ? overlay : this).tracks[joint];
            if (track == null) {
                accumulate(joint, bindLocal[joint]);
            } else {
                int start = Math.min(useOverlay ? overlayFrame : frame, track.length / COMPONENTS - 1) * COMPONENTS;
                System.arraycopy(track, start, sample, 0, COMPONENTS);
                accumulate(joint, sample);
            }
            Matrix.multiplyMM(palette[joint], 0, world[joint], 0, bindInverse[joint], 0);
        }
    }

    float[] jointPoint(String name, float x, float y, float z) {
        Integer index = jointIds.get(name);
        if (index == null) return null;
        float[] matrix = world[index];
        return new float[]{matrix[0] * x + matrix[4] * y + matrix[8] * z + matrix[12],
                matrix[1] * x + matrix[5] * y + matrix[9] * z + matrix[13],
                matrix[2] * x + matrix[6] * y + matrix[10] * z + matrix[14]};
    }

    /** Weapon meshes have a fixed bind mesh. Wings can animate locally before mounting. */
    static final class RigidTransform {
        private final FloatBuffer animatedInput, output;
        private final float[] rest, transformed;

        RigidTransform(FloatBuffer source, FloatBuffer output, boolean animated) {
            this.output = output.duplicate();
            FloatBuffer input = source.duplicate();
            rest = new float[input.limit()];
            transformed = new float[rest.length];
            animatedInput = animated ? input : null;
            read(input);
        }

        void attach(PdePose pose, String socket) {
            Integer joint = pose.jointIds.get(socket);
            if (joint == null) return;
            float[] matrix = pose.world[joint];
            for (int i = 0; i < rest.length; i += STRIDE) {
                float x = rest[i], y = rest[i + 1], z = rest[i + 2];
                rotate(i, matrix, x, y, z);
                for (int axis = 0; axis < 3; axis++) transformed[i + axis] += matrix[12 + axis];
                rotate(i + 3, matrix, rest[i + 3], rest[i + 4], rest[i + 5]);
            }
            write();
        }

        // Independent wings are authored relative to the mount, with avatar axes at rest.
        void mountBack(PdePose pose) {
            if (animatedInput != null) read(animatedInput);
            int joint = pose.jointIds.getOrDefault("back_a", 0);
            float[] rotation = pose.palette[joint], anchor = pose.world[joint];
            for (int i = 0; i < rest.length; i += STRIDE) {
                float x = rest[i], y = rest[i + 1], z = rest[i + 2] - .18f;
                for (int axis = 0; axis < 3; axis++) {
                    transformed[i + axis] = anchor[12 + axis]
                            + rotation[axis] * x + rotation[4 + axis] * y + rotation[8 + axis] * z;
                }
                rotate(i + 3, rotation, rest[i + 3], rest[i + 4], rest[i + 5]);
            }
            write();
        }

        private void rotate(int i, float[] matrix, float x, float y, float z) {
            for (int axis = 0; axis < 3; axis++) {
                transformed[i + axis] = matrix[axis] * x + matrix[axis + 4] * y + matrix[axis + 8] * z;
            }
        }

        private void read(FloatBuffer input) {
            input.position(0);
            input.get(rest);
            for (int i = 0; i < rest.length; i += STRIDE) {
                transformed[i + 6] = rest[i + 6];
                transformed[i + 7] = rest[i + 7];
            }
        }

        private void write() {
            output.position(0);
            output.put(transformed);
        }
    }

    int[] resolve(PdeMesh.Skin skin) {
        String[] names = skin.joints();
        int[] joints = new int[names.length];
        for (int i = 0; i < names.length; i++) {
            Integer joint = jointIds.get(names[i]);
            joints[i] = joint == null ? -1 : joint;
        }
        return joints;
    }

    /** Resolve the bind pose and blend indices once, then upload each finished pose in one bulk copy. */
    static final class Skinning {
        private final float[] rest, posed;
        private final FloatBuffer output;
        private final int[] influenceStart, paletteIndex;
        private final float[] weight, weightSum;

        Skinning(PdeMesh.Primitive part, int[] joints, FloatBuffer output) {
            this.output = output.duplicate();
            rest = new float[part.vertices().limit()];
            FloatBuffer verticesIn = part.vertices().duplicate();
            verticesIn.position(0);
            verticesIn.get(rest);
            posed = rest.clone(); // UVs never change during deformation.
            int vertices = rest.length / STRIDE;
            influenceStart = new int[vertices + 1];
            paletteIndex = new int[vertices * 4];
            weight = new float[paletteIndex.length];
            weightSum = new float[vertices];
            var skin = part.skin();
            int active = 0;
            for (int vertex = 0; vertex < vertices; vertex++) {
                for (int blend = vertex * 4; blend < vertex * 4 + 4; blend++) {
                    float amount = skin.weights()[blend];
                    if (amount <= 0) continue;
                    int joint = joints[Byte.toUnsignedInt(skin.indices()[blend])];
                    if (joint < 0) continue;
                    weight[active] = amount;
                    paletteIndex[active++] = joint;
                    weightSum[vertex] += amount;
                }
                influenceStart[vertex + 1] = active;
            }
        }

        void deform(PdePose pose) {
            float[][] palette = pose.palette;
            for (int vertex = 0, base = 0; base < rest.length; vertex++, base += STRIDE) {
                float sum = weightSum[vertex];
                if (!(sum > 0)) continue;
                float x = rest[base], y = rest[base + 1], z = rest[base + 2];
                float nx = rest[base + 3], ny = rest[base + 4], nz = rest[base + 5];
                float px = 0, py = 0, pz = 0, dx = 0, dy = 0, dz = 0;
                for (int blend = influenceStart[vertex]; blend < influenceStart[vertex + 1]; blend++) {
                    float amount = weight[blend];
                    float[] m = palette[paletteIndex[blend]];
                    px += amount * (m[0] * x + m[4] * y + m[8] * z + m[12]);
                    py += amount * (m[1] * x + m[5] * y + m[9] * z + m[13]);
                    pz += amount * (m[2] * x + m[6] * y + m[10] * z + m[14]);
                    dx += amount * (m[0] * nx + m[4] * ny + m[8] * nz);
                    dy += amount * (m[1] * nx + m[5] * ny + m[9] * nz);
                    dz += amount * (m[2] * nx + m[6] * ny + m[10] * nz);
                }
                posed[base] = px / sum;
                posed[base + 1] = py / sum;
                posed[base + 2] = pz / sum;
                posed[base + 3] = dx / sum;
                posed[base + 4] = dy / sum;
                posed[base + 5] = dz / sum;
            }
            output.position(0);
            output.put(posed);
        }
    }

    private void accumulate(int joint, float[] transform) {
        float x = transform[3], y = transform[4], z = transform[5], w = transform[6];
        float lengthSq = x * x + y * y + z * z + w * w;
        float scale = lengthSq > 0 ? 2 / lengthSq : 0;
        float xx = scale * x * x, xy = scale * x * y, xz = scale * x * z, xw = scale * x * w;
        float yy = scale * y * y, yz = scale * y * z, yw = scale * y * w;
        float zz = scale * z * z, zw = scale * z * w;
        local[0] = 1 - yy - zz; local[4] = xy - zw;     local[8] = xz + yw;
        local[1] = xy + zw;     local[5] = 1 - xx - zz; local[9] = yz - xw;
        local[2] = xz - yw;     local[6] = yz + xw;     local[10] = 1 - xx - yy;
        local[12] = transform[0]; local[13] = transform[1]; local[14] = transform[2]; local[15] = 1;
        int parent = parents[joint];
        if (parent < 0) System.arraycopy(local, 0, world[joint], 0, 16);
        else Matrix.multiplyMM(world[joint], 0, world[parent], 0, local, 0);
    }

    private static ByteBuffer stream(byte[] bytes, int type) throws IOException {
        if (bytes == null || bytes.length < 8) throw new IOException("Missing PDE rig cache");
        ByteBuffer stream = ByteBuffer.wrap(bytes).order(ByteOrder.LITTLE_ENDIAN);
        if (stream.getInt() != type) throw new IOException("Unexpected PDE rig resource type");
        return stream;
    }

    private static String string(ByteBuffer source) throws IOException {
        byte[] bytes = new byte[bounded(source.getInt(), 0, 256)];
        source.get(bytes);
        return new String(bytes, StandardCharsets.UTF_8);
    }

    private static float finite(float value) throws IOException {
        if (!Float.isFinite(value)) throw new IOException("Non-finite PDE transform component");
        return value;
    }

    private static int bounded(int value, int lower, int upper) throws IOException {
        if (value < lower || value > upper) throw new IOException("Invalid PDE rig field " + value);
        return value;
    }
}
