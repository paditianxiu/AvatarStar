import fs from 'node:fs';
import path from 'node:path';
import { PdeArchive, luaStrings, sha256 } from '../tools/localization/client-localization.mjs';
import { editChunk } from './patch-shop-weapon-upgrades.mjs';

const [mode, archivePath, backupPath] = process.argv.slice(2);
if (!['stage', 'install', 'rollback'].includes(mode) || !archivePath || !backupPath) {
  throw new Error('Usage: node install-inventory-batch.mjs <stage|install|rollback> <AvatarStar.pde> <backup.luac>');
}
const archive = new PdeArchive(path.resolve(archivePath));
const entryPath = 'scripts/newsys/multiselect/multiselect.lua';
const originalHash = '20f8a8040c26fe784d17f5dd0497100931956ad1525618225b0196319e893869';
const locate = () => archive.entries().find(entry => entry.path === entryPath);
try {
  const entry = locate();
  if (!entry) throw new Error(`Missing ${entryPath}`);
  const current = archive.data(entry);
  const original = mode !== 'stage' && fs.existsSync(backupPath) ? fs.readFileSync(backupPath) : current;
  if (sha256(original) !== originalHash) throw new Error('Unexpected MultiSelect bytecode');
  const updated = patch(original);
  const bytes = mode === 'rollback' ? original : updated;
  const blocks = archive.blocks(entry.block, Math.max(original.length, current.length));
  if (updated.length > blocks.length * 4096) throw new Error('Patched script exceeds the existing allocation');
  if (mode === 'rollback' && !current.equals(updated)) throw new Error('Installed script differs from this patch');
  if (mode === 'install' && !current.equals(original) && !current.equals(updated))
    throw new Error('Installed script differs from both the original and the staged patch');
  if (mode === 'install' && current.equals(updated)) {
    console.log('Inventory batch patch already installed.');
  } else if (mode === 'stage') {
    fs.writeFileSync(backupPath, updated);
  } else {
    const fd = fs.openSync(archive.filename, 'r+');
    try {
      if (mode === 'install' && !fs.existsSync(backupPath))
        fs.writeFileSync(backupPath, original, { flag: 'wx' });
      try {
        replace(fd, entry.directoryOffset, blocks, bytes);
        if (!archive.data(locate()).equals(bytes)) throw new Error('Archive readback mismatch');
      } catch (error) {
        replace(fd, entry.directoryOffset, blocks, current);
        throw error;
      }
    } finally {
      fs.closeSync(fd);
    }
  }
  console.log(`${mode}: ${entryPath}, ${bytes.length} bytes, sha256 ${sha256(bytes)}`);
} finally {
  archive.close();
}

function patch(original) {
  const source = fs.readFileSync(new URL('./inventory-batch.lua', import.meta.url), 'utf8');
  const abc = (op, a, b, c) => op + (a << 6) + (b << 23) + (c << 14);
  const abx = (op, a, bx) => op + (a << 6) + (bx * 16384);
  const result = editChunk(original, {
    root({ code, expect, constant }) {
      const at = code.length - 1;
      expect(at, abc(30, 0, 1, 0)); // RETURN
      const loadin = constant('loadin');
      const environment = constant('_M');
      const payload = constant(source);
      const chunkName = constant('=inventory-batch');
      const pcall = constant('pcall');
      // Compile the add-on with the client's own Lua VM after native MultiSelect is defined.
      return { at, stack: 100, added: [
        abx(5, 96, loadin), abx(5, 97, environment), abx(1, 98, payload), abx(1, 99, chunkName),
        abc(28, 96, 4, 2), abc(26, 96, 0, 0), abx(22, 0, 131074),
        abx(5, 97, pcall), abc(0, 98, 96, 0), abc(28, 97, 2, 1),
      ] };
    },
  }, { stripLineInfo: true });
  luaStrings(result);
  return result;
}

function replace(fd, directoryOffset, blocks, bytes) {
  function write(offset, plain) {
    const encoded = Buffer.from(plain);
    for (let i = 0; i < encoded.length; i++) encoded[i] ^= archive.key[(offset + i) % 4096];
    if (fs.writeSync(fd, encoded, 0, encoded.length, offset) !== encoded.length) throw new Error('Short archive write');
  }
  for (let i = 0; i * 4096 < bytes.length; i++)
    write(archive.real(blocks[i]), bytes.subarray(i * 4096, (i + 1) * 4096));
  const size = Buffer.alloc(4);
  size.writeUInt32LE(bytes.length);
  write(directoryOffset + 124, size);
  fs.fsyncSync(fd);
}
