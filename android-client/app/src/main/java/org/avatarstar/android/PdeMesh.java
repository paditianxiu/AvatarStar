package org.avatarstar.android;

import java.io.IOException;
import java.nio.BufferUnderflowException;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.FloatBuffer;
import java.nio.ShortBuffer;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.List;

/** Packed MeshResource and material streams, as stored in AvatarStar's decoded mesh caches. */
final class PdeMesh {
    static final int FLOATS_PER_VERTEX = 8;
    record Skin(String[] joints, byte[] indices, float[] weights) {}
    record Primitive(FloatBuffer vertices, ShortBuffer indices, String colorMap, String maskMap, Skin skin, FloatBuffer lightUv, String lightMap, int blend) {}

    static List<Primitive> decode(byte[] data) throws IOException {
        ByteBuffer input = ByteBuffer.wrap(data).order(ByteOrder.LITTLE_ENDIAN);
        try {
            require(input.getInt() == 256);
            int type = input.getInt();
            String[] joints = null;
            if (type == 1) {
                skip(input, 24);
            } else if (type == 2) {
                joints = new String[bounded(input.getInt(), 512)];
                for (int joint = 0; joint < joints.length; joint++) joints[joint] = string(input);
                skip(input, 24 * bounded(input.getInt(), 512));
            } else {
                throw new IOException("Unsupported PDE mesh type " + type);
            }
            int count = bounded(input.getInt(), 512);
            List<Primitive> primitives = new ArrayList<>(count);
            for (int part = 0; part < count; part++) {
                int triangles = bounded(input.getInt(), 1_000_000);
                int vertices = bounded(input.getInt(), 65_536);
                skip(input, 8); // Layer and culling.
                int blend = input.getInt();
                boolean visible = input.get() != 0;
                input.getInt(); // AvatarStar adds a field before the vertex stream.
                int stride = type == 1 ? 52 : 64;
                int size = input.getInt();
                require(size == stride * vertices);
                ByteBuffer stream = slice(input, size);
                int uv = type == 1 ? 36 : 56;
                FloatBuffer decoded = ByteBuffer.allocateDirect(vertices * FLOATS_PER_VERTEX * Float.BYTES)
                        .order(ByteOrder.nativeOrder()).asFloatBuffer();
                byte[] jointIndices = joints == null ? null : new byte[vertices * 4];
                float[] weights = joints == null ? null : new float[vertices * 4];
                for (int vertex = 0; vertex < vertices; vertex++) {
                    int start = vertex * stride;
                    for (int axis = 0; axis < 3; axis++) {
                        float position = stream.getFloat(start + axis * 4);
                        require(Float.isFinite(position));
                        decoded.put(position);
                    }
                    for (int axis = 0; axis < 3; axis++) decoded.put(half(stream.getShort(start + 12 + axis * 2)));
                    decoded.put(half(stream.getShort(start + uv)));
                    decoded.put(half(stream.getShort(start + uv + 2)));
                    if (joints != null) {
                        for (int influence = 0; influence < 4; influence++) {
                            int index = vertex * 4 + influence;
                            jointIndices[index] = stream.get(start + 36 + influence);
                            weights[index] = stream.getFloat(start + 40 + 4 * influence);
                            require(Float.isFinite(weights[index]));
                            require(weights[index] == 0 || Byte.toUnsignedInt(jointIndices[index]) < joints.length);
                        }
                    }
                }
                decoded.flip();
                int indexBytes = input.getInt();
                require(indexBytes == triangles * 12 || indexBytes == triangles * 6);
                ByteBuffer indexStream = slice(input, indexBytes);
                boolean wideIndices = indexBytes == triangles * 12;
                ShortBuffer indices = ByteBuffer.allocateDirect(triangles * 6).order(ByteOrder.nativeOrder()).asShortBuffer();
                while (indexStream.hasRemaining()) {
                    int index = wideIndices ? indexStream.getInt() : Short.toUnsignedInt(indexStream.getShort());
                    require(index >= 0 && index < vertices);
                    indices.put((short) index);
                }
                indices.flip();
                String colorMap = null, maskMap = null, lightMap = null;
                if (input.get() != 0) {
                    skipStrings(input); // Direct3D vertex and pixel shaders.
                    skipStrings(input);
                    skipUniforms(input);
                    skipUniforms(input);
                    int passes = bounded(input.getInt(), 128);
                    for (int pass = 0; pass < passes; pass++) {
                        int uniforms = bounded(input.getInt(), 128);
                        for (int uniform = 0; uniform < uniforms; uniform++) {
                            String name = string(input);
                            String value = string(input);
                            if (name.equalsIgnoreCase("ColorMap")
                                    || (colorMap == null && name.equalsIgnoreCase("ColorMap4"))) colorMap = value;
                            if (maskMap == null && name.equalsIgnoreCase("MaskMap")) maskMap = value;
                            if (lightMap == null && name.equalsIgnoreCase("LightMap")) lightMap = value;
                        }
                    }
                }
                input.getInt(); // Collision mode.
                if (visible && indexBytes > 0) {
                    Skin skin = joints == null ? null : new Skin(joints, jointIndices, weights);
                    FloatBuffer lightUv = null;
                    if (type == 1 && lightMap != null) {
                        lightUv = ByteBuffer.allocateDirect(vertices * 2 * Float.BYTES)
                                .order(ByteOrder.nativeOrder()).asFloatBuffer();
                        for (int vertex = 0; vertex < vertices; vertex++) {
                            lightUv.put(half(stream.getShort(vertex * stride + 40)));
                            lightUv.put(half(stream.getShort(vertex * stride + 42)));
                        }
                        lightUv.flip();
                    }
                    primitives.add(new Primitive(decoded, indices, colorMap, maskMap, skin, lightUv, lightMap, blend));
                }
            }
            skip(input, 4 * bounded(input.getInt(), 4096));
            require(!input.hasRemaining());
            return primitives;
        } catch (BufferUnderflowException | IndexOutOfBoundsException error) {
            throw new IOException("Truncated PDE mesh", error);
        }
    }

