import fs from 'node:fs';
import path from 'node:path';
import {PdeArchive, decodeCache, sha256} from './pde-format.mjs';
import {cacheHeader, encodeCache} from './cache-format.mjs';
import {readActorMesh, readSkeleton, writeSkeleton} from './actor-mesh.mjs';
import {splitAnimation} from './character-rig-animation.mjs';
import {modelPose} from './retarget-skin.mjs';

// Resize the costumes and their private animation tracks in an installed build.
// Uniform scaling about the skeleton origin (at ground level) also scales the
// skinned pose when applied to mesh positions, bind poses and key translations.
const [manifestPath, outputPath, game = 'C:/Game/AvatarStar', target = '2', originalSuffix = ''] = process.argv.slice(2);
if (!manifestPath || !outputPath) {
  throw Error('Usage: scale-installed-costumes.mjs <costume-manifest> <new-output> [game-directory] [target-scale] [original-archive-suffix]');
}
const manifest = JSON.parse(fs.readFileSync(manifestPath, 'utf8').replace(/^\uFEFF/, ''));
const costumePrefix = manifest.rig.prefix;
const costumeMeshes = new Map(manifest.cards.flatMap(card => card.models.map(model => [model.path + '.cache', model.vertices])));
const targetScale = Number(target);
if (!Number.isFinite(targetScale) || targetScale <= 0) throw Error('Expected a positive target scale');
if (originalSuffix && !/^\.[a-z0-9.-]+\.bak$/i.test(originalSuffix)) throw Error('Invalid backup suffix');
const skeletonPath = 'skeleton/basemodel.skel.cache';
const isCostumeBone = name => name.startsWith(costumePrefix);
if (costumePrefix !== 'fca_rig_' || costumeMeshes.size === 0) throw Error('Missing costume rig manifest');

function scalePositions(buffer, stride, factor, reference = null) {
  for (let offset = 0; offset < buffer.length; offset += stride) {
    for (let axis = 0; axis < 12; axis += 4) {
      const position = buffer.readFloatLE(offset + axis) * factor;
      if (!Number.isFinite(position)) throw Error('Non-finite position');
      const scaled = reference === null ? position : reference.readFloatLE(offset + axis) * factor;
      if (reference !== null && Math.fround(scaled) !== buffer.readFloatLE(offset + axis)) {
        throw Error('Scaled position differs from the expected float32 value');
      }
      buffer.writeFloatLE(reference === null ? scaled : reference.readFloatLE(offset + axis), offset + axis);
    }
  }
}

function scaleMesh(raw, version, factor, expectedVertices, boneNames, reference) {
  const mesh = readActorMesh(raw, version);
  if (mesh.type !== 2 || !mesh.bones.length || mesh.bones.some(name => !boneNames.has(name))) {
    throw Error('Mesh must use the costume bone palette');
  }
  if (mesh.physics.some(value => value !== 0)) throw Error('Unexpected costume physics data');
  const vertices = mesh.primitives.reduce((sum, primitive) => sum + primitive.vertices, 0);
  if (vertices !== expectedVertices) throw Error('Costume vertex count differs from the manifest');
  const original = reference && readActorMesh(reference, version);
  scalePositions(mesh.bounds, 12, factor, original?.bounds);
  mesh.primitives.forEach((primitive, index) => scalePositions(primitive.vb, 64, factor, original?.primitives[index].vb));
}

