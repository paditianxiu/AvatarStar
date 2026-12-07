import fs from 'node:fs';
import path from 'node:path';
import { PdeArchive, sha256, luaStrings } from '../tools/localization/client-localization.mjs';
import { patchShop, patchTip } from './patch-shop-weapon-upgrades.mjs';

// Replaces two entries inside their existing allocations. The local backup keeps the original bytecode and sizes.
const [operation, archivePath, workPath] = process.argv.slice(2);
if (!['stage', 'install', 'rollback'].includes(operation) || !archivePath || !workPath) {
  throw new Error('Usage: node install-shop-weapon-upgrades.mjs <stage|install|rollback> <AvatarStar.pde> <build-directory>');
}
const backup = path.join(workPath, 'client-backup');
const manifestPath = path.join(backup, 'manifest.json');
const archiveFile = path.resolve(archivePath);
const entries = [
  ['scripts/lobby/shop/shop.lua', 'shop', '381067e7d6f7424aa80fd2fed6494ff340f9158bcbda3ba6f44b1f6c5587dd7b', patchShop],
  ['scripts/lobby/tip/tip.lua', 'tip', 'ac45a9520698ed6ddeb97a01b7a576df350d962eaf3b14d703c7468f9b1ed1b6', patchTip],
];
const archive = new PdeArchive(archiveFile);
try {
  const manifest = operation === 'rollback' ? JSON.parse(fs.readFileSync(manifestPath, 'utf8')) : null;
  if (manifest && (manifest.archive !== archiveFile || manifest.size !== archive.size)) throw new Error('Rollback archive changed');
  if (!manifest && fs.existsSync(manifestPath)) throw new Error('A backup already exists. Keep it for rollback.');
  const index = new Map(archive.entries().map(entry => [entry.path, entry]));
  const changes = entries.map(([entryPath, stem, originalHash, patch]) => {
    const entry = index.get(entryPath);
    if (!entry) throw new Error(`Missing ${entryPath}`);
    const original = archive.data(entry);
    const previous = manifest?.changes.find(change => change.entry.path === entryPath);
    if (manifest && !previous) throw new Error(`Missing rollback record for ${entryPath}`);
    const expectedHash = previous?.updatedHash ?? originalHash;
    if (sha256(original) !== expectedHash) throw new Error(`Unexpected source bytes in ${entryPath}`);
    const blocks = previous?.blocks ?? archive.blocks(entry.block, entry.size);
    if (previous && (entry.directoryOffset !== previous.entry.directoryOffset || entry.block !== blocks[0])) {
      throw new Error(`Archive allocation changed for ${entryPath}`);
    }
    const updated = manifest ? fs.readFileSync(path.join(backup, `${stem}.luac`)) : patch(original);
    if (!original.subarray(0, 12).equals(updated.subarray(0, 12)) || updated.length > blocks.length * 4096 ||
        (manifest && sha256(updated) !== originalHash)) throw new Error(`Unexpected Lua or allocation format for ${entryPath}`);
    luaStrings(updated);
    return { entry, stem, original, updated, blocks, originalHash, updatedHash: sha256(updated) };
  });

  if (operation === 'stage') {
    fs.mkdirSync(workPath, { recursive: true });
    for (const { stem, updated, updatedHash } of changes) {
      fs.writeFileSync(path.join(workPath, `${stem}.luac`), updated);
      console.log(`stage: ${stem}, ${updated.length} bytes, ${updatedHash}`);
    }
  } else {
    writeChanges(changes, manifest);
  }
} finally {
  archive.close();
}

function writeChanges(changes, manifest) {
  if (!manifest) {
    fs.mkdirSync(backup, { recursive: true });
    for (const { stem, original } of changes) fs.writeFileSync(path.join(backup, `${stem}.luac`), original, { flag: 'wx' });
    const records = changes.map(({ entry, blocks, originalHash, updatedHash }) => ({ entry, blocks, originalHash, updatedHash }));
    fs.writeFileSync(manifestPath, JSON.stringify({ archive: archiveFile, size: archive.size, changes: records }, null, 2), { flag: 'wx' });
  }

  const fd = fs.openSync(archiveFile, 'r+');
  try {
    const write = (offset, plainBytes) => {
      const bytes = Buffer.from(plainBytes);
      for (let i = 0; i < bytes.length; i++) bytes[i] ^= archive.key[(offset + i) % 4096];
      if (fs.writeSync(fd, bytes, 0, bytes.length, offset) !== bytes.length) throw new Error('Short archive write');
    };
    const replace = (change, bytes) => {
      for (let i = 0; i * 4096 < bytes.length; i++) {
        write(archive.real(change.blocks[i]), bytes.subarray(i * 4096, (i + 1) * 4096));
      }
      const size = Buffer.alloc(4);
      size.writeUInt32LE(bytes.length);
      write(change.entry.directoryOffset + 124, size);
    };
    try {
      for (const change of changes) replace(change, change.updated);
      fs.fsyncSync(fd);
      const installed = new Map(archive.entries().map(entry => [entry.path, entry]));
      for (const change of changes) {
        if (!archive.data(installed.get(change.entry.path)).equals(change.updated)) throw new Error(`Readback failed for ${change.entry.path}`);
        console.log(`${operation}: ${change.entry.path}, ${change.updated.length} bytes, ${change.updatedHash}`);
      }
    } catch (error) {
      for (const change of changes) replace(change, change.original);
      fs.fsyncSync(fd);
      throw error;
    }
  } finally {
    fs.closeSync(fd);
  }
}
