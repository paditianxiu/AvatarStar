package org.avatarstar.android;

import android.graphics.Bitmap;

import java.io.IOException;

final class GameTexture {
    private static final int MAX_PIXELS = 4096 * 4096;
    private static final int DXT1 = 0x31545844;
    private static final int DXT3 = 0x33545844;
    private static final int DXT5 = 0x35545844;

    static Bitmap decode(byte[] bytes) throws IOException {
        return decode(bytes, false);
    }

    static Bitmap decode(byte[] bytes, boolean opaque) throws IOException {
        return bytes.length >= 4 && PdeCache.le32(bytes, 0) == 0x20534444 ? dds(bytes, opaque) : tga(bytes);
    }

    private static Bitmap tga(byte[] data) throws IOException {
        check(data.length >= 18 && data[1] == 0);
        int type = data[2] & 255;
        int width = PdeCache.le16(data, 12);
        int height = PdeCache.le16(data, 14);
        int depth = data[16] & 255;
        int flags = data[17] & 255;
        check((type == 2 || type == 10) && (depth == 24 || depth == 32) && (flags & 0xc0) == 0);
        int[] pixels = new int[pixelCount(width, height)];
        int stride = depth / 8;
        int start = 18 + (data[0] & 255);
        int read = start;
        for (int i = 0; i < pixels.length;) {
            check(read < data.length);
            int packet = type == 10 ? data[read++] & 255 : 0;
            int count = (packet & 127) + 1;
            boolean repeat = (packet & 128) != 0;
            check(count <= pixels.length - i && read <= data.length - stride * (repeat ? 1 : count));
            for (int p = 0; p < count; p++, i++) {
                int index = read + (repeat ? 0 : p * stride);
                int value = (data[index] & 255) | (data[index + 1] & 255) << 8 | (data[index + 2] & 255) << 16;
                value |= (stride == 4 && (flags & 15) != 0 ? data[index + 3] & 255 : 255) << 24;
                int x = i % width;
                int y = i / width;
                if ((flags & 16) != 0) x = width - 1 - x;
                if ((flags & 32) == 0) y = height - 1 - y;
                pixels[y * width + x] = value;
            }
            read += stride * (repeat ? 1 : count);
        }
        return Bitmap.createBitmap(pixels, width, height, Bitmap.Config.ARGB_8888);
    }

