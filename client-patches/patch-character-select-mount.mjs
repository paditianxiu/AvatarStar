import fs from 'node:fs';
import path from 'node:path';
import {spawnSync} from 'node:child_process';
import {PdeArchive, sha256} from './pde-format.mjs';
import {embedOriginal} from './lua-chunk.mjs';
import {appendResources} from './pde-batch.mjs';

const [build, destination, game = 'C:/Game/AvatarStar'] = process.argv.slice(2);
if (!build || !destination) throw Error('Usage: patch-character-select-mount.mjs <installed build report directory> <output> [game]');
const mainName = 'AvatarStar.pde';
const scriptPath = 'scripts/state_select_character.lua';
const installed = path.join(game, mainName);
const report = JSON.parse(fs.readFileSync(path.join(build, 'pack-verification.json'), 'utf8'));
for (const pack of report.archives) {
  const filename = path.join(game, pack.name);
  if (fs.statSync(filename).size !== pack.bytes || sha256(fs.readFileSync(filename)) !== pack.sha256) {
    throw Error('Installed archive does not match the verified build: ' + pack.name);
  }
}
report.installed = report.archives.map(({name, bytes, sha256}) => ({name, bytes, sha256}));
report.replacements = [mainName];

const archive = new PdeArchive(installed);
let original;
try {
  const entry = archive.entries().find(entry => entry.path.toLowerCase() === scriptPath);
  if (!entry) throw Error('Missing character selection script');
  original = archive.data(entry);
} finally {
  archive.close();
}

fs.mkdirSync(destination);
const source = path.resolve(destination, 'state_select_character.lua');
const compiled = path.resolve(destination, 'state_select_character.luac');
// Match the existing lobby mount, but run it before the selection script creates its preview.
const mount = fs.readFileSync(new URL('./mount-actor-pack.lua', import.meta.url), 'utf8');
fs.writeFileSync(source, mount);
const compiler = path.resolve('tools/unpdec/Release/Lua/luac.exe');
const result = spawnSync(compiler, ['-o', compiled, source], {encoding: 'utf8'});
if (result.status !== 0) throw result.error ?? Error(result.stderr || result.stdout);
fs.writeFileSync(compiled, embedOriginal(fs.readFileSync(compiled), original));
const output = path.join(destination, mainName);
fs.copyFileSync(installed, output);
const patch = appendResources(output, new Map([[scriptPath, compiled]]));
const main = report.archives.find(archive => archive.name === mainName);
main.bytes = patch.newSize;
main.files = patch.afterFiles;
main.sha256 = sha256(fs.readFileSync(output));
const updated = patch.resources[0];
report.inventory[scriptPath] = {archive: mainName, bytes: updated.size, sha256: updated.sha256, changed: true};
report.repairCaches++;
fs.writeFileSync(path.join(destination, 'pack-verification.json'), JSON.stringify(report, null, 2));
console.log(JSON.stringify({main, replacement: updated}, null, 2));
