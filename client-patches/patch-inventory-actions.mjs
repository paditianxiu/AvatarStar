import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { execFileSync } from 'node:child_process';
import { PdeArchive, luaStrings } from './pde-format.mjs';
import { appendResources } from './pde-batch.mjs';
import { embedOriginal, prototypes } from './lua-chunk.mjs';

const [installed, outputDirectory] = process.argv.slice(2);
if (!installed || !outputDirectory) {
  throw Error('Usage: node client-patches/patch-inventory-actions.mjs <installed PDE> <build directory>');
}
const patches = path.dirname(fileURLToPath(import.meta.url));
const compiler = path.join(patches, '../tools/unpdec/Release/Lua/luac.exe');
const output = path.resolve(outputDirectory);
fs.mkdirSync(output, { recursive: true });
const candidate = path.join(output, 'AvatarStar.pde');
fs.copyFileSync(installed, candidate, fs.constants.COPYFILE_EXCL);

const scripts = [
  ['scripts/lobby/push_cmd.lua', 'loudspeaker-push', 'AS_LOUDSPEAKER_V1'],
  ['scripts/lobby/personalinfo.lua', 'decompose-weapon', 'AS_DECOMPOSE_WEAPON_V1'],
];
const resources = new Map();
const archive = new PdeArchive(candidate);
try {
  const entries = new Map(archive.entries().map(entry => [entry.path, entry]));
  for (const [resource, name, marker] of scripts) {
    const entry = entries.get(resource);
    if (!entry || entry.type !== 1) throw Error(`Missing Lua resource ${resource}`);
    let original = archive.data(entry);
    if (luaStrings(original).some(value => value.text === marker)) {
      const embedded = prototypes(original).children[0];
      original = Buffer.concat([original.subarray(0, 12), original.subarray(embedded.start, embedded.end)]);
    }
    const source = path.join(output, `${name}.lua`);
    const binary = path.join(output, `${name}.luac`);
    const hook = fs.readFileSync(path.join(patches, `${name}.lua`), 'utf8');
    fs.writeFileSync(source, `local marker = "${marker}"
local function original() end
local function install()
${hook}
end
original()
local ok, err = pcall(install)
if not ok then print("${name}: " .. tostring(err)) end
`);
    execFileSync(compiler, ['-o', binary, source]);
    const replacement = embedOriginal(fs.readFileSync(binary), original);
    if (!luaStrings(replacement).some(value => value.text === marker)) throw Error(`Missing ${marker}`);
    fs.writeFileSync(binary, replacement);
    resources.set(resource, binary);
  }
} finally {
  archive.close();
}
const report = appendResources(candidate, resources);
console.log(JSON.stringify(report, null, 2));
fs.writeFileSync(path.join(output, 'pde-verification.json'), JSON.stringify(report, null, 2));

