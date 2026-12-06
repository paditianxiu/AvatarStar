import fs from 'node:fs';
import { PdeArchive, luaStrings, sha256 } from '../tools/localization/client-localization.mjs';

const shopPath = 'scripts/lobby/shop/shop.lua';
const originalHash = 'ea38093b0ab9a24772fd68f95b66be939db26bba2b6b9c7eadb85d52124ee4e7';
const [stagedArchive, patchedScript] = process.argv.slice(2);
if (!stagedArchive || !patchedScript) {
  throw new Error('Usage: node client-patches/shop-medicine-tab.mjs <staged AvatarStar.pde> <output shop.luac>');
}

const word = value => {
  const bytes = Buffer.alloc(4);
  bytes.writeUInt32LE(value);
  return bytes;
};
const abc = (op, a, b, c) => word(op + (a << 6) + (b << 23) + (c << 14));
const loadk = (register, oneBasedIndex) => word(1 + (register << 6) + (oneBasedIndex << 14));
const luaString = value => {
  const bytes = Buffer.from(value + '\0');
  return Buffer.concat([Buffer.of(4), word(bytes.length), bytes]);
};

function patchShop(original) {
  // Use the installed prototype, including its existing custom avatar tab and event handlers.
  if (sha256(original) !== originalHash) throw new Error('Unsupported shop.lua revision');
  const strings = luaStrings(original);
  const codeCountAt = 16 + original.readUInt32LE(12) + 12;
  const codeStart = codeCountAt + 4;
  const codeCount = original.readUInt32LE(codeCountAt);
  const constantsAt = codeStart + codeCount * 4;
  const constantCount = original.readUInt32LE(constantsAt);
  const constantsEnd = strings.find(entry => entry.text === 'id_custom_avatar_shop_tab').end;
  const rootSource = strings[0];
  const rootLocals = strings.filter(entry => entry.offset > constantsEnd && entry.kind === 'local' && entry.text === '_T');
  const firstRootLocal = rootLocals.at(-1).offset;
  const lineCountAt = firstRootLocal - 8 - codeCount * 4;
  if (rootSource.text !== '@/' + shopPath || original.readUInt32LE(lineCountAt) !== codeCount) {
    throw new Error('Unexpected shop prototype layout');
  }

  // Append { "9002", "药物" } to buy_st[3], just before the existing SETLIST.
  const tabTable = codeStart + 192 * 4;
  const insertPc = 205;
  const insertAt = codeStart + insertPc * 4;
  if (!original.subarray(tabTable, tabTable + 4).equals(abc(10, 22, 2, 0)) ||
      !original.subarray(insertAt, insertAt + 4).equals(abc(34, 22, 2, 1))) {
    throw new Error('Unexpected item tab initialization');
  }
  const insert = Buffer.concat([
    abc(10, 25, 2, 0),
    loadk(26, constantCount + 1),
    loadk(27, constantCount + 2),
    abc(34, 25, 2, 1),
  ]);
  const added = insert.length / 4;
  const lineStart = lineCountAt + 4;
  const lineInsert = lineStart + insertPc * 4;
  const lines = Buffer.alloc(insert.length);
  for (let i = 0; i < added; i++) lines.writeUInt32LE(original.readUInt32LE(lineInsert), i * 4);

  const locals = Buffer.from(original.subarray(firstRootLocal));
  const localCount = original.readUInt32LE(firstRootLocal - 4);
  for (let i = 0, offset = 0; i < localCount; i++) {
    offset += 4 + locals.readUInt32LE(offset);
    for (let endpoint = 0; endpoint < 2; endpoint++, offset += 4) {
      const pc = locals.readUInt32LE(offset);
      if (pc >= insertPc) locals.writeUInt32LE(pc + added, offset);
    }
  }
  const patched = Buffer.concat([
    original.subarray(0, codeCountAt), word(codeCount + added),
    original.subarray(codeStart, tabTable), abc(10, 22, 3, 0),
    original.subarray(tabTable + 4, insertAt), insert, abc(34, 22, 3, 1),
    original.subarray(insertAt + 4, constantsAt), word(constantCount + 2),
    original.subarray(constantsAt + 4, constantsEnd), luaString('9002'), luaString('药物'),
    original.subarray(constantsEnd, lineCountAt), word(codeCount + added),
    original.subarray(lineStart, lineInsert), lines, original.subarray(lineInsert, firstRootLocal), locals,
  ]);
  luaStrings(patched);
  return patched;
}

const archive = new PdeArchive(stagedArchive);
try {
  const entry = archive.entries().find(entry => entry.path === shopPath);
  if (!entry) throw new Error('Missing shop.lua');
  const patched = patchShop(archive.data(entry));
  const blocks = archive.blocks(entry.block, entry.size);
  if (Math.ceil(patched.length / 4096) !== blocks.length) throw new Error('Shop allocation size changed');

  const fd = fs.openSync(stagedArchive, 'r+');
  try {
    function write(offset, data) {
      const encoded = Buffer.from(data);
      for (let i = 0; i < data.length; i++) encoded[i] ^= archive.key[(offset + i) % 4096];
      if (fs.writeSync(fd, encoded, 0, encoded.length, offset) !== encoded.length) throw new Error('Short PDE write');
    }
    for (const [i, block] of blocks.entries()) {
      write(archive.real(block), patched.subarray(i * 4096, (i + 1) * 4096));
    }
    write(entry.directoryOffset + 124, word(patched.length));
    fs.fsyncSync(fd);
  } finally {
    fs.closeSync(fd);
  }

  const updated = archive.entries().find(entry => entry.path === shopPath);
  if (!archive.data(updated).equals(patched)) throw new Error('Shop readback failed');
  fs.writeFileSync(patchedScript, patched);
  console.log(`Verified ${shopPath}: ${entry.size} -> ${patched.length} bytes`);
} finally {
  archive.close();
}
