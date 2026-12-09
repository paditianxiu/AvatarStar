import fs from 'node:fs';
import path from 'node:path';
import { PdeArchive, decodeCache, luaStrings } from '../tools/localization/client-localization.mjs';
import { replacePdeEntry } from './replace-pde-entry.mjs';

const [mode, archivePath, backupDirectory] = process.argv.slice(2);
if (!['check', 'install', 'rollback'].includes(mode) || !archivePath || !backupDirectory) {
  throw new Error('Usage: node install-first-aid-icon.mjs <check|install|rollback> <AvatarStar.pde> <backup directory>');
}

const oldIcon = 'ui/skinF/lobby/leechdom_first aid kit.tga';
const newIcon = 'ui/skinF/lobby/leechdom_first_aid_kit.tga';
const crcSource = fs.readFileSync(new URL('../tools/unpdec/Src/ReCache/Services/CrcCalculator.cs', import.meta.url), 'utf8');
const tableSource = crcSource.match(/LookupTable\s*=\s*\[([^\]]+)\]/)?.[1] ?? '';
const crcTable = Buffer.from(Array.from(tableSource.matchAll(/0x([\da-f]{1,2})\b/gi), match => parseInt(match[1], 16)));
if (crcTable.length !== 1024) throw new Error('Unexpected cache CRC table');

const archive = new PdeArchive(path.resolve(archivePath));
try {
  const entries = archive.entries();
  if (!entries.some(entry => entry.path.toLowerCase() === `${newIcon.toLowerCase()}.cache`)) {
    throw new Error(`Missing icon asset: ${newIcon}`);
  }

  const changes = [24, 25].map(id => {
    const script = `buff/${id}.lua`;
    const entry = entries.find(entry => entry.path === `${script}.cache`);
    if (!entry) throw new Error(`Missing buff script: ${script}`);
    const installed = archive.data(entry);
    const backup = path.join(backupDirectory, `buff-${id}.lua.cache`);
    const backedUp = fs.existsSync(backup);
    if (mode === 'rollback' && !backedUp) throw new Error(`Missing backup: ${backup}`);
    const original = backedUp ? fs.readFileSync(backup) : installed;
    const patched = patchIcon(original, script);
    if (!installed.equals(original) && !installed.equals(patched)) {
      throw new Error(`Unexpected installed cache: ${script}`);
    }
    const replacement = mode === 'rollback' ? original : patched;
    return { entry, installed, original, replacement, backup, backedUp };
  });

  if (mode !== 'check') {
    const pending = changes.filter(change => !change.replacement.equals(change.installed));
    if (mode === 'install' && pending.length) {
      fs.mkdirSync(backupDirectory, { recursive: true });
      for (const change of changes) {
        if (!change.backedUp) fs.writeFileSync(change.backup, change.original, { flag: 'wx' });
      }
    }
    const fd = fs.openSync(archive.filename, 'r+');
    const attempted = [];
    try {
      for (const change of pending) {
        if (!archive.data(change.entry).equals(change.installed)) throw new Error(`Archive changed: ${change.entry.path}`);
        attempted.push(change);
        write(fd, change.entry, change.replacement);
      }
    } catch (error) {
      const restoreErrors = [];
      for (const { entry, installed } of attempted.reverse()) {
        try { write(fd, entry, installed); }
        catch (restoreError) { restoreErrors.push(restoreError); }
      }
      if (restoreErrors.length) throw new AggregateError([error, ...restoreErrors], 'Failed to restore the archive');
      throw error;
    } finally {
      fs.closeSync(fd);
    }
  }
  for (const { entry } of changes) {
    const icon = luaStrings(decodeCache(archive.data(entry))).find(value => [oldIcon, newIcon].includes(value.text));
    console.log(`${entry.path}: ${icon.text}`);
  }
} finally {
  archive.close();
}

function write(fd, entry, bytes) {
  replacePdeEntry(archive, fd, entry.directoryOffset, archive.blocks(entry.block, entry.size), bytes);
  if (!archive.data(entry).equals(bytes)) throw new Error(`Archive readback mismatch: ${entry.path}`);
}

function cacheCrc(cache, script) {
  let crc = 0;
  for (const bytes of [Buffer.from(`crc_key/${script}`), cache.subarray(24)]) {
    for (const byte of bytes) crc = ((crc >>> 8) ^ crcTable.readUInt32LE(((crc ^ byte) & 255) * 4)) >>> 0;
  }
  return crc;
}

function patchIcon(original, script) {
  if (original.readUInt32LE(8) !== 0 || original.readUInt32LE(16) !== cacheCrc(original, script)) {
    throw new Error(`Unexpected cache header or CRC: ${script}`);
  }
  const lua = decodeCache(original);
  const constants = luaStrings(lua).filter(value => value.kind === 'constant' && value.text === oldIcon);
  if (constants.length !== 1) throw new Error(`Expected one first aid icon constant: ${script}`);

  const patched = Buffer.from(original);
  // Both spaces are stored as literals in these caches. Validate the whole decoded chunk after editing them.
  for (const fragment of [' aid', ' kit']) {
    const offset = original.indexOf(fragment, 24);
    if (offset < 0 || original.indexOf(fragment, offset + 1) >= 0) throw new Error(`Ambiguous cache literal: ${script}`);
    patched[offset] = 0x5f;
  }
  patched.writeUInt32LE(cacheCrc(patched, script), 16);
  const expected = Buffer.from(lua);
  expected.write(newIcon, constants[0].offset + 4, newIcon.length, 'utf8');
  if (!decodeCache(patched).equals(expected)) throw new Error(`Unexpected Lua changes: ${script}`);
  return patched;
}
