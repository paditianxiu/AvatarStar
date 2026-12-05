import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import {readActorMesh, readSkeleton, writeActorMesh, writeSkeleton} from './actor-mesh.mjs';
import {encodeCache} from './cache-format.mjs';
import {splitAnimation} from './character-rig-animation.mjs';
import {PdeArchive, decodeCache} from './pde-format.mjs';
import {modelPose, rotate} from './retarget-skin.mjs';

const [parsedPmx, destination, game = 'C:/Game/AvatarStar'] = process.argv.slice(2);
assert(parsedPmx && destination, 'Usage: node rebuild-naxida-model.mjs <parsed PMX JSON> <new output> [game directory]');
const source = JSON.parse(fs.readFileSync(parsedPmx, 'utf8'));
fs.mkdirSync(destination, {recursive: false});
const packages = ['AvatarStar.pde', 'AvatarStar_actors.pde'].filter(name => fs.existsSync(path.join(game, name)));
const main = new PdeArchive(path.join(game, packages[0]));
const index = new Map(main.entries().filter(e => e.type === 1).map(e => [e.path.toLowerCase(), e]));
const get = name => main.data(index.get(name));
const prefix = 'naxida_rig_';
const avatar = 'mesh/character/thirdperson/avatar';
const skeletonPath = 'skeleton/basemodel.skel.cache';
const sub = (a, b) => a.map((v, i) => v - b[i]);
const inverse = q => q.map((v, i) => i === 3 ? v : -v);
const cross = ([x, y, z], [a, b, c]) => [y*c-z*b, z*a-x*c, x*b-y*a];
function unit(v) {
    const length = Math.hypot(...v);
    assert(Number.isFinite(length) && length > 1e-8);
    return v.map(x => x / length);
}
function save(name, raw, template) {
    const filename = path.join(destination, 'resources', name);
    fs.mkdirSync(path.dirname(filename), {recursive: true});
    fs.writeFileSync(filename, encodeCache(raw, template, '/' + name.slice(0, -6)));
}

// PMX faces -Z. The retail avatar faces +Z. Reflect Z and reverse the winding,
// while applying one scale to all positions so the original proportions remain.
const bottom = Math.min(...source.verts.map(v => v[0][1]));
const top = Math.max(...source.verts.map(v => v[0][1]));
const height = 1.13;
const scale = height / (top - bottom);
const reflect = ([x, y, z]) => [x, y, -z];
const point = ([x, y, z]) => reflect([x * scale, (y - bottom) * scale, z * scale]);
const pmxByName = new Map(source.bones.map(b => [b.name, b]));
const anchors = new Map([
    ['torso', '下半身'], ['hip', '下半身'], ['back_a', '上半身'],
    ['back_b', '上半身3'], ['chest', '上半身2'], ['head', '頭'],
]);
const mapped = new Map([...anchors].filter(([name]) => name !== 'torso').map(([name, pmx]) => [pmx, name]));
mapped.set('首', 'chest');
for (const [side, p] of [['l', '左'], ['r', '右']]) {
    for (const [name, pmx] of [
        ['shoulder', '肩'], ['arm', '腕'], ['elbow', 'ひじ'], ['wrist', '手首'], ['hand', 'ダミー'],
        ['leg', '足D'], ['knee', 'ひざD'], ['ankle', '足首D'], ['toe', '足先EX'],
    ]) {
        anchors.set(`${name}_${side}`, p + pmx);
        mapped.set(p + pmx, `${name}_${side}`);
    }
    for (const [pmx, name] of [['足','leg'], ['ひざ','knee'], ['足首','ankle'], ['つま先','toe'], ['脚环','ankle']]) {
        mapped.set(p + pmx, `${name}_${side}`);
    }
    for (const [pmx, name] of [['親指','thumb'], ['人指','finger1'], ['中指','finger2'], ['薬指','finger3'], ['小指','finger4']]) {
        [...(pmx === '親指' ? '０１２' : '１２３')].forEach((digit, i) => {
            const target = `${name}_${'abc'[i]}_${side}`;
            anchors.set(target, p + pmx + digit);
            mapped.set(p + pmx + digit, target);
        });
    }
}