    private static Bitmap dds(byte[] data, boolean opaque) throws IOException {
        check(data.length >= 128 && PdeCache.le32(data, 4) == 124 && PdeCache.le32(data, 76) == 32);
        int height = PdeCache.le32(data, 12);
        int width = PdeCache.le32(data, 16);
        int format = PdeCache.le32(data, 84);
        int size = pixelCount(width, height);
        if ((PdeCache.le32(data, 80) & 0x40) != 0) return ddsRgb(data, width, height, size, opaque);
        check(format == DXT1 || format == DXT3 || format == DXT5);
        int blockBytes = format == DXT1 ? 8 : 16;
        long blocks = (long) ((width + 3) / 4) * ((height + 3) / 4);
        check(blocks * blockBytes <= data.length - 128);
        int[] pixels = new int[size];
        int[] colors = new int[4];
        int[] alpha = new int[8];
        int offset = 128;
        for (int y = 0; y < height; y += 4) {
            for (int x = 0; x < width; x += 4, offset += blockBytes) {
                long alphaBits = 0;
                if (format == DXT3) {
                    alphaBits = Integer.toUnsignedLong(PdeCache.le32(data, offset))
                            | Integer.toUnsignedLong(PdeCache.le32(data, offset + 4)) << 32;
                } else if (format == DXT5) {
                    alpha[0] = data[offset] & 255;
                    alpha[1] = data[offset + 1] & 255;
                    if (alpha[0] > alpha[1]) {
                        for (int a = 1; a <= 6; a++) alpha[a + 1] = ((7 - a) * alpha[0] + a * alpha[1]) / 7;
                    } else {
                        for (int a = 1; a <= 4; a++) alpha[a + 1] = ((5 - a) * alpha[0] + a * alpha[1]) / 5;
                        alpha[6] = 0;
                        alpha[7] = 255;
                    }
                    for (int a = 0; a < 6; a++) alphaBits |= (long) (data[offset + 2 + a] & 255) << (8 * a);
                }
                int colorOffset = offset + blockBytes - 8;
                int first = PdeCache.le16(data, colorOffset);
                int second = PdeCache.le16(data, colorOffset + 2);
                colors[0] = rgb565(first);
                colors[1] = rgb565(second);
                if (format == DXT1 && first <= second) {
                    colors[2] = mix(colors[0], colors[1], 1, 2);
                    colors[3] = 0;
                } else {
                    colors[2] = mix(colors[0], colors[1], 2, 3);
                    colors[3] = mix(colors[0], colors[1], 1, 3);
                }
                int colorBits = PdeCache.le32(data, colorOffset + 4);
                for (int py = 0; py < 4 && y + py < height; py++) {
                    for (int px = 0; px < 4 && x + px < width; px++) {
                        int i = 4 * py + px;
                        int color = colors[(colorBits >>> (2 * i)) & 3];
                        // Weapon diffuse maps can use alpha for lighting, so preserve their RGB before premultiplication.
                        int a = opaque ? 255 : switch (format) {
                            case DXT3 -> (int) (alphaBits >>> (4 * i) & 15) * 17;
                            case DXT5 -> alpha[(int) (alphaBits >>> (3 * i) & 7)];
                            default -> color >>> 24;
                        };
                        pixels[(y + py) * width + x + px] = (color & 0xffffff) | a << 24;
                    }
                }
            }
        }
        return Bitmap.createBitmap(pixels, width, height, Bitmap.Config.ARGB_8888);
    }

    private static Bitmap ddsRgb(byte[] data, int width, int height, int size, boolean opaque) throws IOException {
        int bits = PdeCache.le32(data, 88), alphaMask = PdeCache.le32(data, 104);
        check((bits == 24 || bits == 32) && PdeCache.le32(data, 92) == 0xff0000
                && PdeCache.le32(data, 96) == 0xff00 && PdeCache.le32(data, 100) == 0xff
                && (alphaMask == 0 || (bits == 32 && alphaMask == 0xff000000)));
        int stride = bits / 8, rowBytes = width * stride;
        if ((PdeCache.le32(data, 8) & 8) != 0) rowBytes = PdeCache.le32(data, 20);
        check(rowBytes >= width * stride && 128L + (long) rowBytes * height <= data.length);
        int[] pixels = new int[size];
        for (int y = 0; y < height; y++) {
            for (int x = 0; x < width; x++) {
                int src = 128 + y * rowBytes + x * stride;
                int alpha = opaque || alphaMask == 0 ? 255 : data[src + 3] & 255;
                pixels[y * width + x] = alpha << 24 | (data[src + 2] & 255) << 16
                        | (data[src + 1] & 255) << 8 | (data[src] & 255);
            }
        }
        return Bitmap.createBitmap(pixels, width, height, Bitmap.Config.ARGB_8888);
    }

    private static int rgb565(int word) {
        int r = word >>> 11;
        int g = (word >>> 5) & 63;
        int b = word & 31;
        return 0xff000000 | ((r << 3) | (r >>> 2)) << 16 | ((g << 2) | (g >>> 4)) << 8 | (b << 3) | (b >>> 2);
    }

    private static int mix(int a, int b, int weight, int total) {
        int rgb = 0xff000000;
        for (int shift = 0; shift <= 16; shift += 8) {
            int channel = ((a >>> shift & 255) * weight + (b >>> shift & 255) * (total - weight)) / total;
            rgb |= channel << shift;
        }
        return rgb;
    }

    private static int pixelCount(int width, int height) throws IOException {
        check(width > 0 && height > 0 && (long) width * height <= MAX_PIXELS);
        return width * height;
    }

    private static void check(boolean condition) throws IOException {
        if (!condition) throw new IOException("不支持或损坏的 DDS/TGA 贴图");
    }
}
