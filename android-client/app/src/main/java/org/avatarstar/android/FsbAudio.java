package org.avatarstar.android;

import java.io.IOException;
import java.io.OutputStream;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import java.util.HashMap;
import java.util.Map;

/** Named MPEG streams from the FMOD sound banks in AvatarStar.pde. */
final class FsbAudio {
    private final byte[] data;
    private final Map<String, Sample> samples = new HashMap<>();
    private record Sample(int start, int end) {}

    FsbAudio(byte[] data) throws IOException {
        this.data = data;
        if (data == null || data.length < 60) throw new IOException("Missing FSB5 audio bank");
        var bank = ByteBuffer.wrap(data).order(ByteOrder.LITTLE_ENDIAN);
        require(bank.getInt() == 0x35425346 && bank.getInt() == 1);
        int count = bank.getInt(), headers = bank.getInt(), names = bank.getInt(), payload = bank.getInt();
        require(bank.getInt() == 11 && count > 0 && count <= 4096);
        require(headers >= 8 * count && names >= 4 * count && payload > 0
                && 60L + headers + names + payload == data.length);
        int nameTable = 60 + headers, audio = nameTable + names;
        int[] offsets = new int[count + 1];
        offsets[count] = data.length;
        bank.position(60);
        for (int i = 0; i < count; i++) {
            require(bank.position() <= nameTable - 8);
            long header = bank.getLong();
            long offset = ((header >>> 7) & 0x07ffffffL) * 32;
            require(offset < payload);
            offsets[i] = audio + (int) offset;
            boolean hasChunk = (header & 1) != 0;
            while (hasChunk) {
                require(bank.position() <= nameTable - 4);
                int chunk = bank.getInt(), size = (chunk >>> 1) & 0xffffff;
                require(size <= nameTable - bank.position());
                bank.position(bank.position() + size);
                hasChunk = (chunk & 1) != 0;
            }
        }
        for (int i = 0; i < count; i++) {
            int offset = bank.getInt(nameTable + i * 4);
            require(offset >= 4 * count && offset < names && offsets[i] < offsets[i + 1]);
            int end = nameTable + offset;
            while (end < audio && data[end] != 0) end++;
            require(end < audio && end > nameTable + offset);
            String name = new String(data, nameTable + offset, end - nameTable - offset, StandardCharsets.UTF_8);
            samples.put(name, new Sample(offsets[i], offsets[i + 1]));
        }
    }

    boolean write(String name, OutputStream output) throws IOException {
        Sample sample = samples.get(name);
        if (sample == null) return false;
        require(sample.end - sample.start >= 4 && (data[sample.start] & 0xff) == 0xff
                && (data[sample.start + 1] & 0xe0) == 0xe0);
        // These banks store single-stream MPEG frames consecutively. Any alignment bytes
        // at the end of a sample are ignored by the Android MPEG extractor.
        output.write(data, sample.start, sample.end - sample.start);
        return true;
    }

    private static void require(boolean valid) throws IOException {
        if (!valid) throw new IOException("Unsupported MPEG FSB5 audio bank");
    }
}
