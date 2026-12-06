import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import {createHash} from 'node:crypto';
import {execFile, execFileSync} from 'node:child_process';
import {promisify} from 'node:util';
import {readSkeleton, writeSkeleton} from './actor-mesh.mjs';
import {PdeArchive, decodeCache, sha256} from './pde-format.mjs';
import {cacheChecksum, cacheHeader, encodeCache, rekeyCache} from './cache-format.mjs';
import {decodeCacheNative} from './cache-native.mjs';
import {extendAnimation, splitAnimation} from './character-rig-animation.mjs';
import {embedOriginal} from './lua-chunk.mjs';
import {makeMountPathsRelative} from './fix-pack-mount-paths.mjs';

const [gameDirectory, output, adapter, compiler, ...modelDirs] = process.argv.slice(2);
assert(compiler && modelDirs.length, 'Usage: node build-costume-pack.mjs <game directory> <new output directory> <PackAdapter.dll> <luac.exe> <converted model directory> ...');
const exec = promisify(execFile);
const game = path.resolve(gameDirectory);
const stage = path.resolve(output);
const limit = 0x80000000;
const main = 'AvatarStar.pde';
const actors = 'AvatarStar_actors.pde';
const costumes = 'AvatarStar_costumes.pde';
const names = [main, actors, costumes];
const marker = 'costumes/pack.mounted';
const hooks = new Set(['scripts/state_select_character.lua', 'scripts/newsys/custommaps.lua']);
const skeleton = 'skeleton/basemodel.skel.cache';
const assetPath = /^mesh\/character\/thirdperson\/avatar\/(?:head\/(?:hair|helmet)\/(?:mesh|tex)|skin\/tex)_custom_[a-z0-9_]+\.(?:mesh|dds)\.cache$/;
const animationPath = /^animation\/character\/.+\.anim\.cache$/;
const battlePath = 'animation/character/thirdperson/';
const batches = new Map(names.map(name => [name, new Map()]));
const installed = new Map();
const input = new Map();
const jobs = [];
const rigs = [];
const samples = [];
const assetPrefix = 'mesh/character/thirdperson/avatar';

async function hashFile(filename) {
    const hash = createHash('sha256');
    for await (const chunk of fs.createReadStream(filename)) hash.update(chunk);
    return hash.digest('hex');
}

function writeResource(pack, resource, bytes) {
    const batch = batches.get(pack);
    assert(!batch.has(resource), `Duplicate ${resource}`);
    const filename = path.join(stage, 'payloads', pack, resource);
    fs.mkdirSync(path.dirname(filename), {recursive:true});
    fs.writeFileSync(filename, bytes);
    batch.set(resource, {filename, hash:sha256(bytes)});
}

function queueCache(pack, resource, raw, template) {
    // PackAdapter compresses the payload. Keep the cache type and version from its template.
    const job = { file:resource, pack, input:path.join(stage,'compression',`${jobs.length}.raw`),
        output:path.join(stage,'compression',`${jobs.length}.qlz`), header:template.subarray(0,8) };
    fs.writeFileSync(job.input,raw);
    jobs.push(job);
}

function get(resource) {
    const entry = input.get(resource);
    assert(entry, resource);
    return entry.archive.data(entry.entry);
}

function loadAssets(folder, prefix, resource = '') {
    for (const item of fs.readdirSync(folder,{withFileTypes:true})) {
        const relative = resource + item.name;
        const filename = path.join(folder,item.name);
        if (item.isDirectory()) {
            loadAssets(filename,prefix,relative+'/');
        } else {
            assert(item.isFile() && assetPath.test(relative) && relative.includes(`_custom_${prefix}_`),relative);
            assert(!input.has(relative), `Costume is already installed: ${relative}`);
            const cache = fs.readFileSync(filename);
            assert.equal(cacheChecksum(cache,'/'+relative.slice(0,-6)),cache.readUInt32LE(cacheHeader(cache).base+4),relative);
            writeResource(costumes,relative,cache);
        }
    }
}

