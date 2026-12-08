package org.avatarstar.android;

import java.io.Closeable;
import java.io.IOException;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.channels.FileChannel;
import java.nio.charset.StandardCharsets;
import java.util.BitSet;
import java.util.HashMap;
import java.util.Locale;
import java.util.Map;

/** Read-only PDE filesystem. Directory and FAT pages are fetched on demand. */
final class PdeArchive implements Closeable {
    private static final int PAGE_SIZE = 4096;
    private static final int CLUSTERS_PER_FAT = PAGE_SIZE / Integer.BYTES;
    private static final int ENTRY_SIZE = 128;
    private static final int MAX_RESOURCE_SIZE = 64 * 1024 * 1024;
    private static final byte[] XOR_KEY = new byte[PAGE_SIZE];

    static {
        int seed = 0x42574954;
        for (int index = 0; index < XOR_KEY.length; index++) {
            seed *= 32719;
            XOR_KEY[index] = (byte) (seed ^ (seed >>> 8) ^ (seed >>> 16) ^ (seed >>> 24));
        }
    }

    private record Entry(boolean directory, int cluster, long size) {}

    private final FileChannel channel;
    private final long length;
    private final int clusterLimit;
    private final Map<Integer, ByteBuffer> fat = new HashMap<>();
    private final Map<Integer, Map<String, Entry>> directories = new HashMap<>();

    PdeArchive(FileChannel channel) throws IOException {
        this.channel = channel;
        length = channel.size();
        if (length < PAGE_SIZE * 2 || length % PAGE_SIZE != 0 || length > (1L << 32)) {
            throw new IOException("PDE 文件大小无效或所选位置不支持随机读取");
        }
        clusterLimit = (int) (length / PAGE_SIZE);
        directory(0);
    }

    byte[] read(String path) throws IOException {
        String normalized = path.replace('\\', '/').toLowerCase(Locale.ROOT);
        String[] parts = (normalized.startsWith("/") ? normalized.substring(1) : normalized).split("/", -1);
        Entry entry = new Entry(true, 0, 0);
        for (String part : parts) {
            if (!entry.directory() || part.isEmpty() || part.equals(".") || part.equals("..")) return null;
            entry = directory(entry.cluster()).get(part);
            if (entry == null) return null;
        }
        if (entry.directory()) return null;
        if (entry.size() > MAX_RESOURCE_SIZE) throw new IOException("单项资源过大: " + path);

        byte[] data = new byte[(int) entry.size()];
        int cluster = entry.cluster();
        BitSet visited = new BitSet();
        for (int written = 0; written < data.length; ) {
            if (cluster == 0) throw new IOException("PDE 文件簇链提前结束: " + path);
            checkCluster(cluster, visited);
            int count = Math.min(PAGE_SIZE, data.length - written);
            readRaw(clusterOffset(cluster), data, written, count);
            written += count;
            if (written < data.length) cluster = next(cluster);
        }
        return data;
    }

    private Map<String, Entry> directory(int first) throws IOException {
        Map<String, Entry> cached = directories.get(first);
        if (cached != null) return cached;

        Map<String, Entry> entries = new HashMap<>();
        BitSet visited = new BitSet();
        int cluster = first;
        do {
            checkCluster(cluster, visited);
            ByteBuffer page = page(clusterOffset(cluster));
            for (int offset = 0; offset < PAGE_SIZE; offset += ENTRY_SIZE) {
                int type = page.get(offset) & 0xff;
                // Released slots can precede valid entries. The FAT ends the directory.
                if (type == 0) continue;
                int end = offset + 1;
                while (end < offset + 112 && page.get(end) != 0) end++;
                if ((type != 1 && type != 2) || end == offset + 1) {
                    throw new IOException("PDE 目录条目无效");
                }
                String name = new String(page.array(), offset + 1, end - offset - 1, StandardCharsets.UTF_8)
                        .toLowerCase(Locale.ROOT);
                int child = page.getInt(offset + 120);
                long size = Integer.toUnsignedLong(page.getInt(offset + 124));
                if ((type == 2 || size > 0) && (child <= 0 || child >= clusterLimit)) {
                    throw new IOException("PDE 目录包含无效簇号: " + name);
                }
                entries.put(name, new Entry(type == 2, child, size));
            }
            cluster = next(cluster);
        } while (cluster != 0);
        directories.put(first, entries);
        return entries;
    }

    private void checkCluster(int cluster, BitSet visited) throws IOException {
        if (cluster < 0 || cluster >= clusterLimit || visited.get(cluster)) {
            throw new IOException("PDE 簇链无效");
        }
        visited.set(cluster);
    }

    private int next(int cluster) throws IOException {
        int section = cluster / CLUSTERS_PER_FAT;
        ByteBuffer table = fat.get(section);
        if (table == null) {
            table = page(clusterOffset(section * CLUSTERS_PER_FAT) - PAGE_SIZE);
            fat.put(section, table);
        }
        int link = table.getInt((cluster % CLUSTERS_PER_FAT) * Integer.BYTES);
        if (link >= 0) throw new IOException("PDE 簇未分配");
        return link & 0x7fffffff;
    }

    private static long clusterOffset(int cluster) {
        return (1L + cluster + cluster / CLUSTERS_PER_FAT) * PAGE_SIZE;
    }

    private ByteBuffer page(long offset) throws IOException {
        byte[] bytes = new byte[PAGE_SIZE];
        readRaw(offset, bytes, 0, bytes.length);
        return ByteBuffer.wrap(bytes).order(ByteOrder.LITTLE_ENDIAN);
    }

    private void readRaw(long offset, byte[] bytes, int start, int count) throws IOException {
        if (offset < 0 || offset > length - count) throw new IOException("PDE 数据超出文件范围");
        ByteBuffer dest = ByteBuffer.wrap(bytes, start, count);
        while (dest.hasRemaining()) {
            if (channel.read(dest, offset + dest.position() - start) <= 0) {
                throw new IOException("PDE 数据读取不完整");
            }
        }
        for (int index = 0; index < count; index++) {
            bytes[start + index] ^= XOR_KEY[(int) (offset + index) & (PAGE_SIZE - 1)];
        }
    }

    @Override public void close() throws IOException {
        channel.close();
    }
}
