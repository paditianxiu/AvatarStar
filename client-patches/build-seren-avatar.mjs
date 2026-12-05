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

const args = process.argv.slice(2);
const assetOnly = args.includes('--assets-only');
const skipAnimation = assetOnly || args.includes('--skip-animation');
const key = args.find(arg => arg.startsWith('--profile='))?.split('=')[1] ??
    (args.includes('--mianduoli') ? 'mianduoli' : 'seren');
const [sourcePath, output, game = 'C:/Game/AvatarStar'] = args.filter(arg => !arg.startsWith('--'));
assert(sourcePath && output, 'Usage: node build-seren-avatar.mjs <character.pmx> <new output directory> [game directory] [--profile=seren|mianduoli|chisa|aemeath] [--skip-animation|--assets-only]');
const profiles = {
    seren: {armDrop: 19, isSkirt: name => name.startsWith('qun_'), opaqueTextures: [0,3,6]},
    mianduoli: {
        armDrop: 16, legDeform: true, isSkirt: name => name.startsWith('q_'),
        headMaterials: ['面', '眉', '齿', '舌', '目', '目白', '头', '头饰'],
        alphaMaterials: ['目', '体2'],
    },
    chisa: {
        armDrop: 0, legDeform: true, normalizedSkirt: true, isSkirt: name => /^qqq_/.test(name),
        headMaterials: ['eye', 'hair', 'head', '眼白', '眉睫', '口线', '口内', '牙', '舌', '后发'],
        alphaMaterials: ['0抹胸半透', '0手环', '0skt'],
    },
    aemeath: {
        armDrop: 3, legDeform: true, normalizedSkirt: true, isSkirt: name => /^[左右]Dress_/.test(name),
        headMaterials: ['Face_', 'Face_Mouth', 'Face_Eyebrow', 'Face_Eyelash', 'Face_Eyewhite', 'Face_Eye', 'Face_EyeHi', 'Hair', 'Facial'],
        alphaMaterials: ['Facial'],
    },
};
assert(Object.hasOwn(profiles,key), `Unknown model profile: ${key}`);
const profile = profiles[key];
fs.mkdirSync(output);
const modelDirectory = path.dirname(path.resolve(sourcePath));
const extracted = path.join(output, 'source');
execFileSync('py', [path.join(import.meta.dirname, 'extract-pmx-avatar.py'), sourcePath, extracted]);
const source = JSON.parse(fs.readFileSync(path.join(extracted, 'parsed-model.json'), 'utf8'));
const sub = (a,b) => a.map((v,i) => v-b[i]);
const add = (a,b) => a.map((v,i) => v+b[i]);
const mul = (v,k) => v.map(x => x*k);
const unit = v => mul(v, 1 / Math.hypot(...v));
const cross = ([a,b,c], [x,y,z]) => [b*z-c*y,c*x-a*z,a*y-b*x];
const inverse = q => q.map((v,i) => i === 3 ? v : -v);
const faceForward = ([x,y,z]) => [x,y,-z];
const bottom = Math.min(...source.verts.map(v => v[0][1]));
const top = Math.max(...source.verts.map(v => v[0][1]));
const height = 1.13;
const scale = height / (top-bottom);
const sourceBones = new Map(source.bones.map(bone => [bone.name, bone]));
const hipDepth = faceForward(sourceBones.get('下半身').pos)[2];
const point = ([x,y,z]) => mul([x,y-bottom,z-hipDepth], scale);
const anchors = new Map();
const drivers = new Map([['グルーブ','torso'], ['センター','torso'], ['首','chest']]);
function addAnchor(retailName, sourceName) {
    const bone = sourceBones.get(sourceName);
    assert(bone, sourceName);
    anchors.set(retailName, faceForward(bone.pos));
    drivers.set(sourceName,retailName);
}
addAnchor('hip','下半身');
addAnchor('back_a','上半身');
addAnchor('chest','上半身2');
addAnchor('head','頭');
anchors.set('torso', anchors.get('hip'));
anchors.set('back_b', mul(add(anchors.get('back_a'),anchors.get('chest')), .5));
const armPose = new Map();
for (const [side, pmxSide, sign] of [['l','左',-1],['r','右',1]]) {
    for (const [name, pmx] of [['leg','足'],['knee','ひざ'],['ankle','足首'],['toe','つま先'],
        ['shoulder','肩'],['arm','腕'],['elbow','ひじ'],['wrist','手首']]) addAnchor(`${name}_${side}`, pmxSide+pmx);
    for (const [finger,pmx] of [['finger1','人指'],['finger2','中指'],['finger4','小指']]) {
        addAnchor(`${finger}_a_${side}`, pmxSide+pmx+'１');
    }
    for (const [retailName, sourceName] of [['ankle','足ＩＫ'],['toe','つま先ＩＫ']]) drivers.set(pmxSide+sourceName, `${retailName}_${side}`);
    if (profile.legDeform) {
        // The weighted D joints mirror the leg chain, and the EX joint drives the toe.
        for (const [name, pmx] of [['leg','足D'],['knee','ひざD'],['ankle','足首D'],['toe','足先EX']]) {
            const sourceName = pmxSide+pmx;
            assert(sourceBones.has(sourceName), sourceName);
            drivers.set(sourceName, `${name}_${side}`);
        }
    }
    // Match the game's lower neutral arm pose without changing arm length.
    const halfAngle = sign * profile.armDrop * Math.PI / 360;
    const rotateArm = [0,0,Math.sin(halfAngle),Math.cos(halfAngle)];
    const pivot = anchors.get(`arm_${side}`);
    const bake = p => add(pivot,rotate(sub(p,pivot),rotateArm));
    const hand = `hand_${side}`;
    anchors.set(hand, mul(add(anchors.get(`wrist_${side}`), anchors.get(`finger2_a_${side}`)),.5));
    for (const name of ['arm','elbow','wrist','hand','finger1_a','finger2_a','finger4_a']) {
        const joint = `${name}_${side}`;
        armPose.set(joint,{bake,rotateArm});
        anchors.set(joint,bake(anchors.get(joint)));
    }
}