const skeletonCache = get(skeletonPath);
const native = readSkeleton(decodeCache(skeletonCache, false));
assert(!native.some(b => b.name.startsWith(prefix)), 'Use the installation backed up before this model repair');
const nativePose = modelPose(native);
assert(native[1]?.name === 'root' && native[1].parent === 0);
const costumeIndices = new Map([[1, 1]]);
const translations = new Map();
const combined = [...native];
for (const [i, b] of native.entries()) {
    if (!anchors.has(b.name)) continue;
    const pmx = pmxByName.get(anchors.get(b.name));
    assert(pmx, `Missing source anchor for ${b.name}`);
    const parent = costumeIndices.get(b.parent);
    assert(parent !== undefined, `Missing costume parent for ${b.name}`);
    // Keep the local rotation axes expected by retail animations. Only the bind
    // positions change. Parenting to the retail root preserves the combat mask.
    const parentBase = native[b.parent];
    const parentPoint = parent === 1 ? nativePose[1].position : point(pmxByName.get(anchors.get(parentBase.name)).pos);
    const position = rotate(sub(point(pmx.pos), parentPoint), inverse(nativePose[b.parent].rotation));
    costumeIndices.set(i, combined.length);
    const name = prefix + b.name;
    combined.push({...b, name, parent, position});
    translations.set(b.name, {name, offset: sub(position, b.position)});
}
assert.equal(translations.size, anchors.size);
const skeleton = writeSkeleton(combined);
const rigReadback = readSkeleton(skeleton);
assert(writeSkeleton(rigReadback.slice(0, native.length)).equals(decodeCache(skeletonCache, false)));
const rigPose = modelPose(rigReadback);
let maxAnchorError = 0;
for (const [i, j] of costumeIndices) {
    if (i === 1) continue;
    const error = Math.hypot(...sub(rigPose[j].position, point(pmxByName.get(anchors.get(native[i].name)).pos)));
    assert(error < 1e-5, `Incorrect bind for ${combined[j].name}`);
    maxAnchorError = Math.max(error, maxAnchorError);
}
save(skeletonPath, skeleton, skeletonCache);

const fallback = new Map();
function targetFor(id, depth = 0) {
    assert(depth <= source.bones.length && id >= 0 && id < source.bones.length, 'Invalid PMX parent hierarchy');
    if (fallback.has(id)) return fallback.get(id);
    const b = source.bones[id];
    const driver = mapped.get(b.name) ?? (/^Q_/.test(b.name) ? 'hip' : b.parent < 0 ? 'root' : targetFor(b.parent, depth + 1));
    assert(driver === 'root' || translations.has(driver), `Invalid weight target: ${driver}`);
    fallback.set(id, driver);
    return driver;
}
const verts = source.verts.map(([p, n, uv, weights]) => {
    const combinedWeights = new Map();
    for (const [bone, weight] of weights) {
        const driver = targetFor(bone);
        const name = driver === 'root' ? driver : prefix + driver;
        combinedWeights.set(name, (combinedWeights.get(name) ?? 0) + weight);
    }
    const sum = [...combinedWeights.values()].reduce((a, b) => a + b, 0);
    assert(Math.abs(sum - 1) < 1e-5);
    return {position: point(p), normal: unit(reflect(n)), uv, weights: [...combinedWeights].map(([name, weight]) => [name, weight / sum])};
});

const layers = [[], []];
let faceOffset = 0;
for (const [i, material] of source.materials.entries()) {
    const indices = source.faces.slice(faceOffset, faceOffset + material.indices);
    faceOffset += material.indices;
    layers[i < 13 || i === 22 ? 0 : 1].push({material, indices});
}
assert.equal(faceOffset, source.faces.length);
const float16 = new DataView(new ArrayBuffer(2));
function writeHalf(buffer, offset, values) {
    for (const [i, value] of values.entries()) {
        assert(Number.isFinite(value));
        float16.setFloat16(0, value, true);
        buffer.writeUInt16LE(float16.getUint16(0, true), offset + i*2);
    }
}
const modelPaths = [
    `${avatar}/head/helmet/mesh_custom_naxida_head_lod0.mesh.cache`,
    `${avatar}/head/hair/mesh_custom_naxida_body_lod0.mesh.cache`,
];
const models = layers.map((group, i) => {
    const name = modelPaths[i];
    const cache = get(name);
    const old = readActorMesh(decodeCache(cache, false), 10);
    assert.equal(old.primitives.length, group.length);
    const palette = new Map();
    const boxes = [];
    const primitives = group.map(({material, indices}, layer) => {
        const template = old.primitives[layer];
        assert.equal(indices.length, template.faces * 3);
        const colorMap = template.material.textures[0].find(binding => binding.name === 'ColorMap');
        assert(colorMap?.path.endsWith(`_${material.texture}.dds`) && index.has(colorMap.path.slice(1) + '.cache'));
        const unique = [...new Set(indices)];
        assert.equal(unique.length, template.vertices);
        const vb = Buffer.alloc(unique.length * 64);
        unique.forEach((id, j) => {
            const {position, normal, uv, weights} = verts[id];
            const offset = j * 64;
            const tangent = unit(cross(Math.abs(normal[1]) < .99 ? [0, 1, 0] : [1, 0, 0], normal));
            const bitangent = cross(normal, tangent);
            position.forEach((value, k) => vb.writeFloatLE(value, offset + k*4));
            [normal, tangent, bitangent].forEach((vector, k) => writeHalf(vb, offset + 12 + k*8, vector));
            for (const [w, [bone, weight]] of weights.entries()) {
                if (!palette.has(bone)) {
                    palette.set(bone, palette.size);
                    boxes.push([Array(3).fill(Infinity), Array(3).fill(-Infinity)]);
                }
                const globalIndex = palette.get(bone);
                vb[offset + 36 + w] = globalIndex;
                vb.writeFloatLE(weight, offset + 40 + w*4);
                const box = boxes[globalIndex];
                position.forEach((value, k) => {
                    box[0][k] = Math.min(box[0][k], value);
                    box[1][k] = Math.max(box[1][k], value);
                });
            }
            writeHalf(vb, offset + 56, uv);
            writeHalf(vb, offset + 60, [.5, .5]);
        });
        // Positions and vertex order follow the same reflection and winding as
        // the previous built mesh. Preserve its exact primitive index buffers.
        const lookup = new Map(unique.map((id, j) => [id, j]));
        for (let j = 0; j < indices.length; j += 3) {
            [0, 2, 1].forEach((k, l) => assert.equal(template.ib.readUInt32LE((j+l)*4), lookup.get(indices[j+k])));
        }
        // The second skirt is the reverse-facing lining. Drawing both sides
        // covers the white front panel with its green inside surface.
        const cull = material.name === '裙2' ? 0 : template.cull;
        let gameMaterial = template.material;
        if (material.name === '披风') {
            // The cape has a fully painted green atlas. Use the retail matte
            // variant so a grazing-angle sheen cannot wash it out to white.
            assert(index.has('shader/c_cartoon_lod_0.pd9.cache'));
            const disableFresnel = {name: 'FresnelMultiple', values: Buffer.alloc(4)};
            gameMaterial = {
                ...gameMaterial,
                ps: ['c_cartoon_lod_0'],
                pu: [gameMaterial.pu[0].concat(disableFresnel)],
                textures: [gameMaterial.textures[0].filter(binding => binding.name !== 'ReflectMap')],
            };
        }
        return {...template, vb, cull, material: gameMaterial};
    });
    assert(palette.size <= 69);
    const bounds = Buffer.alloc(palette.size * 24);
    boxes.flat(2).forEach((value, j) => bounds.writeFloatLE(value, j*4));
    const raw = writeActorMesh({...old, primitives, bones: [...palette.keys()], bounds});
    const mesh = readActorMesh(raw, 10);
    assert(writeActorMesh(mesh).equals(raw));
    for (const primitive of mesh.primitives) {
        for (let v = 0; v < primitive.vb.length; v += 64) {
            const weightSum = [0, 1, 2, 3].reduce((n, w) => {
                assert(primitive.vb[v + 36 + w] < mesh.bones.length);
                return n + primitive.vb.readFloatLE(v + 40 + w*4);
            }, 0);
            assert(Math.abs(weightSum - 1) < 1e-6);
        }
    }
    save(name, raw, cache);
    return {name, triangles: primitives.reduce((n, p) => n + p.faces, 0), palette: palette.size};
});

