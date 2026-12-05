import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import {execFileSync} from 'node:child_process';
import {PdeArchive, sha256} from './pde-format.mjs';
import {appendResources} from './pde-batch.mjs';
import {embedOriginal, prototypes} from './lua-chunk.mjs';

const [game, output, luac, ...args] = process.argv.slice(2);
assert(args.length && args.length % 2 === 0, 'Usage: node patch-avatar-card-text.mjs <game directory> <new output directory> <compatible luac.exe> <text key> <display name> ...');
const pairs = [];
for (let i = 0; i < args.length; i += 2) {
    const [id,name] = args.slice(i,i+2);
    assert(/^[a-z_0-9]+$/.test(id) && name && !/[\x00-\x1f\x7f]/.test(name));
    assert(!pairs.some(([key]) => key === id),id);
    pairs.push([id,name]);
}
fs.mkdirSync(output);
const resource = 'scripts/game_text.lua';
const archiveName = 'AvatarStar_zh_cn.pde';
const installed = path.join(game, archiveName);
const archive = new PdeArchive(installed);
let original;
try {
    original = archive.data(archive.entries().find(entry => entry.type === 1 && entry.path.toLowerCase() === resource));
} finally {
    archive.close();
}
for (const [id] of pairs) assert(!original.includes(Buffer.from(id)), `The locale already contains ${id}`);
const overlay = path.join(output, 'text-overlay.lua');
const compiled = path.join(output, 'text-overlay.luac');
fs.writeFileSync(overlay, `local function original() end
local function install()
${pairs.map(([id,name]) => `    game:AddUTF8Text(${JSON.stringify(id)}, ${JSON.stringify(name)})`).join('\n')}
end
install()
original()
`);
execFileSync(luac, ['-o', compiled, overlay]);
const patched = embedOriginal(fs.readFileSync(compiled), original);
const child = prototypes(patched).children[0];
assert(patched.subarray(child.start, child.end).equals(original.subarray(12)));
for (const [id,name] of pairs) {
    assert(patched.includes(Buffer.from(id)) && patched.includes(Buffer.from(name)));
}
fs.writeFileSync(compiled, patched);
execFileSync(luac, ['-p', compiled]);
const target = path.join(output, archiveName);
fs.copyFileSync(installed, target, fs.constants.COPYFILE_EXCL);
const appended = appendResources(target, new Map([[resource, compiled]]));
const report = {
    ...appended,
    installedSha256: sha256(fs.readFileSync(installed)),
    sha256: sha256(fs.readFileSync(target)),
};
fs.writeFileSync(path.join(output, 'pack-verification.json'), JSON.stringify(report, null, 2));
console.log(JSON.stringify(report, null, 2));