const prefix = `${key}_rig_`;
const avatar = 'mesh/character/thirdperson/avatar';
const skeletonPath = 'skeleton/basemodel.skel.cache';
const packageNames = ['AvatarStar.pde','AvatarStar_actors.pde','AvatarStar_costumes.pde']
    .filter(filename => fs.existsSync(path.join(game,filename)));
const main = new PdeArchive(path.join(game,packageNames[0]));
const index = new Map(main.entries().filter(e => e.type===1).map(e => [e.path.toLowerCase(),e]));
const costumePack = path.join(game,'AvatarStar_costumes.pde');
function get(name) {
    if (!index.has(name) && fs.existsSync(costumePack)) {
        const archive = new PdeArchive(costumePack);
        try {
            const entry = archive.entries().find(entry => entry.type === 1 && entry.path.toLowerCase() === name);
            if (entry) return archive.data(entry);
        } finally { archive.close(); }
    }
    assert(index.has(name),name);
    return main.data(index.get(name));
}
function save(folder, name, raw, template) {
    const filename = path.join(output,folder,name);
    fs.mkdirSync(path.dirname(filename),{recursive:true});
    const cache = encodeCache(raw,template,'/'+name.slice(0,-6));
    if (folder==='assets') assert(decodeCacheNative(cache,false,{fill:0xcd}).equals(raw));
    fs.writeFileSync(filename,cache);
}
const skeletonCache = get(skeletonPath);
const skeletonRaw = decodeCache(skeletonCache,false);
const current = readSkeleton(skeletonRaw);
assert(current[1]?.name==='root' && current[1].parent===0 && !current.some(bone => bone.name.startsWith(prefix)));
// The first 69 joints are the retail skeleton. Retain every branch already installed.
const retail = current.slice(0,69);
assert(retail.at(-1).name==='ankleIK_r');
const pose = modelPose(retail);
const placed = new Map([[1,1]]);
const added = [];
const combined = [...current];
for (const [i,bone] of retail.entries()) {
    if (!anchors.has(bone.name)) continue;
    assert(placed.has(bone.parent),bone.name);
    const parentPoint = bone.parent===1 ? pose[1].position : point(anchors.get(retail[bone.parent].name));
    const position = rotate(sub(point(anchors.get(bone.name)),parentPoint),inverse(pose[bone.parent].rotation));
    const custom = {...bone,position};
    added.push(custom);
    placed.set(i,combined.length);
    combined.push({...custom,name:prefix+bone.name,parent:placed.get(bone.parent)});
}
assert.equal(added.length,anchors.size);
const newSkeleton = writeSkeleton(combined);
const newBones = readSkeleton(newSkeleton);
assert(writeSkeleton(newBones.slice(0,current.length)).equals(skeletonRaw));
const newPose = modelPose(newBones);
for (const [original,custom] of placed) {
    if (original!==1) assert(Math.hypot(...sub(newPose[custom].position,point(anchors.get(retail[original].name))))<1e-5);
}
save('rig',skeletonPath,newSkeleton,skeletonCache);

