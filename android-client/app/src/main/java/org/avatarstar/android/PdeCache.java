package org.avatarstar.android;

import java.io.IOException;
import java.util.Arrays;

/** Decodes the texture/script payload of the engine's .cache container. */
final class PdeCache {
    private static final int PAYLOAD_METADATA = 8;
    private static final int MAX_DECOMPRESSED = 64 * 1024 * 1024;

    static int le32(byte[] data, int offset) {
        return le16(data, offset) | (le16(data, offset + 2) << 16);
    }

    static int le16(byte[] data, int offset) {
        return (data[offset] & 255) | ((data[offset + 1] & 255) << 8);
    }

    static byte[] decode(byte[] cache) throws IOException { return decode(cache, false); }

    static byte[] decode(byte[] cache, boolean keepResourceHeader) throws IOException {
        int skip = keepResourceHeader ? 0 : PAYLOAD_METADATA;
        require(cache.length >= 12);
        int dependencies = le32(cache, 8);
        int offset = 12;
        require(dependencies >= 0 && dependencies <= (cache.length - offset) / 12);
        for (int index = 0; index < dependencies; index++) {
            require(offset <= cache.length - 12);
            int size = le32(cache, offset);
            require(size >= 0 && size <= cache.length - offset - 12);
            offset += 12 + size;
        }
        require(offset <= cache.length - 13);
        int mode = cache[offset + 12] & 255;
        if (mode == 0x6e) {
            require(offset <= cache.length - 29);
            return Arrays.copyOfRange(cache, offset + 21 + skip, cache.length);
        }
        int size;
        int start;
        if (mode == 0x6f) {
            require(offset <= cache.length - 21);
            size = le32(cache, offset + 17);
            start = offset + 21;
        } else if (mode == 0x6d) {
            require(offset <= cache.length - 15);
            size = cache[offset + 14] & 255;
            start = offset + 15;
        } else {
            throw new IOException(String.format("不支持的 PDE 缓存标记 0x%02x", mode));
        }
        require(size >= PAYLOAD_METADATA && size <= MAX_DECOMPRESSED);
        byte[] decoded = inflate(cache, start, size);
        return Arrays.copyOfRange(decoded, skip, decoded.length);
    }

    private static byte[] inflate(byte[] data, int read, int size) throws IOException {
        byte[] output = new byte[size];
        int flags = 1;
        int written = 0;
        boolean literalTail = false;
        while (written < size) {
            if (flags == 1) {
                require(read <= data.length - 4);
                flags = le32(data, read);
                require(flags < 0);
                read += 4;
            }
            require(read < data.length);
            if ((flags & 1) == 0 && written >= size - 10) literalTail = true;
            if (literalTail || (flags & 1) == 0) {
                output[written++] = data[read++];
            } else {
                int token = data[read] & 255;
                int width = switch (token & 3) {
                    case 0 -> 1;
                    case 3 -> (token & 127) == 3 ? 4 : 3;
                    default -> 2;
                };
                require(read <= data.length - width);
                for (int index = 1; index < width; index++) {
                    token |= (data[read + index] & 255) << (8 * index);
                }
                read += width;
                int distance;
                int count;
                switch (token & 3) {
                    case 0, 1 -> { distance = token >>> 2; count = 3; }
                    case 2 -> { distance = token >>> 6; count = ((token >>> 2) & 15) + 3; }
                    default -> {
                        distance = width == 4 ? token >>> 15 : token >>> 7;
                        count = width == 4 ? ((token >>> 7) & 255) + 3 : ((token >>> 2) & 31) + 2;
                    }
                }
                require(distance > 0 && distance <= written && count <= size - written);
                while (count-- > 0) {
                    output[written] = output[written - distance];
                    written++;
                }
            }
            flags >>>= 1;
        }
        return output;
    }

    private static void require(boolean condition) throws IOException {
        if (!condition) throw new IOException("PDE 缓存数据不完整或格式无效");
    }
}
