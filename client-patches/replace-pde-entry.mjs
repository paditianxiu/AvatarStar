import fs from 'node:fs';

export function replacePdeEntry(archive, fd, directoryOffset, blocks, bytes) {
  function write(offset, plain) {
    const encoded = Buffer.from(plain);
    for (let i = 0; i < encoded.length; i++) encoded[i] ^= archive.key[(offset + i) % 4096];
    if (fs.writeSync(fd, encoded, 0, encoded.length, offset) !== encoded.length) throw new Error('Short archive write');
  }
  for (let i = 0; i * 4096 < bytes.length; i++) {
    write(archive.real(blocks[i]), bytes.subarray(i * 4096, (i + 1) * 4096));
  }
  const size = Buffer.alloc(4);
  size.writeUInt32LE(bytes.length);
  write(directoryOffset + 124, size);
  fs.fsyncSync(fd);
}
