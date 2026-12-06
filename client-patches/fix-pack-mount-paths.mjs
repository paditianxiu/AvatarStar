import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import {createHash} from 'node:crypto';
import {execFileSync} from 'node:child_process';
import {pathToFileURL} from 'node:url';
import {PdeArchive, luaStrings} from './pde-format.mjs';
import {appendResources} from './pde-batch.mjs';

const names = new Map([
    ['avatarstar_actors.pde', 'AvatarStar_actors.pde'],
    ['avatarstar_costumes.pde', 'AvatarStar_costumes.pde'],
    ['actors-pack-status.log', 'actors-pack-status.log'],
    ['costume-pack-status.log', 'costume-pack-status.log'],
]);

export function makeMountPathsRelative(bytes) {
    const chunks = [];
    const changes = [];
    let start = 0;
    for (const {kind,text,offset,end} of luaStrings(bytes)) {
        if (kind !== 'constant' || !text || !/^(?:[A-Z]:[\\/]|[\\/]{2})/i.test(text)) continue;
        const name = names.get(text.split(/[\\/]/).at(-1).toLowerCase());
        if (!name) continue;
        const relative = `./${name}`;
        const chunk = Buffer.from(relative+'\0');
        const size = Buffer.alloc(4);
        size.writeUInt32LE(chunk.length);
        chunks.push(bytes.subarray(start,offset),size,chunk);
        changes.push({from:text,to:relative});
        start = end;
    }
    if (!changes.length) return {bytes,changes};
    chunks.push(bytes.subarray(start));
    return {bytes:Buffer.concat(chunks),changes};
}

async function main() {
    const [game,output,luac] = process.argv.slice(2);
    assert(luac, 'Usage: node fix-pack-mount-paths.mjs <game directory> <new output directory> <luac.exe>');
    const mainPack = 'AvatarStar.pde';
    const installed = path.join(game,mainPack);
    fs.mkdirSync(output);
    const archive = new PdeArchive(installed);
    const overlays = new Map();
    const patchedScripts = [];
    try {
        const entries = new Map(archive.entries().filter(entry => entry.type === 1).map(entry => [entry.path.toLowerCase(),entry]));
        for (const hook of ['scripts/state_select_character.lua','scripts/newsys/custommaps.lua']) {
            assert(entries.has(hook),hook);
            const {bytes,changes} = makeMountPathsRelative(archive.data(entries.get(hook)));
            const constants = new Set(luaStrings(bytes).filter(item => item.kind === 'constant').map(item => item.text));
            for (const name of names.values()) assert(constants.has(`./${name}`),`${hook} is missing ${name}`);
            assert.equal(makeMountPathsRelative(bytes).changes.length,0,hook);
            if (!changes.length) continue;
            const filename = path.resolve(output,path.basename(hook)+'c');
            fs.writeFileSync(filename,bytes);
            execFileSync(luac,['-p',filename]);
            overlays.set(hook,filename);
            patchedScripts.push({hook,changes});
        }
    } finally {
        archive.close();
    }
    assert(overlays.size,'The installed hooks already use portable paths');
    const hash = async filename => {
        const result = createHash('sha256');
        for await (const chunk of fs.createReadStream(filename)) result.update(chunk);
        return result.digest('hex');
    };
    const candidate = path.join(output,mainPack);
    fs.copyFileSync(installed,candidate,fs.constants.COPYFILE_EXCL);
    const baseSha256 = await hash(candidate);
    const report = appendResources(candidate,overlays);
    const sha256 = await hash(candidate);
    fs.writeFileSync(path.join(output,'mount-path-verification.json'),JSON.stringify({baseSha256,sha256,patchedScripts,...report},null,2));
    console.log(JSON.stringify({baseSha256,sha256,patchedScripts,...report},null,2));
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) await main();
