package org.avatarstar.android;

import java.io.IOException;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.Map;

/** Collision triangles cooked by the desktop PDE level's AddPhysx resource. */
final class PdeCollision {
    private static final float CELL_SIZE = 4f;
    private static final int INDICES_8 = 8, INDICES_16 = 16;
    private final Map<Long, ArrayList<Integer>> cells = new HashMap<>();
    private final ArrayList<Integer> large = new ArrayList<>();
    private final float[] vertices;
    private final int[] indices;

    PdeCollision(byte[] data, float x, float y, float z, float[] rotation) throws IOException {
        ByteBuffer input = ByteBuffer.wrap(data).order(ByteOrder.LITTLE_ENDIAN);
        if (input.remaining() >= 4 && input.getInt(0) != 0x0153584e) input.position(4);
        if (input.remaining() < 36 || input.getInt() != 0x0153584e || input.getInt() != 0x4853454d)
            throw new IOException("Invalid PDE PhysX mesh header");
        input.getInt(); // SDK version.
        int flags = input.getInt();
        input.position(input.position() + 12); // Cooking parameters.
        int vertexCount = input.getInt(), faceCount = input.getInt();
        int indexWidth = (flags & INDICES_8) != 0 ? 1 : (flags & INDICES_16) != 0 ? 2 : 4;
        if (vertexCount <= 0 || faceCount <= 0 || vertexCount * 12L + faceCount * 3L * indexWidth > input.remaining())
            throw new IOException("Invalid PDE PhysX mesh counts");
        vertices = new float[vertexCount * 3];
        for (int i = 0; i < vertices.length; i += 3) {
            float px = input.getFloat(), py = input.getFloat(), pz = input.getFloat();
            vertices[i] = x + (rotation == null ? px : rotation[0] * px + rotation[1] * py + rotation[2] * pz);
            vertices[i + 1] = y + (rotation == null ? py : rotation[3] * px + rotation[4] * py + rotation[5] * pz);
            vertices[i + 2] = z + (rotation == null ? pz : rotation[6] * px + rotation[7] * py + rotation[8] * pz);
            for (int axis = 0; axis < 3; axis++) {
                if (!Float.isFinite(vertices[i + axis]) || Math.abs(vertices[i + axis]) > 100_000)
                    throw new IOException("Invalid PDE PhysX mesh coordinate");
            }
        }
        indices = new int[faceCount * 3];
        for (int i = 0; i < indices.length; i++) {
            int index = switch (indexWidth) {
                case 1 -> Byte.toUnsignedInt(input.get());
                case 2 -> Short.toUnsignedInt(input.getShort());
                default -> input.getInt();
            };
            if (index < 0 || index >= vertexCount) throw new IOException("Invalid PDE PhysX triangle index");
            indices[i] = index * 3;
        }
        for (int face = 0; face < indices.length; face += 3) {
            int a = indices[face], b = indices[face + 1], c = indices[face + 2];
            int x0 = cell(Math.min(vertices[a], Math.min(vertices[b], vertices[c])));
            int x1 = cell(Math.max(vertices[a], Math.max(vertices[b], vertices[c])));
            int z0 = cell(Math.min(vertices[a + 2], Math.min(vertices[b + 2], vertices[c + 2])));
            int z1 = cell(Math.max(vertices[a + 2], Math.max(vertices[b + 2], vertices[c + 2])));
            if ((x1 - x0 + 1L) * (z1 - z0 + 1) > 36) {
                large.add(face);
                continue;
            }
            for (int cx = x0; cx <= x1; cx++) {
                for (int cz = z0; cz <= z1; cz++) cells.computeIfAbsent(key(cx, cz), k -> new ArrayList<>()).add(face);
            }
        }
    }

    float trace(float x, float y, float z, float dx, float dy, float dz, float closest) {
        closest = traceFaces(large, x, y, z, dx, dy, dz, closest);
        float endX = x + dx * closest, endZ = z + dz * closest;
        int x1 = cell(Math.max(x, endX)), z1 = cell(Math.max(z, endZ));
        for (int cx = cell(Math.min(x, endX)); cx <= x1; cx++) {
            for (int cz = cell(Math.min(z, endZ)); cz <= z1; cz++) {
                var faces = cells.get(key(cx, cz));
                if (faces != null) closest = traceFaces(faces, x, y, z, dx, dy, dz, closest);
            }
        }
        return closest;
    }

    private float traceFaces(ArrayList<Integer> faces, float x, float y, float z, float dx, float dy, float dz, float closest) {
        for (int face : faces) {
            int a = indices[face], b = indices[face + 1], c = indices[face + 2];
            float ax = vertices[a], ay = vertices[a + 1], az = vertices[a + 2];
            float ux = vertices[b] - ax, uy = vertices[b + 1] - ay, uz = vertices[b + 2] - az;
            float vx = vertices[c] - ax, vy = vertices[c + 1] - ay, vz = vertices[c + 2] - az;
            float px = dy * vz - dz * vy, py = dz * vx - dx * vz, pz = dx * vy - dy * vx;
            float determinant = ux * px + uy * py + uz * pz;
            if (Math.abs(determinant) < .00001f) continue;
            float tx = x - ax, ty = y - ay, tz = z - az;
            float u = (tx * px + ty * py + tz * pz) / determinant;
            if (u < 0 || u > 1) continue;
            float qx = ty * uz - tz * uy, qy = tz * ux - tx * uz, qz = tx * uy - ty * ux;
            float v = (dx * qx + dy * qy + dz * qz) / determinant;
            if (v < 0 || u + v > 1) continue;
            float hit = (vx * qx + vy * qy + vz * qz) / determinant;
            if (hit > .0001f && hit < closest) closest = hit;
        }
        return closest;
    }

    private static int cell(float value) { return (int) Math.floor(value / CELL_SIZE); }
    private static long key(int x, int z) { return ((long) x << 32) | Integer.toUnsignedLong(z); }
}