const archives = ['AvatarStar.pde', 'AvatarStar_actors.pde'].map(name => new PdeArchive(path.join(game, name + originalSuffix)));
try {
  const inventory = new Map();
  for (const archive of archives) {
    for (const entry of archive.entries()) {
      if (entry.type !== 1) continue;
      const file = entry.path.toLowerCase();
      if (inventory.has(file)) throw Error('Duplicate resource ' + file);
      inventory.set(file, {archive, entry});
    }
  }
  for (const file of [skeletonPath, ...costumeMeshes.keys()]) {
    if (!inventory.has(file)) throw Error('Missing resource ' + file);
  }
  const getCache = file => inventory.get(file).archive.data(inventory.get(file).entry);
  const skeletonCache = getCache(skeletonPath);
  const skeletonRaw = decodeCache(skeletonCache, false);
  const bones = readSkeleton(skeletonRaw);
  const nativeHead = bones.findIndex(bone => bone.name === 'head');
  const costumeHead = bones.findIndex(bone => bone.name === costumePrefix + 'head');
  const costumeRoot = bones.find(bone => bone.name === costumePrefix);
  const modelPoses = modelPose(bones);
  const sourceScale = modelPoses[costumeHead]?.position[1] / modelPoses[nativeHead]?.position[1];
  if (!Number.isFinite(sourceScale) || Math.abs(sourceScale - 1) > 1e-6 ||
      costumeRoot?.parent !== 0 || costumeRoot.position.some(value => value !== 0)) {
    throw Error('Expected the original repaired costume size and a ground-level root');
  }
  const boneNames = new Set(bones.filter(bone => isCostumeBone(bone.name)).map(bone => bone.name));
  const resizedBones = bones.map(bone => isCostumeBone(bone.name)
    ? {...bone, position: bone.position.map(value => value * targetScale)}
    : bone);
  const resizedSkeleton = writeSkeleton(resizedBones);
  const resizedPoses = modelPose(readSkeleton(resizedSkeleton));
  for (let i = 0; i < bones.length; i++) {
    const expected = isCostumeBone(bones[i].name) ? targetScale : 1;
    if (resizedPoses[i].position.some((value, axis) => Math.abs(value - modelPoses[i].position[axis] * expected) > 1e-7)) {
      throw Error('Global bind pose scale mismatch on ' + bones[i].name);
    }
  }
  if (!writeSkeleton(bones).equals(skeletonRaw)) throw Error('Skeleton does not round-trip');

  fs.mkdirSync(outputPath);
  const report = {scale: targetScale, cards: manifest.cards.length, meshes: 0, vertices: 0, clips: 0, tracks: 0, frames: 0, groups: {}, resources: {}};
  function save(file, originalCache, raw) {
    const destination = path.join(outputPath, 'resources', file);
    fs.mkdirSync(path.dirname(destination), {recursive: true});
    fs.writeFileSync(destination, encodeCache(raw, originalCache, '/' + file.slice(0, -6)));
    report.resources[file] = sha256(raw);
  }
  save(skeletonPath, skeletonCache, resizedSkeleton);
  for (const [file, vertices] of costumeMeshes) {
    const cache = getCache(file);
    const original = decodeCache(cache, false);
    const scaled = Buffer.from(original);
    const {version} = cacheHeader(cache);
    scaleMesh(scaled, version, targetScale, vertices, boneNames);
    const restored = Buffer.from(scaled);
    scaleMesh(restored, version, targetScale, vertices, boneNames, original);
    if (!restored.equals(original)) throw Error('Vertex data failed the scale round-trip: ' + file);
    save(file, cache, scaled);
    report.meshes++;
    report.vertices += vertices;
  }
  console.log(`Scaled ${report.meshes} costume meshes (${report.vertices} vertices)`);

  for (const file of inventory.keys()) {
    if (!/^animation\/character\/.+\.anim\.cache$/.test(file)) continue;
    const cache = getCache(file);
    const original = decodeCache(cache, false);
    const scaled = Buffer.from(original);
    const {tracks} = splitAnimation(scaled);
    const costumeTracks = tracks.filter(track => isCostumeBone(track.name));
    if (!costumeTracks.length) continue;
    for (const track of costumeTracks) {
      if (!boneNames.has(track.name)) throw Error('Unresolved costume animation bone ' + track.name);
      scalePositions(track.data, 28, targetScale);
      report.frames += track.frames;
    }
    save(file, cache, scaled);
    for (const track of costumeTracks) {
      const offset = track.data.byteOffset - scaled.byteOffset;
      scalePositions(track.data, 28, targetScale, original.subarray(offset, offset + track.data.length));
    }
    if (!scaled.equals(original)) throw Error('Animation failed the scale round-trip: ' + file);
    report.clips++;
    report.tracks += costumeTracks.length;
    const group = file.split('/')[2];
    report.groups[group] = (report.groups[group] ?? 0) + 1;
  }
  if (!report.groups.thirdperson || !report.groups.card || !report.groups.avatar) {
    throw Error('Missing in-game or shop costume animations');
  }
  fs.writeFileSync(path.join(outputPath, 'scale-verification.json'), JSON.stringify(report, null, 2));
  const {resources, ...summary} = report;
  console.log(JSON.stringify(summary));
} finally {
  for (const archive of archives) archive.close();
}
