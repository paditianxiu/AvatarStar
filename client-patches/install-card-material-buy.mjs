import fs from 'node:fs';
import path from 'node:path';
import { PdeArchive, sha256 } from '../tools/localization/client-localization.mjs';
import { editChunk } from './patch-shop-weapon-upgrades.mjs';

const [mode, archivePath, backupPath] = process.argv.slice(2);
if (!['stage', 'install', 'rollback'].includes(mode) || !archivePath || !backupPath) {
  throw new Error('Usage: node install-card-material-buy.mjs <stage|install|rollback> <AvatarStar.pde> <backup.luac>');
}
const entryPath = 'scripts/lobby/playercardinherit.lua';
const originalHash = '50c08151ad19b09a73ed1ca3fba04f67e9c0b7071a1cc1ec0c7baa14df96bb8c';
const archive = new PdeArchive(path.resolve(archivePath));
const locate = () => archive.entries().find(entry => entry.path === entryPath);
try {
  const entry = locate();
  if (!entry) throw new Error(`Missing ${entryPath}`);
  const installed = archive.data(entry);
  const hasBackup = mode !== 'stage' && fs.existsSync(backupPath);
  const original = hasBackup ? fs.readFileSync(backupPath) : installed;
  if (sha256(original) !== originalHash) throw new Error('Unexpected card inheritance script version');
  const patched = patchMaterialButtons(original);
  const blocks = archive.blocks(entry.block, Math.max(installed.length, original.length));
  if (patched.length > blocks.length * 4096) throw new Error('Updated script exceeds the existing blocks');

  if (mode === 'stage') {
    fs.writeFileSync(backupPath, patched, { flag: 'wx' });
  } else if (mode === 'install' && installed.equals(patched)) {
    console.log('Card inheritance buttons already updated.');
  } else {
    const expected = mode === 'install' ? original : patched;
    const replacement = mode === 'install' ? patched : original;
    if (!installed.equals(expected)) throw new Error('The lobby script does not match the expected version');
    const fd = fs.openSync(archive.filename, 'r+');
    try {
      if (mode === 'install' && !hasBackup) fs.writeFileSync(backupPath, original, { flag: 'wx' });
      try {
        replace(fd, entry.directoryOffset, blocks, replacement);
        if (!archive.data(locate()).equals(replacement)) throw new Error('Archive readback mismatch');
      } catch (error) {
        replace(fd, entry.directoryOffset, blocks, installed);
        throw error;
      }
    } finally {
      fs.closeSync(fd);
    }
  }
  console.log(`${mode}: ${entryPath} (${sha256(patched)})`);
} finally {
  archive.close();
}

function patchMaterialButtons(original) {
  const source = fs.readFileSync(new URL('./card-material-buy.lua', import.meta.url), 'utf8');
  const abc = (opcode, a, b, c) => opcode + (a << 6) + b * 2 ** 23 + (c << 14);
  const abx = (opcode, a, bx) => opcode + (a << 6) + bx * 16384;
  const ret = abc(30, 0, 1, 0);
  return editChunk(original, {
    root({ code, expect, constant }) {
      const at = code.length - 1;
      expect(at, ret);
      return { at, stack: 111, added: [
        abx(5, 107, constant('loadin')), abx(5, 108, constant('_M')),
        abx(1, 109, constant(source)), abx(1, 110, constant('=card-material-buy')),
        abc(28, 107, 4, 2),
        abx(5, 108, constant('pcall')), abc(0, 109, 107, 0), abc(28, 108, 2, 1),
      ] };
    },
    // ShowRefitTiao(i, resource, own, need, name, sid, grade).
    'root/5'({ code, expect, constant }) {
      expect(code.length - 1, ret);
      const hook = constant('UpdateMaterialQuickBuy');
      return { at: 1, stack: 18, added: [
        // The first material row starts a fresh quote. Re-evaluate shortages after purchase.
        abc(23, 0, 0, constant(1) + 255), abx(22, 0, 131073),
        abc(2, 12, 1, 0), abc(8, 12, 0, 0),
        abx(5, 12, constant('pcall')), abx(5, 13, hook),
        abc(0, 14, 0, 0), abc(0, 15, 5, 0), abc(0, 16, 2, 0), abc(0, 17, 3, 0),
        abc(28, 12, 6, 1),
      ] };
    },
  });
}

function replace(fd, directoryOffset, blocks, bytes) {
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