const headTemplate = get(`${avatar}/basemodel/head01.mesh.cache`);
const primitiveTemplate = readActorMesh(decodeCache(headTemplate,false),10).primitives[0];
const textureTemplate = get(`${avatar}/basemodel/tex_onecolor_a_c.dds.cache`);
const textureDirectory = path.join(output,'textures');
fs.mkdirSync(textureDirectory);
const texturePaths = new Map();
for (const [i,material] of source.materials.entries()) {
    if (material.rgba[3] === 0) continue;
    const id = material.texture;
    const useAlpha = profile.alphaMaterials?.includes(material.name) ?? false;
    const alpha = Math.round(material.rgba[3]*255);
    const textureKey = id < 0 ? `solid_${i}` : `${id}${useAlpha ? '_alpha' : ''}${useAlpha && alpha < 255 ? '_'+alpha : ''}`;
    if (!texturePaths.has(textureKey)) {
        const file = path.join(textureDirectory,textureKey+'.dds');
        if (id < 0) {
            // PMX diffuse values from Blender are linear. DDS stores the display colors.
            const toSrgb = value => value <= .0031308 ? value*12.92 : 1.055*value**(1/2.4)-.055;
            const rgba = [...material.rgba.slice(0,3).map(toSrgb),material.rgba[3]].map(v => Math.round(v*255));
            execFileSync('py',['-c', 'from PIL import Image\nimport sys\nImage.new("RGBA", (4,4), tuple(map(int,sys.argv[2:]))).save(sys.argv[1],pixel_format="DXT5")',file,...rgba.map(String)]);
        } else {
            const texture = path.resolve(modelDirectory,source.textures[id]);
            const relative = path.relative(modelDirectory,texture);
            assert(relative && !relative.startsWith('..') && !path.isAbsolute(relative));
            execFileSync('py',['-c', 'from PIL import Image\nimport sys\nwith Image.open(sys.argv[1]) as source:\n image=source.convert("RGBA")\n alpha=int(sys.argv[4])\n if alpha<0: image.putalpha(255)\n elif alpha<255: image.putalpha(image.getchannel("A").point(lambda v: round(v*alpha/255)))\n image.save(sys.argv[2],pixel_format=sys.argv[3])', texture,file,
                (profile.opaqueTextures?.includes(id) ?? !useAlpha) ? 'DXT1':'DXT5',
                String(profile.opaqueTextures ? 255 : useAlpha ? alpha : -1)]);
        }
        const dds = fs.readFileSync(file);
        assert(['DXT1','DXT5'].includes(dds.toString('ascii',84,88)));
        const header = Buffer.alloc(8);
        header.writeUInt32LE(0x201);
        header.writeUInt32LE(dds.length,4);
        const textureName = `${avatar}/head/helmet/tex_custom_${key}_${textureKey}.dds`;
        save('assets',textureName+'.cache',Buffer.concat([header,dds]),textureTemplate);
        texturePaths.set(textureKey,'/'+textureName);
    }
    texturePaths.set(i,texturePaths.get(textureKey));
}
for (const channel of ['c','m']) {
    const cache = get(`${avatar}/skin/tex_custom_naxida_hidden_skin_${channel}.dds.cache`);
    save('assets',`${avatar}/skin/tex_custom_${key}_hidden_skin_${channel}.dds.cache`,decodeCache(cache,false),cache);
}
function sourceDriver(id) {
    const bone = source.bones[id];
    assert(bone);
    const target = drivers.get(bone.name);
    if (target) return target;
    return bone.parent<0 ? 'root' : sourceDriver(bone.parent);
}
const drive = source.bones.map((_,i) => sourceDriver(i));
const skirt = source.bones.map(bone => profile.isSkirt(bone.name));
const skirtScale = profile.normalizedSkirt ? 13 / (top-bottom) : 1;
const highestSkirt = sourceBones.get('下半身').pos[1];
function skinWeights(entries,position) {
    const result = new Map();
    const insert = (name,weight) => result.set(name,(result.get(name)??0)+weight);
    for (const [id,weight] of entries) {
        if (skirt[id]) {
            // Skirt physics is unavailable in this costume format. Give the
            // lower panels some motion from the corresponding thigh.
            const followLeg = Math.min(.94,Math.max(0,(highestSkirt-position[1])*.24*skirtScale));
            const left = Math.min(1,Math.max(0,.5+position[0]*.28*skirtScale));
            insert('hip',weight*(1-followLeg));
            insert('leg_l',weight*followLeg*left);
            insert('leg_r',weight*followLeg*(1-left));
        } else {
            insert(drive[id],weight);
        }
    }
    const four = [...result].filter(([,w])=>w>1e-8).sort((a,b)=>b[1]-a[1]).slice(0,4);
    const total = four.reduce((sum,[,w])=>sum+w,0);
    assert(total>.95 && total<1.001);
    return four.map(([name,weight])=>[name,weight/total]);
}
const half = new DataView(new ArrayBuffer(2));
function writeHalf(buffer,offset,values) {
    for (const [axis,value] of values.entries()) {
        assert(Number.isFinite(value));
        half.setFloat16(0,value,true);
        buffer.writeUInt16LE(half.getUint16(0,true),offset+axis*2);
    }
}
function uniform(name,value) {
    const values = Buffer.alloc(4);
    values.writeFloatLE(value);
    return {name,values};
}
const groups = [[],[]];
let offset = 0;
let hiddenIndices = 0;
for (const [i,material] of source.materials.entries()) {
    const faces = source.faces.slice(offset,offset+material.indices);
    offset+=material.indices;
    if (material.rgba[3] === 0) {
        hiddenIndices += material.indices;
        continue;
    }
    const isHead = profile.headMaterials ? profile.headMaterials.includes(material.name) : [1,2,3,5,6,7,13].includes(i);
    groups[isHead ? 0 : 1].push({i,material,faces});
}
assert.equal(offset,source.faces.length);
const models = groups.map((group,groupIndex)=>{
    const palette = new Map();
    const boxes = [];
    const primitives = group.map(({i,material,faces})=>{
        const unique = [...new Set(faces)];
        const lookup = new Map(unique.map((id,index)=>[id,index]));
        const vb = Buffer.alloc(unique.length*64);
        const ib = Buffer.alloc(faces.length*4);
        for (const [index,id] of unique.entries()) {
            const [original,originalNormal,uv,weights] = source.verts[id];
            const sourcePoint = faceForward(original);
            const sourceNormal = faceForward(originalNormal);
            let p = [0,0,0], n = [0,0,0];
            const at = index*64;
            skinWeights(weights,original).forEach(([target,weight],slot)=>{
                const arm = armPose.get(target);
                p = add(p,mul(arm ? arm.bake(sourcePoint):sourcePoint,weight));
                n = add(n,mul(arm ? rotate(sourceNormal,arm.rotateArm):sourceNormal,weight));
                const joint = target==='root' ? target:prefix+target;
                if (!palette.has(joint)) {
                    palette.set(joint,palette.size);
                    boxes.push([Array(3).fill(Infinity),Array(3).fill(-Infinity)]);
                }
                vb[at+36+slot]=palette.get(joint);
                vb.writeFloatLE(weight,at+40+slot*4);
            });
            p=point(p);
            n=unit(n);
            const tangent = unit(cross(Math.abs(n[1])<.99?[0,1,0]:[1,0,0],n));
            p.forEach((value,axis)=>vb.writeFloatLE(value,at+axis*4));
            for (let slot=0;slot<4;slot++) {
                if (!vb.readFloatLE(at+40+slot*4)) continue;
                const box=boxes[vb[at+36+slot]];
                p.forEach((value,axis)=>{
                    box[0][axis]=Math.min(box[0][axis],value);
                    box[1][axis]=Math.max(box[1][axis],value);
                });
            }
            [n,tangent,cross(n,tangent)].forEach((v,j)=>writeHalf(vb,at+12+j*8,v));
            writeHalf(vb,at+56,uv);
            writeHalf(vb,at+60,[.5,.5]);
        }
        for (let f=0;f<faces.length;f+=3) {
            [0,2,1].forEach((corner,j)=>ib.writeUInt32LE(lookup.get(faces[f+corner]),(f+j)*4));
        }
        const textures = primitiveTemplate.material.textures[0].filter(t=>['SrMap','DrMap'].includes(t.name));
        const transparent = profile.alphaMaterials?.includes(material.name) ?? false;
        const color = {name:'ColorMap',path:texturePaths.get(i)};
        const gameMaterial = {
            vs:['default_skined_vs'], ps:[transparent ? 's_anim_colormap_lod_0' : 'c_cartoon_lod_0'], vu:[[]],
            pu:[transparent ? [uniform('ColorMultiple',1)] : [uniform('ShadowPower',.8),uniform('FresnelMultiple',0)]],
            textures:[transparent ? [color] : [color,...textures]],
        };
        return {...primitiveTemplate,vb,ib,material:gameMaterial,faces:faces.length/3,vertices:unique.length,
            cull:material.flags&1 ? 2 : 0,blend:transparent ? 16 : 0};
    });
    assert(palette.size>0 && palette.size<=69);
    const bounds = Buffer.alloc(boxes.length*24);
    boxes.flat(2).forEach((value,i)=>bounds.writeFloatLE(value,i*4));
    const serialized = writeActorMesh({type:2,bones:[...palette.keys()],bounds,primitives,physics:Buffer.alloc(0)});
    assert(writeActorMesh(readActorMesh(serialized,10)).equals(serialized));
    const part = groupIndex===0?'head':'body';
    const resource = `${avatar}/head/${part==='head'?'helmet':'hair'}/mesh_custom_${key}_${part}_lod0.mesh.cache`;
    save('assets',resource,serialized,headTemplate);
    return {resource,triangles:primitives.reduce((sum,p)=>sum+p.faces,0),palette:palette.size};
});
assert.equal(models.reduce((sum,p)=>sum+p.triangles,0),(source.faces.length-hiddenIndices)/3);
if (skipAnimation) {
    main.close();
    const report = { key, meshes: models, originalBones: current.length, addedBones: added.length, height };
    fs.writeFileSync(path.join(output,'model-verification.json'),JSON.stringify(report,null,2));
    console.log(JSON.stringify(report,null,2));
    process.exit(0);
}
const retailNames = retail.map(b=>b.name).filter(Boolean);
const rig = {nativeBones:retail,costumeBones:added,prefix};
const clips = {};
for (const filename of packageNames) {
    const archive = filename===packageNames[0] ? main:new PdeArchive(path.join(game,filename));
    try {
        for (const entry of archive.entries()) {
            const resource = entry.path.toLowerCase();
            if (entry.type!==1 || !/^animation\/character\/.+\.anim\.cache$/.test(resource)) continue;
            const cache = archive.data(entry);
            const raw = decodeCache(cache,false);
            const keys = new Set(splitAnimation(raw).tracks.map(track=>track.name));
            if (!retailNames.every(name=>keys.has(name))) continue;
            assert(![...keys].some(name=>name.startsWith(prefix)));
            const updated = extendAnimation(raw,rig);
            assert.equal(updated.addedTracks,added.length);
            save('rig',resource,updated.bytes,cache);
            const label = `${filename} ${resource.split('/')[2]}`;
            clips[label]=(clips[label]??0)+1;
        }
    } finally {
        archive.close();
    }
}
assert(clips['AvatarStar.pde avatar'] && clips['AvatarStar.pde card']);
const report = {meshes:models,originalBones:current.length,addedBones:added.length,height,clips};
fs.writeFileSync(path.join(output,'model-verification.json'),JSON.stringify(report,null,2));
console.log(JSON.stringify(report,null,2));