    private static float half(short encoded) {
        int mantissa = encoded & 1023;
        int exponent = (encoded >>> 10) & 31;
        if (exponent == 31) return 0f;
        float number = exponent == 0 ? Math.scalb((float) mantissa, -24)
                : Math.scalb(1f + mantissa / 1024f, exponent - 15);
        return encoded < 0 ? -number : number;
    }

    private static void skipStrings(ByteBuffer input) throws IOException {
        int count = bounded(input.getInt(), 512);
        for (int i = 0; i < count; i++) skip(input, bounded(input.getInt(), 4096));
    }

    private static void skipUniforms(ByteBuffer input) throws IOException {
        int passes = bounded(input.getInt(), 128);
        for (int pass = 0; pass < passes; pass++) {
            int uniforms = bounded(input.getInt(), 128);
            for (int i = 0; i < uniforms; i++) {
                skip(input, bounded(input.getInt(), 4096));
                skip(input, 4 * bounded(input.getInt(), 4096));
            }
        }
    }

    private static String string(ByteBuffer input) throws IOException {
        byte[] name = new byte[bounded(input.getInt(), 4096)];
        input.get(name);
        return new String(name, StandardCharsets.UTF_8);
    }

    private static ByteBuffer slice(ByteBuffer input, int length) throws IOException {
        ByteBuffer bytes = input.slice().order(ByteOrder.LITTLE_ENDIAN);
        skip(input, length);
        bytes.limit(length);
        return bytes;
    }

    private static void skip(ByteBuffer input, int length) throws IOException {
        require(length >= 0 && length <= input.remaining());
        input.position(input.position() + length);
    }

    private static int bounded(int value, int maximum) throws IOException {
        require(value >= 0 && value <= maximum);
        return value;
    }

    private static void require(boolean condition) throws IOException {
        if (!condition) throw new IOException("Invalid PDE mesh stream");
    }
}
