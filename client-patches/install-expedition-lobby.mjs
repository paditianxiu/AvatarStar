import fs from 'node:fs';
import { PdeArchive, sha256 } from '../tools/localization/client-localization.mjs';
import { editChunk } from './patch-shop-weapon-upgrades.mjs';
import { replacePdeEntry } from './replace-pde-entry.mjs';

const [mode, archivePath, backupPath] = process.argv.slice(2);
if (!['stage', 'install', 'rollback'].includes(mode) || !archivePath || !backupPath) {
  throw new Error('Usage: node install-expedition-lobby.mjs <stage|install|rollback> <AvatarStar.pde> <backup.luac>');
}
const entryPath = 'scripts/lobby/expedition.lua';
const originalHash = 'c19ab84e7a985724096952ad7b48b900486e67e55a4be2f7efacb33ecf6c38cb';
const archive = new PdeArchive(archivePath);
const locate = (name = entryPath) => archive.entries().find(entry => entry.path.toLowerCase() === name);
try {
  const entry = locate();
  const createRoomEntry = locate('scripts/lobby/createroom.lua');
  if (!entry || !createRoomEntry) throw new Error('Missing native expedition lobby scripts');
  const current = archive.data(entry);
  const hasBackup = mode !== 'stage' && fs.existsSync(backupPath);
  const original = hasBackup ? fs.readFileSync(backupPath) : current;
  if (sha256(original) !== originalHash) throw new Error('Unexpected expedition lobby script version');

  let patched;
  if (mode !== 'rollback') {
    const createRoomHash = sha256(archive.data(createRoomEntry));
    if (![
      '15b0738a4e98ac0b4c5247dd851fb761d834da85683ec89fa4d496b7cc0c9db4',
      '954f493a22969b73a280a024b2462c6a35ee4aea88e20ed49534250050bba632',
    ].includes(createRoomHash)) throw new Error('Unrecognized CreateRoom mode order');
  }
  patched = editChunk(original, {
    root({ expect, set, constant }) {
      expect(28, 0x34005);  // CreateRoom
      expect(29, 0x43c006); // .game_type_key
      expect(30, 0x14);     // #table
      expect(31, 0x44000d); // - 1
      expect(32, 0x3c007);  // boss_game_type = result
      // In both verified CreateRoom revisions, kBoss is slot 10. Appending
      // the custom-map tab changes the list length without moving that slot.
      set(28, 1 + 16384 * constant(10)); // LOADK R0, 10
      set(29, 22 + 16384 * (131071 + 2)); // JMP to SETGLOBAL at 32
      return {};
    },
  });
  const replacement = mode === 'rollback' ? original : patched;
  if (mode === 'stage') {
    fs.writeFileSync(backupPath, replacement, { flag: 'wx' });
  } else if (!current.equals(replacement)) {
    if (!current.equals(original) && !current.equals(patched)) throw new Error('Unexpected installed expedition script');
    const blocks = archive.blocks(entry.block, Math.max(original.length, current.length));
    if (replacement.length > blocks.length * 4096) throw new Error('Expedition script exceeds its PDE allocation');
    const fd = fs.openSync(archive.filename, 'r+');
    try {
      if (!hasBackup) fs.writeFileSync(backupPath, original, { flag: 'wx' });
      replacePdeEntry(archive, fd, entry.directoryOffset, blocks, replacement);
      if (!archive.data(locate()).equals(replacement)) throw new Error('Expedition script failed archive readback');
    } catch (error) {
      replacePdeEntry(archive, fd, entry.directoryOffset, blocks, current);
      throw error;
    } finally {
      fs.closeSync(fd);
    }
  }
  console.log(`${mode}: ${entryPath} (${sha256(replacement)})`);
} finally {
  archive.close();
}
