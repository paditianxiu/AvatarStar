import fs from 'node:fs';
import path from 'node:path';
import {spawnSync} from 'node:child_process';
import {PdeArchive, decodeCache, sha256} from './pde-format.mjs';
import {rekeyCache} from './cache-format.mjs';
import {readActorMesh, readSkeleton} from './actor-mesh.mjs';
import {splitAnimation} from './character-rig-animation.mjs';
import {prototypes} from './lua-chunk.mjs';

const [manifestFile, output, game = 'C:/Game/AvatarStar'] = process.argv.slice(2);
if (!manifestFile || !output) throw Error('Usage: node remove-finalcombat-costumes.mjs <import manifest> <new build directory> [game directory]');
const manifest = JSON.parse(fs.readFileSync(manifestFile, 'utf8'));
const names = ['AvatarStar.pde', 'AvatarStar_actors.pde'];
const base = manifest.baseline;
const canonical = resource => resource.replace(/^\//, '').toLowerCase();
const archives = names.map(name => ({name, archive: new PdeArchive(path.join(game, name))}));
const source = new Map();
const removed = new Set();
const dependencies = new Set();
const replacements = new Map();
const prefix = 'fca_rig_';
const inventory = Object.create(null);
const built = [];
const installed = [];

function read(resource) {
  const item = source.get(resource);
  if (!item) throw Error('Missing installed resource ' + resource);
  return item.archive.data(item.entry);
}

function save(root, resource, bytes) {
  const filename = path.join(root, resource);
  fs.mkdirSync(path.dirname(filename), {recursive: true});
  fs.writeFileSync(filename, bytes);
}

function collectMeshMaterials(resource) {
  const mesh = readActorMesh(decodeCache(read(resource), false), 10);
  for (const {material} of mesh.primitives) {
    if (!material) continue;
    for (const name of material.vs) dependencies.add(canonical(`shader/${name}.vd9.cache`));
    for (const name of material.ps) dependencies.add(canonical(`shader/${name}.pd9.cache`));
    for (const texture of material.textures.flat()) dependencies.add(canonical(texture.path + '.cache'));
  }
}

try {
  for (const {name, archive} of archives) {
    installed.push({name, bytes: archive.size, sha256: sha256(fs.readFileSync(path.join(game, name)))});
    for (const entry of archive.entries()) {
      if (entry.type !== 1) continue;
      const key = canonical(entry.path);
      if (source.has(key)) throw Error('Duplicate installed resource ' + key);
      source.set(key, {name, archive, entry});
    }
  }

  for (const card of manifest.cards) {
    for (const model of card.models) {
      const resource = canonical(model.path + '.cache');
      if (source.has(resource)) removed.add(resource);
    }
  }
  for (const resource of source.keys()) {
    if (/^mesh\/character\/thirdperson\/avatar\/.*(?:\/mesh_fca_|\/tex_fca_hidden_skin_)/.test(resource) ||
        resource === 'skeleton/fca_preview.skel.cache') removed.add(resource);
  }
  if (!removed.size) throw Error('No installed Final Combat costumes found');

  // Only strip materials unique to the costume meshes. Imported weapons can
  // share the same texture or shader, and map assets have their own paths.
  for (const resource of removed) {
    if (resource.endsWith('.mesh.cache')) collectMeshMaterials(resource);
  }
  const costumeMaterials = new Set([...dependencies].filter(resource => source.has(resource) &&
    /^(?:finalcombat\/assets\/mesh\/character\/|shader\/fca_)/.test(resource) &&
    !fs.existsSync(path.join(base, resource))));
  dependencies.clear();
  for (const resource of source.keys()) {
    if (/^(?:mesh\/weapon\/fca_|finalcombat\/).*\.mesh\.cache$/.test(resource)) collectMeshMaterials(resource);
  }
  for (const resource of costumeMaterials) {
    if (!dependencies.has(resource)) removed.add(resource);
  }

  const skeleton = 'skeleton/basemodel.skel.cache';
  const nativeSkeleton = fs.readFileSync(path.join(base, skeleton));
  const originalBones = readSkeleton(decodeCache(nativeSkeleton, false));
  const installedBones = readSkeleton(decodeCache(read(skeleton), false)).filter(bone => !bone.name.startsWith(prefix));
  if (JSON.stringify(originalBones) !== JSON.stringify(installedBones)) throw Error('Native skeleton differs from the baseline');
  replacements.set(skeleton, nativeSkeleton);

  const previewScript = 'scripts/sys/comfuc.lua';
  const previewChunk = read(previewScript);
  if (previewChunk.includes(Buffer.from('/skeleton/fca_preview.skel'))) {
    const {children} = prototypes(previewChunk);
    if (children.length !== 2 || !previewChunk.subarray(children[1].start, children[1].end).includes(Buffer.from('fca_hidden_skin'))) {
      throw Error('Unknown costume preview hook');
    }
    const restored = Buffer.concat([previewChunk.subarray(0, 12), previewChunk.subarray(children[0].start, children[0].end)]);
    prototypes(restored);
    if (restored.includes(Buffer.from('/skeleton/fca_preview.skel'))) throw Error('Nested costume preview hook');
    replacements.set(previewScript, restored);
  }

  const weaponSets = new Map(manifest.animations.map(set => [set.id, set.base]));
  const animationPaths = [...source.keys()].filter(resource => /^animation\/character\/.+\.anim\.cache$/.test(resource));
  for (const resource of animationPaths) {
    const raw = decodeCache(read(resource), false);
    if (!raw.includes(Buffer.from(prefix))) continue;
    const {tracks, tail} = splitAnimation(raw);
    const kept = tracks.filter(track => !track.name.startsWith(prefix));
    if (kept.length === tracks.length) continue;
    const header = Buffer.from(raw.subarray(0, 8));
    header.writeUInt32LE(kept.length, 4);
    const restored = Buffer.concat([header, ...kept.map(track => track.bytes), tail]);
    const set = resource.match(/^animation\/character\/thirdperson\/male\/([^/]+)\//)?.[1];
    const nativePath = weaponSets.has(set) ? resource.replace(`/male/${set}/`, `/male/${weaponSets.get(set)}/`) : resource;
    const baseline = fs.readFileSync(path.join(base, nativePath));
    if (!decodeCache(baseline, false).equals(restored)) throw Error('Native tracks differ in ' + resource);
    const bytes = nativePath === resource ? baseline : rekeyCache(baseline, '/' + resource.slice(0, -6));
    if (!decodeCache(bytes, false).equals(restored)) throw Error('Animation cache readback differs in ' + resource);
    replacements.set(resource, bytes);
  }
  console.log(`Prepared removal of ${removed.size} resources and restoration of ${replacements.size} resources`);
  fs.mkdirSync(output);
  const adapter = path.resolve('.tmpbuild/pde-rebuild/pack-adapter/bin/Release/net8.0/PackAdapter.dll');
  for (const name of names) {
    const tree = path.join(output, name + '.resources');
    fs.mkdirSync(tree);
    let files = 0;
    for (const [resource, item] of source) {
      if (item.name !== name || removed.has(resource)) continue;
      const bytes = replacements.get(resource) ?? item.archive.data(item.entry);
      save(tree, resource, bytes);
      inventory[resource] = {archive: name, sha256: sha256(bytes)};
      files++;
    }
    console.log(`Extracted ${files} resources for ${name}`);
    const candidate = path.join(output, name);
    const result = spawnSync('dotnet', [adapter, 'pack', path.resolve(tree), path.resolve(candidate)], {encoding: 'utf8'});
    fs.writeFileSync(path.join(output, name + '.pack.log'), (result.stdout ?? '') + (result.stderr ?? ''));
    if (result.error || result.status !== 0) throw result.error ?? Error('Packing failed for ' + name);
    const rebuilt = new PdeArchive(candidate);
    try {
      if (rebuilt.size >= 0x80000000) throw Error('Archive exceeds the client seek limit');
      const entries = rebuilt.entries().filter(entry => entry.type === 1);
      if (entries.length !== files) throw Error('Rebuilt inventory count differs for ' + name);
      for (const entry of entries) {
        const expected = inventory[canonical(entry.path)];
        if (expected?.archive !== name || sha256(rebuilt.data(entry)) !== expected.sha256) {
          throw Error('Archive readback differs for ' + entry.path);
        }
      }
      built.push({name, files, bytes: rebuilt.size, sha256: sha256(fs.readFileSync(candidate))});
    } finally {
      rebuilt.close();
    }
    console.log(`Verified ${files} resources in ${name}`);
  }
  const report = {installed, archives: built, files: Object.keys(inventory).length, repairCaches: replacements.size,
    removed: [...removed].sort(), restored: [...replacements.keys()].sort()};
  fs.writeFileSync(path.join(output, 'pack-verification.json'), JSON.stringify(report, null, 2));
} finally {
  for (const {archive} of archives) archive.close();
}
