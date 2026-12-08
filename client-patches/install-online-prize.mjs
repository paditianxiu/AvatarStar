import fs from 'node:fs';
import path from 'node:path';
import { PdeArchive, sha256 } from '../tools/localization/client-localization.mjs';
import { editChunk } from './patch-shop-weapon-upgrades.mjs';

const [mode, archivePath, backupPath] = process.argv.slice(2);
if (!['stage', 'install', 'rollback'].includes(mode) || !archivePath || !backupPath) {
  throw new Error('Usage: node install-online-prize.mjs <stage|install|rollback> <AvatarStar.pde> <lua-path>');
}
const entryPath = 'scripts/lobby/lobbymain.lua';
const originalHash = '35dca5ee577c82acd07e05f9933eccb38ec848bd273ae40ab397645fbe37cbcd';
const archive = new PdeArchive(path.resolve(archivePath));
const locate = () => archive.entries().find(entry => entry.path === entryPath);
try {
  const entry = locate();
  if (!entry) throw new Error(`Missing ${entryPath}`);
  const installed = archive.data(entry);
  const hasBackup = mode !== 'stage' && fs.existsSync(backupPath);
  const original = hasBackup ? fs.readFileSync(backupPath) : installed;
  if (sha256(original) !== originalHash) throw new Error('Unexpected lobby script version');
  const patched = patchCountdown(original);
  const blocks = archive.blocks(entry.block, Math.max(installed.length, original.length));
  if (patched.length > blocks.length * 4096) throw new Error('Updated script exceeds the existing blocks');

  if (mode === 'stage') {
    fs.writeFileSync(backupPath, patched, { flag: 'wx' });
  } else if (mode === 'install' && installed.equals(patched)) {
    console.log('Online prize timer already updated.');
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

function patchCountdown(original) {
  const abc = (opcode, a, b, c) => opcode + (a << 6) + b * 2 ** 23 + (c << 14);
  return editChunk(original, {
    // DealGetGiftSuccess(data): use the remaining online time from the claim reply.
    // Older servers omit the field and keep the original interval calculation.
    'root/67'({ expect, constant }) {
      const at = 44;
      expect(at - 1, abc(13, 2, 2, 3)); // SUB R2 R2 R3: default interval length.
      expect(at, 0x40087); // SETGLOBAL R2 originalTime.
      const secondsKey = constant('nextPrizeSeconds') + 255;
      return { at, added: [
        abc(6, 3, 0, secondsKey),        // GETTABLE R3 R0: data.nextPrizeSeconds.
        abc(26, 3, 0, 0),               // TEST R3: take the jump only when the field is absent.
        22 + 131072 * 16384,            // JMP +1.
        abc(0, 2, 3, 0),                // MOVE R2 R3: 0 is also a valid countdown.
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