fs.mkdirSync(stage);
fs.mkdirSync(path.join(stage,'compression'));
const archives = [];
try {
    for (const name of names) {
        const filename = path.join(game,name);
        if (name === costumes && !fs.existsSync(filename)) continue;
        const archive = new PdeArchive(filename);
        archives.push(archive);
        installed.set(name,{name,bytes:archive.size,sha256:await hashFile(filename)});
        for (const entry of archive.entries().filter(entry => entry.type === 1)) {
            const resource = entry.path.toLowerCase();
            assert(!input.has(resource), `Resource already exists in multiple packs: ${resource}`);
            input.set(resource,{name,archive,entry});
        }
    }
    const skeletonCache = get(skeleton);
    const originalSkeleton = decodeCache(skeletonCache,false);
    const originalBones = readSkeleton(originalSkeleton);
    const nativeBones = originalBones.slice(0,69);
    assert(nativeBones[1]?.name === 'root' && nativeBones.at(-1)?.name === 'ankleIK_r');
    const nativeNames = nativeBones.map(bone => bone.name).filter(Boolean);
    const combined = [...originalBones];
    for (const directory of modelDirs) {
        const model = JSON.parse(fs.readFileSync(path.join(directory,'model-verification.json'),'utf8'));
        const {key} = model;
        assert(/^[a-z0-9_]+$/.test(key));
        const prefix = `${key}_rig_`;
        assert(!combined.some(bone => bone.name.startsWith(prefix)), `Rig already exists: ${prefix}`);
        const modelBones = readSkeleton(decodeCache(fs.readFileSync(path.join(directory,'rig',skeleton)),false));
        assert(writeSkeleton(modelBones.slice(0,originalBones.length)).equals(originalSkeleton),key);
        const branch = modelBones.slice(originalBones.length);
        const shift = combined.length - originalBones.length;
        assert(branch.length && branch.every(bone => bone.name.startsWith(prefix)),key);
        combined.push(...branch.map(bone => ({...bone, parent:bone.parent < originalBones.length ? bone.parent : bone.parent+shift})));
        const costumeBones = branch.map(bone => ({...bone,name:bone.name.slice(prefix.length)}));
        const previewPose = model.previewPose;
        if (previewPose) assert(Object.keys(previewPose).length===costumeBones.length &&
            costumeBones.every(bone => Object.hasOwn(previewPose,bone.name)), `Unexpected preview pose joints: ${key}`);
        rigs.push({nativeBones,prefix,costumeBones,previewPose});
        loadAssets(path.join(directory,'assets'),key);
    }
    const skeletonBytes = encodeCache(writeSkeleton(combined),skeletonCache,'/'+skeleton.slice(0,-6));
    writeResource(main,skeleton,skeletonBytes);
    if (!input.has(marker)) writeResource(costumes,marker,Buffer.from('AvatarStar costume resources v1\n'));

    let hookCode;
    if (!input.has(marker)) {
        const source = fs.readFileSync(new URL('./mount-costume-pack.lua',import.meta.url),'utf8');
        const script = path.join(stage,'mount-costume-pack.lua');
        const compiled = path.join(stage,'mount-costume-pack.luac');
        fs.writeFileSync(script,source);
        execFileSync(compiler,['-o',compiled,script]);
        hookCode = fs.readFileSync(compiled);
    }
    for (const hook of hooks) assert(input.get(hook)?.name === main,hook);

    for (const [resource,item] of input) {
        if (resource === skeleton) continue;
        const bytes = item.archive.data(item.entry);
        if (hooks.has(resource)) {
            const patched = makeMountPathsRelative(hookCode ? embedOriginal(hookCode,bytes) : bytes).bytes;
            const filename = path.join(stage,resource.replaceAll('/','_'));
            fs.writeFileSync(filename,patched);
            execFileSync(compiler,['-p',filename]);
            writeResource(main,resource,patched);
            continue;
        }
        if (animationPath.test(resource)) {
            const raw = decodeCache(bytes,false);
            const prior = splitAnimation(raw);
            const trackNames = new Set(prior.tracks.map(track => track.name));
            if (nativeNames.every(name => trackNames.has(name))) {
                const pack = resource.startsWith(battlePath) ? costumes : main;
                let updated = raw;
                for (const rig of rigs) {
                    assert(!prior.tracks.some(track => track.name.startsWith(rig.prefix)),resource);
                    const isShopPreview = resource === 'animation/character/avatar/idlea.anim.cache' ||
                        resource.startsWith('animation/character/card/');
                    const result = extendAnimation(updated,rig,isShopPreview ? rig.previewPose : undefined);
                    assert.equal(result.addedTracks,rig.costumeBones.length,resource);
                    updated = result.bytes;
                }
                const group = resource.split('/')[2];
                if (!samples.some(sample => sample.group === group)) samples.push({group,resource,pack,oldTracks:prior.tracks.length});
                queueCache(pack,resource,updated,bytes);
                continue;
            }
        }
        const pack = assetPath.test(resource) || resource === marker ? costumes : item.name;
        writeResource(pack,resource,bytes);
    }
    assert(samples.some(sample => sample.group === 'avatar') && samples.some(sample => sample.group === 'card'), 'Missing preview tracks');
    assert(samples.some(sample => sample.group === 'thirdperson'), 'Missing combat tracks');
    assert(batches.get(costumes).has(`${assetPrefix}/head/helmet/mesh_custom_naxida_head_lod0.mesh.cache`), 'Original costume was not moved');
    console.log('Prepared resource files and animation replacements', jobs.length);
} finally {
    for (const archive of archives) archive.close();
}

