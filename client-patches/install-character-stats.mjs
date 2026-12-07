import fs from 'node:fs';
import path from 'node:path';
import { PdeArchive, sha256 } from '../tools/localization/client-localization.mjs';
import { editChunk } from './patch-shop-weapon-upgrades.mjs';

const [mode, archivePath, backupPath] = process.argv.slice(2);
if (!['stage', 'install', 'rollback'].includes(mode) || !archivePath || !backupPath) {
  throw new Error('Usage: node install-character-stats.mjs <stage|install|rollback> <AvatarStar.pde> <luac-path>');
}
const entryPath = 'scripts/select_character.lua';
const originalHash = '30f29b2230d21052a795807384965d4154a1a91af48faadd6f930bd74a75a1a0';
const archive = new PdeArchive(path.resolve(archivePath));
const locate = () => archive.entries().find(entry => entry.path === entryPath);
try {
  const entry = locate();
  if (!entry) throw new Error(`Missing ${entryPath}`);
  const installed = archive.data(entry);
  const hasBackup = mode !== 'stage' && fs.existsSync(backupPath);
  const original = hasBackup ? fs.readFileSync(backupPath) : installed;
  if (sha256(original) !== originalHash) throw new Error('Unexpected character selector bytecode');
  const patched = patchSelector(original);
  const blocks = archive.blocks(entry.block, Math.max(installed.length, original.length));
  if (patched.length > blocks.length * 4096) throw new Error('Patched script exceeds the existing allocation');

  if (mode === 'stage') {
    fs.writeFileSync(backupPath, patched, { flag: 'wx' });
  } else if (mode === 'install' && installed.equals(patched)) {
    console.log('Character stats patch already installed.');
  } else {
    const expected = mode === 'install' ? original : patched;
    const replacement = mode === 'install' ? patched : original;
    if (!installed.equals(expected)) throw new Error('Archive does not match the expected state for this operation');
    if (mode === 'install' && !hasBackup) fs.writeFileSync(backupPath, original, { flag: 'wx' });
    const fd = fs.openSync(archive.filename, 'r+');
    try {
      try {
        replaceEntry(fd, entry.directoryOffset, blocks, replacement);
        if (!archive.data(locate()).equals(replacement)) throw new Error('Archive readback mismatch');
      } catch (error) {
        replaceEntry(fd, entry.directoryOffset, blocks, installed);
        throw error;
      }
    } finally {
      fs.closeSync(fd);
    }
  }
  console.log(`${mode}: ${entryPath}`);
} finally {
  archive.close();
}

function patchSelector(original) {
  const abc = (opcode, a, b, c) => opcode + (a << 6) + b * 2 ** 23 + (c << 14);
  const getField = (target, table, key) => abc(6, target, table, key);
  const playerForce = 256 + 18;
  const occupation = 256 + 11;
  const staminaBonus = 256 + 42;
  const professionCount = 256 + 33; // Four entries in the original stamina conversion table.

  return editChunk(original, {
    // SelectIRoleBtn in the localized client with the existing Samurai support.
    'root/15'({ expect, set, constant }) {
      expect(34, abc(4, 2, 0, 0)); // Load the role for the playerForce guard.
      expect(142, getField(5, 5, staminaBonus));
      expect(146, getField(5, 5, occupation));

      // Keep the role in R5 while loading its stamina bonus in R6. Use the
      // Guardian's 1.0 coefficient for occupation 4, as the server does.
      set(142, getField(6, 5, staminaBonus));
      set(143, abc(12, 4, 4, 6));
      set(144, getField(5, 5, occupation));
      set(145, abc(16, 5, 5, professionCount));
      set(146, abc(0, 5, 5, 0));

      // The server sends the Samurai force under an alternate key so legacy
      // clients skip the unsupported conversion. Leave the legacy key alone
      // when talking to an older server or showing another profession.
      const selectionPlayerForce = constant('selectionPlayerForce') + 255;
      return { at: 34, added: [
        abc(4, 2, 0, 0),                      // R2 = roleList
        getField(2, 2, 0),                    // R2 = roleList[i]
        getField(3, 2, selectionPlayerForce), // R3 = R2.selectionPlayerForce
        abc(26, 3, 0, 0),                     // A present value skips the jump.
        22 + 131072 * 16384,                  // JMP +1
        abc(9, 2, playerForce, 3),            // R2.playerForce = R3
      ] };
    },
  });
}

function replaceEntry(fd, directoryOffset, blocks, bytes) {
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