function extend(raw, parsed) {
    const additions = [];
    for (const track of parsed.tracks) {
        const costume = translations.get(track.name);
        if (!costume) continue;
        const name = Buffer.from(costume.name);
        const header = Buffer.alloc(12 + name.length);
        header.writeUInt32LE(name.length);
        name.copy(header, 4);
        header.writeUInt32LE(track.frames, 4 + name.length);
        header.writeUInt32LE(track.frames * 7, 8 + name.length);
        const data = Buffer.from(track.data);
        for (let j = 0; j < track.frames; j++) {
            costume.offset.forEach((delta, axis) => {
                const at = j * 28 + axis*4;
                data.writeFloatLE(data.readFloatLE(at) + delta, at);
                assert(Number.isFinite(data.readFloatLE(at)));
            });
        }
        additions.push(header, data);
    }
    assert.equal(additions.length / 2, translations.size);
    const header = Buffer.from(raw.subarray(0, 8));
    header.writeUInt32LE(parsed.tracks.length + translations.size, 4);
    const output = Buffer.concat([header, raw.subarray(8, parsed.trackEnd), ...additions, parsed.tail]);
    const readback = splitAnimation(output);
    assert(output.subarray(8, parsed.trackEnd).equals(raw.subarray(8, parsed.trackEnd)) && readback.tail.equals(parsed.tail));
    return output;
}

const report = {models, height, maxAnchorError, nativeBones: native.length, costumeBones: translations.size, clips: {}};
const nativeNames = native.map(b => b.name).filter(Boolean);
for (const pack of packages) {
    const archive = pack === packages[0] ? main : new PdeArchive(path.join(game, pack));
    try {
        for (const entry of archive.entries()) {
            const name = entry.path.toLowerCase();
            if (entry.type !== 1 || !/^animation\/character\/.+\.anim\.cache$/.test(name)) continue;
            const cache = archive.data(entry);
            const raw = decodeCache(cache, false);
            const parsed = splitAnimation(raw);
            const names = new Set(parsed.tracks.map(t => t.name));
            // Boss, pet and weapon skeletons have their own motion sets.
            if (!nativeNames.every(b => names.has(b))) continue;
            save(name, extend(raw, parsed), cache);
            const group = `${pack} ${name.split('/')[2]}`;
            report.clips[group] = (report.clips[group] ?? 0) + 1;
        }
    } finally {
        archive.close();
    }
}
assert(report.clips['AvatarStar.pde avatar'] && report.clips['AvatarStar.pde card']);
fs.writeFileSync(path.join(destination, 'model-verification.json'), JSON.stringify(report, null, 2) + '\n');
console.log(JSON.stringify(report, null, 2));
