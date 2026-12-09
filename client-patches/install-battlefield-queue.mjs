import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import { fileURLToPath } from 'node:url';
import { execFileSync } from 'node:child_process';
import { PdeArchive, sha256 } from '../tools/localization/client-localization.mjs';
import { replacePdeEntry } from './replace-pde-entry.mjs';
import { editChunk } from './patch-shop-weapon-upgrades.mjs';

const [mode, archivePath, backupPath, compilerPath] = process.argv.slice(2);
if (!['stage', 'install', 'rollback'].includes(mode) || !archivePath || !backupPath) {
  throw new Error('Usage: node install-battlefield-queue.mjs <stage|install|rollback> <AvatarStar.pde> <backup.luac> [PDE-luac.exe]');
}
const entryPath = 'scripts/lobby/battlegame.lua';
const originalHash = '84a538f8f7a360b19954b1dae1fa18faebe1bf0a50d30d98629f6ca60dd3fab3';
const knownHashes = new Set([
  originalHash,
  'cfb6d9cbbfa0eaafdd2b823ba782816e8642ed4e7d83a0135a886cfb2c3d43b4',
  '5ac8a28c07a8dbb3608e3a0688877328a63e0d69c3855094aaf9a90de0a18ec5',
  'da80b90cb483063ca1a0b29d0b1fe1e597296a1aaf7583fd8cb168afaa0f1590',
]);
const archive = new PdeArchive(path.resolve(archivePath));
const locate = () => archive.entries().find(entry => entry.path.toLowerCase() === entryPath);
try {
  const entry = locate();
  if (!entry) throw new Error(`Missing ${entryPath}`);
  const installed = archive.data(entry);
  const hasBackup = mode !== 'stage' && fs.existsSync(backupPath);
  const original = hasBackup ? fs.readFileSync(backupPath) : installed;
  if (sha256(original) !== originalHash) throw new Error('Unexpected battlefield lobby script version');
  const installedHash = sha256(installed);
  const patched = mode === 'rollback' ? null : patchBattlefieldQueue(original, compilerPath);
  const replacement = mode === 'rollback' ? original : patched;
  const blocks = archive.blocks(entry.block, Math.max(installed.length, original.length));
  if (replacement.length > blocks.length * 4096) throw new Error('Updated script exceeds the existing blocks');

  if (mode === 'stage') {
    fs.writeFileSync(backupPath, replacement, { flag: 'wx' });
  } else if (!installed.equals(replacement)) {
    if (!knownHashes.has(installedHash) && !(patched && installed.equals(patched))) {
      throw new Error('The lobby script does not match a known version');
    }
    const fd = fs.openSync(archive.filename, 'r+');
    try {
      if (mode === 'install' && !hasBackup) fs.writeFileSync(backupPath, original, { flag: 'wx' });
      try {
        replacePdeEntry(archive, fd, entry.directoryOffset, blocks, replacement);
        if (!archive.data(locate()).equals(replacement)) throw new Error('Archive readback mismatch');
      } catch (error) {
        replacePdeEntry(archive, fd, entry.directoryOffset, blocks, installed);
        throw error;
      }
    } finally {
      fs.closeSync(fd);
    }
  }
  console.log(`${mode}: ${entryPath} (${sha256(replacement)})`);
} finally {
  archive.close();
}

function compileAdapter(original, compiler) {
  const directory = fs.mkdtempSync(path.join(os.tmpdir(), 'avatarstar-battlefield-'));
  const output = path.join(directory, 'battlefield.luac');
  try {
    const source = fileURLToPath(new URL('./battlefield-queue.lua', import.meta.url));
    execFileSync(compiler, ['-s', '-o', output, source], { windowsHide: true });
    const compiled = fs.readFileSync(output);
    if (!compiled.subarray(0, 12).equals(original.subarray(0, 12))) {
      throw new Error('The adapter requires the PDE Lua compiler');
    }
    // A stock 5.1 compiler can have the same header. Walk the PDE prototype
    // layout as a second check before embedding it in the original module.
    editChunk(compiled, {});
    return compiled.subarray(12);
  } finally {
    if (fs.existsSync(output)) fs.unlinkSync(output);
    fs.rmdirSync(directory);
  }
}

function patchBattlefieldQueue(original, compiler = 'C:/Game/Remake-Game/tools/Lua/luac.exe') {
  const adapter = compileAdapter(original, compiler);
  const abc = (opcode, a, b, c) => opcode + (a << 6) + b * 2 ** 23 + (c << 14);
  const abx = (opcode, a, bx) => opcode + (a << 6) + bx * 16384;
  const move = (a, b) => abc(0, a, b, 0);
  const getglobal = (a, key) => abx(5, a, key);
  const test = (a, truthy) => abc(26, a, 0, truthy ? 1 : 0);
  const jump = count => abx(22, 0, 131071 + count);
  // The original call follows this hook and remains available if loading the adapter fails.
  function dispatch(register, helper, invoke, nativeLength) {
    return [getglobal(register, helper), test(register, false), jump(invoke.length + 1),
      ...invoke, jump(nativeLength)];
  }

  return editChunk(original, {
    'root/25'({ code, expect, constant, appendPrototype }) {
      expect(68, 0x145010b); // StateLobby:MatchingGame(mode, matchType)
      expect(69, abc(6, 6, 1, 0));
      expect(70, move(7, 3));
      expect(71, abc(28, 4, 4, 2));
      expect(45, abx(1, 3, 14)); // constant 14 is numeric zero, the quick-match type.
      const start = constant('LocalBattlefieldStart');
      const invoke = dispatch(4, start, [move(5, 2), ...code.slice(69, 72)], 4);
      // Run the compiled adapter only on the first quick-match click. The
      // closure inherits this module's environment from the PDE Lua VM.
      const bootstrap = [abx(36, 4, appendPrototype(adapter)), abc(28, 4, 1, 1)];
      return { at: 68, added: [
        abc(23, 0, 3, 14 + 255), jump(3 + bootstrap.length + invoke.length),
        getglobal(4, start), test(4, true), jump(bootstrap.length),
        ...bootstrap, ...invoke,
      ] };
    },
    'root/24/0'({ code, expect, constant }) {
      expect(7, 0x14100cb); // StateLobby:RequestMatchingProgress()
      expect(8, abc(28, 3, 2, 1));
      return { at: 7, added: dispatch(3, constant('LocalBattlefieldProgress'), [move(4, 2), code[8]], 2) };
    },
    'root/27'({ code, expect, constant }) {
      expect(13, 0xc1c08b); // StateLobby:CancelMatchingGame() in the quick-search branch
      expect(14, abc(28, 2, 2, 1));
      return { at: 13, added: dispatch(2, constant('LocalBattlefieldCancel'), [move(3, 1), code[14]], 2) };
    },
  }, {
    // Reclaim space in the existing PDE blocks using the matching callbacks' line tables.
    // Keep the lobby module's initialization code and line table intact.
    stripLineInfo: path => ['root/24/0', 'root/25', 'root/27', 'root/30'].includes(path) || path.startsWith('root/30/'),
  });
}