const work = path.join(stage,'compression','jobs.json');
fs.writeFileSync(work,JSON.stringify(jobs.map(({input,output}) => ({input,output}))));
const compressed = await exec('dotnet',[adapter,'compress-list',work,path.join(stage,'compression','completed.txt')]);
fs.writeFileSync(path.join(stage,'compression.log'),compressed.stdout+compressed.stderr);
for (const job of jobs) {
    const raw = fs.readFileSync(job.input);
    const qlz = fs.readFileSync(job.output);
    const bytes = Buffer.alloc(33+qlz.length);
    job.header.copy(bytes);
    bytes.writeUInt32LE(9+qlz.length,12);
    bytes.writeUInt32LE(1,20);
    bytes[24] = 0x6f;
    bytes.writeUInt32LE(9+qlz.length,25);
    bytes.writeUInt32LE(raw.length,29);
    qlz.copy(bytes,33);
    const cache = rekeyCache(bytes,'/'+job.file.slice(0,-6));
    assert(decodeCacheNative(cache,false,{fill:0xcd}).equals(raw),job.file);
    writeResource(job.pack,job.file,cache);
}
console.log('All animation caches compressed and decoded with native codec');

const payload = path.join(stage,'payloads');
const results = await Promise.allSettled(names.map(async name => {
    const filename = path.join(stage,name);
    const {stdout,stderr} = await exec('dotnet',[adapter,'pack',path.join(payload,name),filename]);
    fs.writeFileSync(filename+'.pack.log',stdout+stderr);
    const batch = batches.get(name);
    const archive = new PdeArchive(filename);
    try {
        assert(archive.size < limit, `${name} exceeds the native signed 2 GiB seek limit`);
        const files = archive.entries().filter(entry => entry.type === 1);
        assert.equal(files.length,batch.size,name);
        for (const entry of files) {
            const resource = entry.path.toLowerCase();
            assert.equal(sha256(archive.data(entry)),batch.get(resource)?.hash,`${name}:${resource}`);
        }
    } finally {
        archive.close();
    }
    const result = {name,bytes:fs.statSync(filename).size,files:batch.size,sha256:await hashFile(filename)};
    console.log('Rebuilt and verified',result);
    return result;
}));
const errors = results.filter(result => result.status === 'rejected');
if (errors.length) throw new AggregateError(errors.map(result => result.reason),'Archive build failed');
const packed = results.map(result => result.value);
const unique = new Set();
for (const batch of batches.values()) {
    for (const resource of batch.keys()) {
        assert(!unique.has(resource),resource);
        unique.add(resource);
    }
}
assert([...input.keys()].every(resource => unique.has(resource)), 'An installed resource was lost');
const report = {installed:[...installed.values()],archives:packed,files:unique.size,animations:jobs.length,samples,
    rigBranches:rigs.map(rig => ({prefix:rig.prefix,bones:rig.costumeBones.length}))};
fs.writeFileSync(path.join(stage,'pack-verification.json'),JSON.stringify(report,null,2));
