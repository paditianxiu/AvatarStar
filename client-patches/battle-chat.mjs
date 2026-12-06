import fs from 'node:fs';
import { PdeArchive, luaStrings, sha256 } from '../tools/localization/client-localization.mjs';

const [stagedPath, wrapperPath] = process.argv.slice(2);
if (!stagedPath || !wrapperPath) {
  throw new Error('Usage: node client-patches/battle-chat.mjs <staged AvatarStar.pde> <compiled battle-chat.luac>');
}

const script = 'scripts/state_game_main.lua';
const originalSize = 15767;
const supportedSha256 = 'fcc7c9bc493d0f525de35804fd9a52bed3524e5deac58a02f00150d291e79cf2';
const blockSize = 4096;
const segmentSize = blockSize * 1025;
const word = value => { const data = Buffer.alloc(4); data.writeUInt32LE(value); return data; };

function prototypeHeader(bytes, sourceStart) {
  const sourceEnd = sourceStart + 4 + bytes.readUInt32LE(sourceStart);
  const codeCountOffset = sourceEnd + 12;
  return codeCountOffset + 4 + bytes.readUInt32LE(codeCountOffset) * 4;
}

function firstChild(bytes) {
  let offset = prototypeHeader(bytes, 12);
  const count = bytes.readUInt32LE(offset);
  offset += 4;
  for (let i = 0; i < count; i++) {
    const type = bytes[offset++];
    if (type === 1) offset++;
    else if (type === 3) offset += 8;
    else if (type === 4) offset += 4 + bytes.readUInt32LE(offset);
    else if (type !== 0) throw new Error(`Unexpected Lua constant ${type}`);
  }
  if (bytes.readUInt32LE(offset) < 1) throw new Error('Missing original function placeholder');
  return offset + 4;
}

function embed(wrapper, original) {
  luaStrings(wrapper);
  luaStrings(original);
  if (!wrapper.subarray(0, 12).equals(original.subarray(0, 12))) throw new Error('Lua version mismatch');
  const position = firstChild(wrapper);
  const endOfCode = prototypeHeader(wrapper, position);
  // The empty placeholder contains one RETURN, no constants, children, descriptors or locals.
  const metadata = endOfCode + 12;
  const lines = wrapper.readUInt32LE(metadata);
  const end = metadata + 12 + lines * 4;
  if (wrapper.readUInt32LE(endOfCode - 8) !== 1 ||
      [0, 4, 8].some(delta => wrapper.readUInt32LE(endOfCode + delta) !== 0) ||
      wrapper.readUInt32LE(end - 8) !== 0 || wrapper.readUInt32LE(end - 4) !== 0) {
    throw new Error('Unexpected original function placeholder');
  }
  const output = Buffer.concat([wrapper.subarray(0, position), original.subarray(12), wrapper.subarray(end)]);
  luaStrings(output);
  return output;
}

const archive = new PdeArchive(stagedPath);
try {
  const entry = archive.entries().find(item => item.path === script && item.type === 1);
  if (!entry) throw new Error(`Missing ${script}`);
  const current = archive.data(entry);
  let original = current;
  if (sha256(original) !== supportedSha256) {
    // Rebuild an installed wrapper using its embedded stock function, never by nesting wrappers.
    luaStrings(current);
    const child = firstChild(current);
    original = Buffer.concat([current.subarray(0, 12), current.subarray(child, child + originalSize - 12)]);
    if (sha256(original) !== supportedSha256) throw new Error('Unsupported state_game_main.lua revision');
  }
  const patched = embed(fs.readFileSync(wrapperPath), original);
  const segment = Math.floor(archive.size / segmentSize);
  const tailBlock = (archive.size % segmentSize) / blockSize - 1;
  const blocks = Math.ceil(patched.length / blockSize);
  const currentBlocks = archive.blocks(entry.block, entry.size);
  const reuseBlocks = blocks === currentBlocks.length;
  const block = reuseBlocks ? entry.block : segment * 1024 + tailBlock;
  const tableOffset = segment * segmentSize + tailBlock * 4;
  if (!reuseBlocks) {
    if (!Number.isInteger(tailBlock) || tailBlock < 1 || tailBlock + blocks > 1024) {
      throw new Error('PDE append would cross a VFS segment boundary');
    }
    if (archive.real(block) !== archive.size || archive.read(tableOffset, blocks * 4).some(value => value !== 0)) {
      throw new Error('PDE append targets allocated blocks');
    }
  }

  const descriptor = fs.openSync(stagedPath, 'r+');
  try {
    function write(offset, content) {
      const encoded = Buffer.from(content);
      for (let i = 0; i < encoded.length; i++) encoded[i] ^= archive.key[(offset + i) % blockSize];
      if (fs.writeSync(descriptor, encoded, 0, encoded.length, offset) !== encoded.length) {
        throw new Error('Short PDE write');
      }
    }
    const padded = Buffer.alloc(blocks * blockSize);
    patched.copy(padded);
    if (reuseBlocks) {
      for (const [i, blockNumber] of currentBlocks.entries()) {
        write(archive.real(blockNumber), padded.subarray(i * blockSize, (i + 1) * blockSize));
      }
    } else {
      write(archive.size, padded);
      for (let i = 0; i < blocks; i++) {
        const link = i + 1 === blocks ? 0 : block + i + 1;
        write(tableOffset + i * 4, word((0x80000000 | link) >>> 0));
      }
    }
    write(entry.directoryOffset + 120, Buffer.concat([word(block), word(patched.length)]));
    fs.fsyncSync(descriptor);
  } finally {
    fs.closeSync(descriptor);
  }
  const readback = new PdeArchive(stagedPath);
  try {
    const updated = readback.entries().find(item => item.path === script);
    if (!updated || !readback.data(updated).equals(patched)) throw new Error('PDE readback failed');
    console.log(`Verified ${script}: ${entry.size} -> ${patched.length} bytes`);
  } finally {
    readback.close();
  }
} finally {
  archive.close();
}
