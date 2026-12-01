import fs from 'node:fs';
import path from 'node:path';
import {PdeArchive, decodeCache} from './pde-format.mjs';
import {encodeCache} from './cache-format.mjs';
import {readSkeleton, writeSkeleton} from './actor-mesh.mjs';
import {splitAnimation} from './character-rig-animation.mjs';
import {modelPose, quaternion, rotate} from './retarget-skin.mjs';

const [destination, game = 'C:/Game/AvatarStar'] = process.argv.slice(2);
if (!destination) throw Error('Usage: node bind-costume-motion.mjs <new output directory> [game directory]');
fs.mkdirSync(destination);
const report = {skeletons: 0, previews: 0, clips: 0, frames: 0, maximumPoseError: 0, packages: {}};

function setRelativePose(parent, target) {
  const length = Math.hypot(...parent.rotation);
  if (Math.abs(length - 1) > 1e-4) throw Error('Invalid root rotation');
  const inverse = parent.rotation.map((value, axis) => (axis === 3 ? value : -value) / length);
  return {
    position: rotate(target.position.map((value, axis) => value - parent.position[axis]), inverse),
    rotation: quaternion(inverse, target.rotation),
  };
}

function checkPose(expected, actual, resource) {
  const error = Math.max(...['position', 'rotation'].flatMap(key =>
    expected[key].map((value, index) => Math.abs(value - actual[key][index]))));
  if (!Number.isFinite(error) || error > 1e-4) throw Error(`Pose mismatch for ${resource}: ${error}`);
  report.maximumPoseError = Math.max(error, report.maximumPoseError);
}

function readFrame(track, offset) {
  const data = Array.from({length: 7}, (_, index) => track.data.readFloatLE(offset + 4 * index));
  return {position: data.slice(0, 3), rotation: data.slice(3)};
}

function save(file, cache, raw) {
  const filename = path.join(destination, 'resources', file);
  fs.mkdirSync(path.dirname(filename), {recursive: true});
  fs.writeFileSync(filename, encodeCache(raw, cache, '/' + file.slice(0, -6)));
}

for (const name of ['AvatarStar.pde', 'AvatarStar_actors.pde']) {
  const archive = new PdeArchive(path.join(game, name));
  report.packages[name] = {clips: 0};
  try {
    for (const entry of archive.entries()) {
      if (entry.type !== 1) continue;
      const file = entry.path.toLowerCase();
      if (/^skeleton\/(basemodel|fca_preview)\.skel\.cache$/.test(file)) {
        const cache = archive.data(entry);
        const bones = readSkeleton(decodeCache(cache, false));
        const nativeRoot = bones.findIndex(bone => bone.name === 'root');
        const container = bones.findIndex(bone => bone.name === 'fca_rig_');
        const costumeRoot = bones.findIndex(bone => bone.name === 'fca_rig_root');
        if (nativeRoot < 0 || container < 0 || bones[nativeRoot].parent !== 0 ||
            bones[container].parent !== 0 || bones[costumeRoot]?.parent !== container ||
            bones[container].position.some(value => value !== 0) ||
            bones[container].rotation.some((value, axis) => value !== Number(axis === 3))) {
          throw Error('Unexpected costume root hierarchy: ' + file);
        }
        const before = modelPose(bones);
        // Combat selects descendants of the named root bone when blending actions.
        // Make the costume eligible for that mask and keep its original global bind pose.
        bones[costumeRoot] = {
          ...bones[costumeRoot],
          ...setRelativePose(bones[nativeRoot], bones[costumeRoot]),
          parent: nativeRoot,
        };
        const raw = writeSkeleton(bones);
        const after = modelPose(readSkeleton(raw));
        before.forEach((pose, index) => checkPose(pose, after[index], file));
        save(file, cache, raw);
        report.skeletons++;
        if (file.includes('fca_preview')) report.previews++;
      } else if (/^animation\/character\/.+\.anim\.cache$/.test(file)) {
        const cache = archive.data(entry);
        const raw = Buffer.from(decodeCache(cache, false));
        const {tracks} = splitAnimation(raw);
        const costume = tracks.find(track => track.name === 'fca_rig_root');
        if (!costume) continue;
        const native = tracks.find(track => track.name === 'root');
        if (native?.frames !== costume.frames) throw Error('Mismatched costume and native root in ' + file);
        for (let frame = 0; frame < costume.frames; frame++) {
          const offset = frame * 28;
          const parent = readFrame(native, offset);
          const before = readFrame(costume, offset);
          const relative = setRelativePose(parent, before);
          [...relative.position, ...relative.rotation].forEach((value, index) =>
            costume.data.writeFloatLE(value, offset + index * 4));
          const decoded = readFrame(costume, offset);
          checkPose(before, {
            position: rotate(decoded.position, parent.rotation).map((value, axis) => value + parent.position[axis]),
            rotation: quaternion(parent.rotation, decoded.rotation),
          }, file);
        }
        save(file, cache, raw);
        report.clips++;
        report.packages[name].clips++;
        report.frames += costume.frames;
      }
    }
  } finally {
    archive.close();
  }
}
if (report.skeletons !== 2 || report.previews !== 1 || !report.clips) throw Error('Incomplete costume motion repair');
fs.writeFileSync(path.join(destination, 'motion-verification.json'), JSON.stringify(report, null, 2));
console.log(JSON.stringify(report));
