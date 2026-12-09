import fs from 'node:fs';
import { PdeArchive, sha256 } from '../tools/localization/client-localization.mjs';
import { editChunk } from './patch-shop-weapon-upgrades.mjs';
import { replacePdeEntry } from './replace-pde-entry.mjs';

const [mode, archivePath, backupPath] = process.argv.slice(2);
if (!['stage', 'install', 'rollback'].includes(mode) || !archivePath || !backupPath) {
  throw new Error('Usage: node install-expedition-level-list.mjs <stage|install|rollback> <AvatarStar.pde> <backup.luac>');
}
const entryPath = 'scripts/lobby/createroom.lua';
const originalHash = '15b0738a4e98ac0b4c5247dd851fb761d834da85683ec89fa4d496b7cc0c9db4';
const archive = new PdeArchive(archivePath);
const locate = () => archive.entries().find(entry => entry.path.toLowerCase() === entryPath);
try {
  const entry = locate();
  if (!entry) throw new Error(`Missing ${entryPath}`);
  const current = archive.data(entry);
  const hasBackup = mode !== 'stage' && fs.existsSync(backupPath);
  const original = hasBackup ? fs.readFileSync(backupPath) : current;
  if (sha256(original) !== originalHash) throw new Error('Unexpected custom-map lobby script version');
  const patched = editChunk(original, {
    'root/1/2'({ expect, set }) {
      // Skip game:AddUTF8Text(nil, nil). The valid custom translations have
      // already been added. Continue with the flag and native level catalog.
      expect(19, 0x8005);
      expect(20, 0x40800b);
      expect(21, 0x1800083);
      expect(22, 0x200401c);
      set(19, 22 + 131074 * 16384); // JMP +3 to instruction 23
      return {};
    },
  });
  const replacement = mode === 'rollback' ? original : patched;
  if (mode === 'stage') {
    fs.writeFileSync(backupPath, replacement, { flag: 'wx' });
  } else if (!current.equals(replacement)) {
    if (!current.equals(original) && !current.equals(patched)) throw new Error('Unexpected installed script');
    if (!hasBackup) fs.writeFileSync(backupPath, original, { flag: 'wx' });
    const blocks = archive.blocks(entry.block, current.length);
    const fd = fs.openSync(archive.filename, 'r+');
    try {
      replacePdeEntry(archive, fd, entry.directoryOffset, blocks, replacement);
      if (!archive.data(locate()).equals(replacement)) throw new Error('Archive readback mismatch');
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
