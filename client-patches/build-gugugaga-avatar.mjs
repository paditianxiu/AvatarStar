import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import {execFileSync} from 'node:child_process';
import {readActorMesh, readSkeleton, writeActorMesh, writeSkeleton} from './actor-mesh.mjs';
import {encodeCache} from './cache-format.mjs';
import {decodeCacheNative} from './cache-native.mjs';
import {extendAnimation, splitAnimation} from './character-rig-animation.mjs';
import {PdeArchive, decodeCache} from './pde-format.mjs';
import {modelPose, rotate} from './retarget-skin.mjs';

const [input, output, game = 'C:/Game/AvatarStar'] = process.argv.slice(2);
assert(input && output, 'Usage: node build-gugugaga-avatar.mjs <zmd_EM_vrm.vrm> <new output directory> [game directory]');
fs.mkdirSync(output);
const glb = fs.readFileSync(input);
assert(glb.toString('ascii', 0, 4) === 'glTF' && glb.readUInt32LE(4) === 2 && glb.readUInt32LE(8) === glb.length);
const jsonLength = glb.readUInt32LE(12);
const binAt = 20 + jsonLength;
assert.equal(glb.toString('ascii', 16, 20), 'JSON');
assert.equal(glb.toString('ascii', binAt + 4, binAt + 8), 'BIN\0');
const model = JSON.parse(glb.toString('utf8', 20, binAt));
const bin = glb.subarray(binAt + 8);
assert.equal(bin.length, glb.readUInt32LE(binAt));
assert.equal(model.buffers.length, 1);
const vrm = model.extensions.VRM;
const add = (a, b) => a.map((v, i) => v + b[i]);
const sub = (a, b) => a.map((v, i) => v - b[i]);
const mul = (a, k) => a.map(v => v * k);
const unit = a => mul(a, 1 / Math.hypot(...a));
const cross = ([a, b, c], [x, y, z]) => [b*z - c*y, c*x - a*z, a*y - b*x];
const inverse = q => q.map((v,i) => i === 3 ? v : -v);
const identity = [0, 0, 0, 1];
const facing = ([x, y, z]) => [-x, y, -z];
const parents = new Map();
model.nodes.forEach((node, i) => (node.children ?? []).forEach(child => {
    assert(!parents.has(child));
    parents.set(child, i);
}));
const globalPosition = model.nodes.map((node, index) => {
    assert(!node.matrix && (!node.rotation || node.rotation.every((v, i) => v === identity[i])));
    assert(!node.scale || node.scale.every(factor => factor === 1));
    let result = node.translation ?? [0, 0, 0];
    for (let parent = parents.get(index); parent !== undefined; parent = parents.get(parent)) {
        result = add(result, model.nodes[parent].translation ?? [0, 0, 0]);
    }
    return facing(result);
});
function accessor(id) {
    const a = model.accessors[id];
    const v = model.bufferViews[a.bufferView];
    const n = {SCALAR: 1, VEC2: 2, VEC3: 3, VEC4: 4, MAT4: 16}[a.type];
    const [width, read] = {5121: [1, 'readUInt8'], 5123: [2, 'readUInt16LE'], 5125: [4, 'readUInt32LE'], 5126: [4, 'readFloatLE']}[a.componentType];
    const stride = v.byteStride ?? width * n;
    const start = (v.byteOffset ?? 0) + (a.byteOffset ?? 0);
    assert(!a.sparse && !a.normalized && v.buffer === 0 && n && stride >= n * width);
    assert(start + (a.count - 1) * stride + n * width <= (v.byteOffset ?? 0) + v.byteLength);
    return Array.from({length: a.count}, (_, i) => Array.from({length: n}, (_, j) => bin[read](start + i*stride + j*width)));
}
const humanoid = new Map(vrm.humanoid.humanBones.map(({bone,node}) => [bone, node]));
const bottom = Math.min(...model.meshes.flatMap(mesh => mesh.primitives.map(p => model.accessors[p.attributes.POSITION].min[1])));
const top = Math.max(...model.meshes.flatMap(mesh => mesh.primitives.map(p => model.accessors[p.attributes.POSITION].max[1])));
const height = 1.13;
const scale = height / (top - bottom);
const hips = globalPosition[humanoid.get('hips')];
const point = ([x, y, z]) => mul([x, y - bottom, z - hips[2]], scale);
const driver = new Map();
const anchors = new Map();
function bind(vrmName, retailName) {
    const joint = humanoid.get(vrmName);
    assert(Number.isInteger(joint), vrmName);
    anchors.set(retailName, globalPosition[joint]);
    driver.set(joint, retailName);
}
bind('hips', 'hip');
bind('spine', 'back_a');
bind('chest', 'chest');
bind('head', 'head');
anchors.set('torso', anchors.get('hip'));
anchors.set('back_b', mul(add(anchors.get('back_a'), anchors.get('chest')), .5));
driver.set(humanoid.get('neck'), 'chest');
const armBakes = new Map();
for (const [side, suffix, sign] of [['left', 'l', -1], ['right', 'r', 1]]) {
    for (const [joint, native] of [['UpperLeg','leg'], ['LowerLeg','knee'], ['Foot','ankle'], ['Toes','toe'],
        ['Shoulder','shoulder'], ['UpperArm','arm'], ['LowerArm','elbow'], ['Hand','wrist']]) {
        bind(side + joint, `${native}_${suffix}`);
    }
    // The VRM binds its arms horizontally. Bake a lowered arm rest pose while
    // leaving bone lengths, the hands and the rest of the model at source scale.
    const degrees = 37;
    const half = sign * degrees * Math.PI / 360;
    const rotation = [0, 0, Math.sin(half), Math.cos(half)];
    const pivot = anchors.get(`arm_${suffix}`);
    const bake = p => add(pivot, rotate(sub(p, pivot), rotation));
    for (const part of ['arm', 'elbow', 'wrist']) armBakes.set(`${part}_${suffix}`, {bake, rotation});
    for (const part of ['elbow', 'wrist']) anchors.set(`${part}_${suffix}`, bake(anchors.get(`${part}_${suffix}`)));
}
function target(joint) {
    const mapped = driver.get(joint);
    if (mapped) return mapped;
    if (model.nodes[joint].name === 'ring') return 'head';
    const parent = parents.get(joint);
    return parent === undefined ? 'root' : target(parent);
}
const main = new PdeArchive(path.join(game, 'AvatarStar.pde'));
const avatar = 'mesh/character/thirdperson/avatar';
const index = new Map(main.entries().filter(e => e.type === 1).map(e => [e.path.toLowerCase(), e]));
function get(name) {
    assert(index.has(name), `Missing asset ${name}`);
    return main.data(index.get(name));
}
function save(folder, name, raw, template) {
    const file = path.join(output, folder, name);
    fs.mkdirSync(path.dirname(file), {recursive: true});
    const bytes = encodeCache(raw, template, '/' + name.slice(0, -6));
    if (folder === 'assets') assert(decodeCacheNative(bytes, false, {fill: 0xcd}).equals(raw));
    fs.writeFileSync(file, bytes);
}
const prefix = 'gugugaga_rig_';
const skelPath = 'skeleton/basemodel.skel.cache';
const skelCache = get(skelPath);
const skeletonRaw = decodeCache(skelCache, false);
const current = readSkeleton(skeletonRaw);
assert(!current.some(b => b.name.startsWith(prefix)) && current[1]?.name === 'root' && current[1].parent === 0);
const retail = current.filter(b => !b.name.startsWith('naxida_rig_'));
assert.equal(retail.length, 69);
const pose = modelPose(retail);
const placed = new Map([[1, 1]]);
const added = [];
const combined = [...current];
for (const [i, bone] of retail.entries()) {
    if (!anchors.has(bone.name)) continue;
    assert(placed.has(bone.parent), bone.name);
    const parentPoint = bone.parent === 1 ? pose[1].position : point(anchors.get(retail[bone.parent].name));
    const position = rotate(sub(point(anchors.get(bone.name)), parentPoint), inverse(pose[bone.parent].rotation));
    const costumeBone = {...bone, position};
    added.push(costumeBone);
    placed.set(i, combined.length);
    combined.push({...costumeBone, name: prefix + bone.name, parent: placed.get(bone.parent)});
}
assert.equal(added.length, anchors.size);
const newSkeleton = writeSkeleton(combined);
const readback = readSkeleton(newSkeleton);
assert(writeSkeleton(readback.slice(0, current.length)).equals(skeletonRaw));
const newPose = modelPose(readback);
for (const [i, anchor] of placed) {
    if (i !== 1) assert(Math.hypot(...sub(newPose[anchor].position, point(anchors.get(retail[i].name)))) < 1e-5);
}
save('rig', skelPath, newSkeleton, skelCache);
const headTemplate = get(`${avatar}/basemodel/head01.mesh.cache`);
const primitiveTemplate = readActorMesh(decodeCache(headTemplate, false), 10).primitives[0];
const textureTemplate = get(`${avatar}/basemodel/tex_onecolor_a_c.dds.cache`);
const materials = new Set(model.meshes.flatMap(mesh => mesh.primitives.map(p => p.material)));
const texturePaths = new Map();
const imageDirectory = path.join(output, 'textures');
fs.mkdirSync(imageDirectory);
for (const id of materials) {
    const material = model.materials[id];
    const info = material.pbrMetallicRoughness.baseColorTexture;
    const transform = info.extensions?.KHR_texture_transform;
    assert(!info.texCoord && (!transform || (!transform.rotation && !transform.texCoord &&
        transform.offset.every(v => v === 0) && transform.scale.every(v => v === 1))));
    const image = model.textures[info.index].source;
    const opaque = material.alphaMode === 'OPAQUE';
    const key = `${image}_${opaque ? 'opaque' : 'alpha'}`;
    if (!texturePaths.has(key)) {
        const {bufferView, mimeType} = model.images[image];
        const v = model.bufferViews[bufferView];
        assert(mimeType === 'image/png' && v.buffer === 0);
        const png = path.join(imageDirectory, key + '.png');
        const dds = path.join(imageDirectory, key + '.dds');
        fs.writeFileSync(png, bin.subarray(v.byteOffset ?? 0, (v.byteOffset ?? 0) + v.byteLength));
        execFileSync('py', ['-c', `from PIL import Image
import sys
with Image.open(sys.argv[1]) as source:
    image = source.convert('RGBA')
    if sys.argv[3] == 'yes': image.putalpha(255)
    image.save(sys.argv[2], pixel_format='DXT5')`, png, dds, opaque ? 'yes' : 'no']);
        const bytes = fs.readFileSync(dds);
        assert.equal(bytes.toString('ascii', 84, 88), 'DXT5');
        const header = Buffer.alloc(8);
        header.writeUInt32LE(0x201);
        header.writeUInt32LE(bytes.length, 4);
        const resource = `${avatar}/head/helmet/tex_custom_gugugaga_${key}.dds`;
        save('assets', resource + '.cache', Buffer.concat([header, bytes]), textureTemplate);
        texturePaths.set(key, '/' + resource);
    }
    texturePaths.set(id, texturePaths.get(key));
}
for (const channel of ['c', 'm']) {
    const cache = get(`${avatar}/skin/tex_custom_naxida_hidden_skin_${channel}.dds.cache`);
    save('assets', `${avatar}/skin/tex_custom_gugugaga_hidden_skin_${channel}.dds.cache`, decodeCache(cache, false), cache);
}
function uniform(name, value) {
    const values = Buffer.alloc(4);
    values.writeFloatLE(value);
    return {name, values};
}
const halfFloat = new DataView(new ArrayBuffer(2));
function putHalf(buffer, offset, vector) {
    vector.forEach((value, i) => {
        assert(Number.isFinite(value));
        halfFloat.setFloat16(0, value, true);
        buffer.writeUInt16LE(halfFloat.getUint16(0, true), offset + i*2);
    });
}
const groups = [[], []];
const written = new Set();
for (const node of model.nodes) {
    if (node.mesh === undefined) continue;
    assert(!node.weights?.some(Boolean) && !model.meshes[node.mesh].weights?.some(Boolean));
    const skin = model.skins[node.skin];
    const inv = accessor(skin.inverseBindMatrices);
    assert.equal(inv.length, skin.joints.length);
    for (const [j, joint] of skin.joints.entries()) {
        const source = facing(globalPosition[joint]);
        const expect = [1,0,0,0, 0,1,0,0, 0,0,1,0, ...mul(source,-1),1];
        assert(inv[j].every((value, k) => Math.abs(value - expect[k]) < 1e-5));
    }
    for (const primitive of model.meshes[node.mesh].primitives) {
        assert((primitive.mode ?? 4) === 4);
        const entry = {primitive, skin};
        // The first nine source objects are head/hair and facial details.
        groups[node.mesh < 9 ? 0 : 1].push(entry);
    }
}
const meshes = groups.map((group, i) => {
    const palette = new Map();
    const bounds = [];
    const primitives = group.map(({primitive, skin}) => {
        const attrs = primitive.attributes;
        const positions = accessor(attrs.POSITION);
        const normals = accessor(attrs.NORMAL);
        const uv = accessor(attrs.TEXCOORD_0);
        const joints = accessor(attrs.JOINTS_0);
        const weights = accessor(attrs.WEIGHTS_0);
        const src = model.materials[primitive.material];
        const indices = accessor(primitive.indices).map(([v]) => v);
        assert(indices.length % 3 === 0 && indices.every(v => v >= 0 && v < positions.length));
        const vb = Buffer.alloc(positions.length * 64);
        const ib = Buffer.alloc(indices.length * 4);
        positions.forEach((original, vertex) => {
            const facesFront = facing(original);
            const originalNormal = facing(normals[vertex]);
            const vertexWeights = new Map();
            joints[vertex].forEach((index, k) => {
                const weight = weights[vertex][k];
                if (!weight) return;
                const name = target(skin.joints[index]);
                vertexWeights.set(name, (vertexWeights.get(name) ?? 0) + weight);
            });
            const total = [...vertexWeights.values()].reduce((sum, weight) => sum + weight, 0);
            assert(Math.abs(total - 1) < 1e-4);
            let position = [0, 0, 0], direction = [0, 0, 0];
            const offset = vertex * 64;
            const vertexBones = [...vertexWeights.entries()];
            vertexBones.forEach(([bone, weight], k) => {
                const bake = armBakes.get(bone);
                position = add(position, mul(bake ? bake.bake(facesFront) : facesFront, weight / total));
                direction = add(direction, mul(bake ? rotate(originalNormal, bake.rotation) : originalNormal, weight / total));
                const name = bone === 'root' ? 'root' : prefix + bone;
                if (!palette.has(name)) {
                    palette.set(name, palette.size);
                    bounds.push([Array(3).fill(Infinity), Array(3).fill(-Infinity)]);
                }
                vb[offset + 36 + k] = palette.get(name);
                vb.writeFloatLE(weight / total, offset + 40 + k*4);
            });
            position = point(position);
            const normal = unit(direction);
            const tang = unit(cross(Math.abs(normal[1]) < .99 ? [0, 1, 0] : [1, 0, 0], normal));
            position.forEach((value, j) => vb.writeFloatLE(value, offset + j*4));
            for (let k = 0; k < vertexBones.length; k++) {
                const box = bounds[vb[offset + 36 + k]];
                position.forEach((v, axis) => {
                    box[0][axis] = Math.min(box[0][axis], v);
                    box[1][axis] = Math.max(box[1][axis], v);
                });
            }
            [normal, tang, cross(normal, tang)].forEach((v,j) => putHalf(vb, offset + 12 + j * 8, v));
            putHalf(vb, offset + 56, uv[vertex]);
            putHalf(vb, offset + 60, [.5, .5]);
        });
        indices.forEach((v, j) => ib.writeUInt32LE(v, j * 4));
        assert(['OPAQUE', 'BLEND'].includes(src.alphaMode));
        const transparent = src.alphaMode === 'BLEND';
        const color = {name:'ColorMap', path:texturePaths.get(primitive.material)};
        const opaqueTextures = primitiveTemplate.material.textures[0].filter(t => ['SrMap','DrMap'].includes(t.name));
        const material = {
            vs: ['default_skined_vs'], ps: [transparent ? 's_anim_colormap_lod_0' : 'c_cartoon_lod_0'], vu: [[]],
            pu: [transparent ? [uniform('ColorMultiple', 1)] : [uniform('ShadowPower', .8), uniform('FresnelMultiple', 0)]],
            textures: [transparent ? [color] : [color, ...opaqueTextures]],
        };
        return {...primitiveTemplate, vb, ib, material, faces: indices.length / 3, vertices: positions.length,
            cull: src.doubleSided ? 2 : 0, blend: transparent ? 16 : 0};
    });
    assert(palette.size > 0 && palette.size <= 69);
    const box = Buffer.alloc(bounds.length * 24);
    bounds.flat(2).forEach((v,j) => box.writeFloatLE(v, j * 4));
    const raw = writeActorMesh({type:2, bones:[...palette.keys()], bounds:box, primitives, physics:Buffer.alloc(0)});
    assert(writeActorMesh(readActorMesh(raw,10)).equals(raw));
    const part = i === 0 ? 'head' : 'body';
    const resource = `${avatar}/head/${i === 0 ? 'helmet' : 'hair'}/mesh_custom_gugugaga_${part}_lod0.mesh.cache`;
    assert(!written.has(resource));
    written.add(resource);
    save('assets', resource, raw, headTemplate);
    return {resource, triangles:primitives.reduce((n,p) => n+p.faces, 0), palette:palette.size};
});
const avatarNames = retail.map(b => b.name).filter(Boolean);
const rig = {nativeBones:retail, costumeBones:added, prefix};
const clips = {};
for (const name of ['AvatarStar.pde', 'AvatarStar_actors.pde']) {
    const archive = name === 'AvatarStar.pde' ? main : new PdeArchive(path.join(game, name));
    try {
        for (const entry of archive.entries()) {
            const resource = entry.path.toLowerCase();
            if (entry.type !== 1 || !/^animation\/character\/.+\.anim\.cache$/.test(resource)) continue;
            const cache = archive.data(entry);
            const raw = decodeCache(cache, false);
            const keys = new Set(splitAnimation(raw).tracks.map(track => track.name));
            if (!avatarNames.every(b => keys.has(b))) continue;
            assert(![...keys].some(key => key.startsWith(prefix)));
            const extended = extendAnimation(raw, rig);
            assert.equal(extended.addedTracks, added.length);
            save('rig', resource, extended.bytes, cache);
            const label = `${name} ${resource.split('/')[2]}`;
            clips[label] = (clips[label] ?? 0) + 1;
        }
    } finally {
        archive.close();
    }
}
assert(clips['AvatarStar.pde avatar'] && clips['AvatarStar.pde card']);
const report = {meshes, originalBones:current.length, addedBones:added.length, height, clips};
fs.writeFileSync(path.join(output, 'model-verification.json'), JSON.stringify(report, null, 2));
console.log(JSON.stringify(report, null, 2));
