import fs from 'node:fs';
import path from 'node:path';
import {spawnSync} from 'node:child_process';
import {readSkeleton, writeSkeleton} from './actor-mesh.mjs';
import {encodeCache} from './cache-format.mjs';
import {embedOriginal} from './lua-chunk.mjs';
import {appendResources} from './pde-batch.mjs';
import {PdeArchive, decodeCache, sha256} from './pde-format.mjs';

const [verifiedBuild, destination] = process.argv.slice(2);
if (!verifiedBuild || !destination) {
  throw Error('Usage: node client-patches/fix-costume-preview-grip.mjs <verified scale build> <new build>');
}
const report = JSON.parse(fs.readFileSync(path.join(verifiedBuild, 'pack-verification.json'), 'utf8'));
const mainName = 'AvatarStar.pde';
const actorName = 'AvatarStar_actors.pde';
const scriptPath = 'scripts/sys/comfuc.lua';
const skeletonPath = 'skeleton/fca_preview.skel.cache';
const archive = new PdeArchive(path.join(verifiedBuild, mainName));
let original, skeleton;
try {
  const files = new Map(archive.entries().map(entry => [entry.path.toLowerCase(), entry]));
  original = archive.data(files.get(scriptPath));
  skeleton = archive.data(files.get('skeleton/basemodel.skel.cache'));
} finally {
  archive.close();
}

const bones = readSkeleton(decodeCache(skeleton, false));
const parent = bones.findIndex(bone => bone.name === 'fca_rig_torso');
const weaponRoots = ['handweapon_l', 'handweapon_r'].map(name => bones.findIndex(bone => bone.name === name));
if (parent < 0 || weaponRoots.includes(-1) || bones.filter(bone => bone.parent < 0).length !== 1) {
  throw Error('Expected the repaired two-branch skeleton');
}
// The weapon uses the retail torso's orientation. The costume torso has that
// same orientation but sits at the height of the resized body's hands.
for (const index of weaponRoots) bones[index].parent = parent;
const sorted = [], newIndex = new Map();
for (let previousCount = -1; sorted.length !== bones.length;) {
  if (previousCount === sorted.length) throw Error('Cycle in preview bone hierarchy');
  previousCount = sorted.length;
  bones.forEach((bone, index) => {
    if (newIndex.has(index) || (bone.parent >= 0 && !newIndex.has(bone.parent))) return;
    newIndex.set(index, sorted.length);
    sorted.push({...bone, parent: bone.parent < 0 ? -1 : newIndex.get(bone.parent)});
  });
}
const previewSkeleton = encodeCache(writeSkeleton(sorted), skeleton, '/' + skeletonPath.slice(0, -6));

fs.mkdirSync(destination);
const hook = fs.readFileSync('client-patches/costume-preview-grip.lua', 'utf8');
const source = path.resolve(destination, 'comFuc.lua');
const compiled = path.resolve(destination, 'comFuc.luac');
fs.writeFileSync(source, `local function original() end\nlocal function install()\n${hook}\nend\noriginal()\ninstall()\n`);
const luac = path.resolve('tools/unpdec/Release/Lua/luac.exe');
const result = spawnSync(luac, ['-o', compiled, source], {encoding: 'utf8'});
if (result.error || result.status !== 0) throw result.error ?? Error(result.stdout + result.stderr);
const chunk = embedOriginal(fs.readFileSync(compiled), original);
fs.writeFileSync(compiled, chunk);
const skeletonFile = path.join(destination, 'fca_preview.skel.cache');
fs.writeFileSync(skeletonFile, previewSkeleton);

const main = path.join(destination, mainName);
fs.copyFileSync(path.join(verifiedBuild, mainName), main);
const modification = appendResources(main, new Map([[scriptPath, compiled], [skeletonPath, skeletonFile]]));
fs.copyFileSync(path.join(verifiedBuild, actorName), path.join(destination, actorName));
// Report the new pack's full file inventory and preserve the installation target hashes.
const mainReport = report.archives.find(current => current.name === mainName);
mainReport.files = modification.afterFiles;
mainReport.bytes = modification.newSize;
mainReport.sha256 = sha256(fs.readFileSync(main));
for (const item of modification.resources) {
  report.inventory[item.path.toLowerCase()] = {archive: mainName, bytes: item.size, sha256: item.sha256, changed: true};
}
report.files += modification.afterFiles - modification.beforeFiles;
report.repairCaches++;
fs.writeFileSync(path.join(destination, 'pack-verification.json'), JSON.stringify(report, null, 2));
console.log(JSON.stringify(modification, null, 2));
