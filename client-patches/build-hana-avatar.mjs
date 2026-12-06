import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import {execFileSync} from 'node:child_process';
import {readActorMesh, readSkeleton, writeActorMesh, writeSkeleton} from './actor-mesh.mjs';
import {cacheChecksum, cacheHeader, encodeCache} from './cache-format.mjs';
import {decodeCacheNative} from './cache-native.mjs';
import {PdeArchive, decodeCache} from './pde-format.mjs';
import {modelPose, quaternion, rotate} from './retarget-skin.mjs';

const [source, textures, output, game] = process.argv.slice(2);
assert(game, 'Usage: node build-hana-avatar.mjs <Hana_Shirosaki.glb> <restored texture folder> <new output directory> <game directory>');
const avatar = 'mesh/character/thirdperson/avatar';
const skeleton = 'skeleton/basemodel.skel.cache';
const prefix = 'hana_rig_';
const height = 1.13;
const add = (a,b) => a.map((v,i) => v+b[i]);
const sub = (a,b) => a.map((v,i) => v-b[i]);
const scale = (a,k) => a.map(v => v*k);
const dot = (a,b) => a.reduce((sum,v,i) => sum+v*b[i],0);
const unit = v => scale(v,1/Math.hypot(...v));
const cross = ([x,y,z],[u,v,w]) => [y*w-z*v,z*u-x*w,x*v-y*u];
const inv = ([x,y,z,w]) => [-x,-y,-z,w];
const identity = [0,0,0,1];
const smooth = (a,b,x) => { const t = Math.min(1,Math.max(0,(x-a)/(b-a))); return t*t*(3-2*t); };
function align(from,to) {
    const a = unit(from), b = unit(to);
    assert(dot(a,b)>-.99,'Unexpected opposite limb directions');
    return unit([...cross(a,b),1+dot(a,b)]);
}

// The supplied Sketchfab export has one identity root and seven indexed meshes.
// Keep the original positions and UVs and use the material order from file.osgjs.
const glb = fs.readFileSync(source);
assert(glb.toString('ascii',0,4)==='glTF' && glb.readUInt32LE(4)===2 && glb.readUInt32LE(8)===glb.length);
const jsonEnd = 20+glb.readUInt32LE(12);
assert(glb.toString('ascii',16,20)==='JSON' && glb.toString('ascii',jsonEnd+4,jsonEnd+7)==='BIN');
const doc = JSON.parse(glb.toString('utf8',20,jsonEnd));
const binary = glb.subarray(jsonEnd+8,jsonEnd+8+glb.readUInt32LE(jsonEnd));
assert.equal(doc.meshes.length,7);
assert(!doc.skins?.length && !doc.extensionsRequired?.length && doc.buffers.length===1 && !doc.buffers[0].uri);
assert.deepEqual(doc.scenes[doc.scene].nodes,[7]);
assert.deepEqual(doc.nodes[7].children,[0,1,2,3,4,5,6]);
assert(doc.nodes.every(n => !n.matrix && !n.translation && !n.scale && !n.rotation));
function accessor(id, type, component, width) {
    const item = doc.accessors[id], view = doc.bufferViews[item.bufferView];
    const read = component===5126 ? 'readFloatLE' : 'readUInt32LE';
    const stride = view.byteStride ?? width*4;
    const offset = (view.byteOffset ?? 0)+(item.byteOffset ?? 0);
    assert(item.type===type && item.componentType===component && !item.sparse && view.buffer===0);
    assert(item.count>0 && offset+(item.count-1)*stride+width*4<=(view.byteOffset??0)+view.byteLength);
    return Array.from({length:item.count},(_,i) => Array.from({length:width},(_,j) => binary[read](offset+i*stride+j*4)));
}
const parts = doc.meshes.map((m,i) => {
    assert(m.primitives.length===1 && doc.nodes[i].mesh===i);
    const {attributes:a,indices,mode} = m.primitives[0];
    assert.equal(mode,4);
    const points = accessor(a.POSITION,'VEC3',5126,3);
    const normals = accessor(a.NORMAL,'VEC3',5126,3);
    const uv = accessor(a.TEXCOORD_0,'VEC2',5126,2);
    const triangles = accessor(indices,'SCALAR',5125,1).flat();
    assert(triangles.length%3===0 && triangles.every(index => index<points.length));
    assert(points.length===normals.length && points.length===uv.length);
    return {i,points,normals,uv,triangles};
});
const minY = Math.min(...parts.flatMap(p=>p.points.map(v=>v[1])));
const maxY = Math.max(...parts.flatMap(p=>p.points.map(v=>v[1])));
const toGame = ([x,y,z]) => scale([x,y-minY,z+.08],height/(maxY-minY));

// The GLB was exported in its display pose. These are fitted pivots in that pose.
const landmarks = {
    torso:[.01,3.65,-.08], hip:[.01,3.65,-.08], back_a:[.01,4.12,-.08],
    back_b:[.02,4.72,-.11], chest:[.01,5.35,-.12], head:[.01,5.83,-.18],
    shoulder_l:[.40,5.65,-.17], arm_l:[.57,5.56,-.28], elbow_l:[.86,4.66,-.32],
    wrist_l:[1.18,3.64,-.10], hand_l:[1.35,3.43,.02], finger2_a_l:[1.46,3.31,.28],
    shoulder_r:[-.35,5.71,-.11], arm_r:[-.51,5.65,-.11], elbow_r:[-.64,5.65,.87],
    wrist_r:[-.65,5.93,1.93], hand_r:[-.59,6.13,2.03], finger2_a_r:[-.57,6.25,2.07],
    leg_l:[.38,3.30,-.04], knee_l:[.84,1.74,-.36], ankle_l:[1.28,.30,-.51], toe_l:[1.37,.09,-.10],
    leg_r:[-.43,3.36,.07], knee_r:[-.98,1.79,-.02], ankle_r:[-1.15,.29,.09], toe_r:[-1.23,.11,.48],
};

fs.mkdirSync(output);
const archives = ['AvatarStar.pde','AvatarStar_costumes.pde'].map(name => new PdeArchive(path.join(game,name)));
try {
    const index = new Map(archives.flatMap(archive => archive.entries().filter(entry=>entry.type===1)
        .map(entry => [entry.path.toLowerCase(),{archive,entry}])));
    function get(name) {
        const item = index.get(name);
        assert(item,name);
        return item.archive.data(item.entry);
    }
    function save(folder,name,raw,template) {
        const filename = path.join(output,folder,name);
        fs.mkdirSync(path.dirname(filename),{recursive:true});
        const resource = '/'+name.slice(0,-6);
        const cache = encodeCache(raw,template,resource);
        assert.equal(cacheChecksum(cache,resource),cache.readUInt32LE(cacheHeader(cache).base+4));
        assert(decodeCacheNative(cache,false,{fill:0xcd}).equals(raw),name);
        fs.writeFileSync(filename,cache);
    }

    const skeletonTemplate = get(skeleton);
    const original = readSkeleton(decodeCache(skeletonTemplate,false));
    const retail = original.slice(0,69);
    assert(retail[1].name==='root' && retail.at(-1).name==='ankleIK_r');
    assert(!original.some(b=>b.name.startsWith(prefix)));
    const pose = modelPose(retail);
    const native = new Map(retail.map((b,i) => [b.name,pose[i]]));
    const placed = new Map([['root',{index:1,source:pose[1].position,point:pose[1].position,rotation:identity,preview:pose[1].rotation}]]);
    const aim = {};
    for (const side of ['l','r']) for (const [joint,child] of [['arm','elbow'],['elbow','wrist'],['wrist','hand'],['hand','finger2_a']]) {
        aim[`${joint}_${side}`] = `${child}_${side}`;
    }
    const bones = [...original];
    const previewPose = {};
    for (const [i,b] of retail.entries()) {
        if (!Object.hasOwn(landmarks,b.name)) continue;
        const parent = placed.get(retail[b.parent].name);
        assert(parent,b.name);
        const sourcePoint = toGame(landmarks[b.name]);
        const point = add(parent.point,rotate(sub(sourcePoint,parent.source),parent.rotation));
        const child = aim[b.name];
        const rotation = child ? align(sub(toGame(landmarks[child]),sourcePoint),sub(native.get(child).position,pose[i].position)) : parent.rotation;
        const preview = quaternion(inv(rotation),pose[i].rotation);
        const position = rotate(sub(point,parent.point),inv(pose[b.parent].rotation));
        previewPose[b.name] = {
            position:rotate(sub(sourcePoint,parent.source),inv(parent.preview)),
            rotation:unit(quaternion(inv(parent.preview),preview)),
        };
        placed.set(b.name,{index:bones.length,source:sourcePoint,point,rotation,preview});
        bones.push({...b,name:prefix+b.name,parent:parent.index,position});
    }
    assert.equal(bones.length-original.length,Object.keys(landmarks).length);
    save('rig',skeleton,writeSkeleton(bones),skeletonTemplate);

    const meshTemplate = get(`${avatar}/basemodel/head01.mesh.cache`);
    const primitiveTemplate = readActorMesh(decodeCache(meshTemplate,false),10).primitives[0];
    const textureTemplate = get(`${avatar}/basemodel/tex_onecolor_a_c.dds.cache`);
    const restore = path.join(output,'textures'); fs.mkdirSync(restore);
    // The three atlases contain the eyes, hair clip, uniform, socks, and shoes.
    // The remaining four meshes are small opaque face details with source colors.
    const colors = ['255,140,140','10,10,10','232,89,89','255,255,255'];
    const colorPaths = parts.map(({i}) => {
        const filename = path.join(restore,`${i}.dds`);
        const input = i<4 ? colors[i] : path.join(textures,`Hana_lambert${i+6}SG.png`);
        execFileSync('py',['-c',`from PIL import Image\nimport sys\nvalue=sys.argv[1]\nif sys.argv[3]=='solid':\n im=Image.new('RGBA',(4,4),(*map(int,value.split(',')),255))\nelse:\n with Image.open(value) as source:\n  im=source.convert('RGBA')\n  assert im.size==(2048,2048)\n  im.putalpha(255)\nim.save(sys.argv[2],pixel_format='DXT1')`,input,filename,i<4?'solid':'atlas']);
        const dds = fs.readFileSync(filename);
        assert.equal(dds.toString('ascii',84,88),'DXT1');
        const header = Buffer.alloc(8);
        header.writeUInt32LE(0x201); header.writeUInt32LE(dds.length,4);
        const resource = `${avatar}/head/helmet/tex_custom_hana_${i}.dds`;
        save('assets',resource+'.cache',Buffer.concat([header,dds]),textureTemplate);
        return '/'+resource;
    });
    for (const channel of ['c','m']) {
        const texture = get(`${avatar}/skin/tex_custom_naxida_hidden_skin_${channel}.dds.cache`);
        save('assets',`${avatar}/skin/tex_custom_hana_hidden_skin_${channel}.dds.cache`,decodeCache(texture,false),texture);
    }

    function weights(i,[x,y,z],head) {
        if (head && i!==6) return [['head',1]];
        if (i===6) {
            const follow = smooth(3.90,6.00,y);
            return [['head',follow],['chest',(1-follow)*.6],['back_b',(1-follow)*.4]];
        }
        const side = x>0 ? 'l' : 'r';
        // The hand meshes are detached at their cuffs. Keep the fingers on a
        // single hand joint, and share the wrist weights across the cuffs.
        const raisedHand = z>1.82 && y>5.75 && x<-.27;
        const loweredHand = x>1.12 && y>2.90 && y<3.76;
        if (i===4 && (raisedHand || loweredHand)) {
            const handSide = raisedHand?'r':'l';
            const hand = raisedHand?smooth(1.89,2.06,z):1-smooth(3.35,3.67,y);
            return [[`wrist_${handSide}`,1-hand],[`hand_${handSide}`,hand]];
        }
        const raisedSleeve = i===5 && z>.14 && y>5.11 && x<-.31;
        const loweredSleeve = i===5 && x>.52 && y>3.38 && y<5.85;
        if (raisedSleeve || loweredSleeve) {
            const armSide = raisedSleeve?'r':'l';
            const t = raisedSleeve?z+.11:5.56-y;
            const arm = smooth(.17,.72,t)*(raisedSleeve?1:smooth(.50,.88,x));
            const elbow = smooth(.72,1.23,t);
            const wrist = smooth(1.66,2.04,t);
            const hand = raisedSleeve?smooth(1.89,2.06,z):1-smooth(3.35,3.67,y);
            return [['chest',1-arm],[`arm_${armSide}`,arm*(1-elbow)],
                [`elbow_${armSide}`,arm*elbow*(1-wrist)],
                [`wrist_${armSide}`,arm*elbow*wrist*(1-hand)],[`hand_${armSide}`,arm*elbow*wrist*hand]];
        }
        if (i===4) {
            const knee = smooth(1.42,2.03,y), ankle = smooth(.12,.52,y), hip = smooth(3.08,3.54,y);
            return [[`toe_${side}`,1-ankle],[`ankle_${side}`,ankle*(1-knee)],
                [`knee_${side}`,ankle*knee*(1-hip)*(1-smooth(1.74,2.14,y))],
                [`leg_${side}`,ankle*knee*(1-hip)*smooth(1.74,2.14,y)],['hip',ankle*knee*hip]];
        }
        const up = smooth(3.65,5.10,y), skirt = .94*(1-smooth(2.25,3.63,y));
        const left = smooth(-.56,.56,x);
        return [['hip',(1-up)*(1-skirt)],['chest',up],['leg_l',(1-up)*skirt*left],['leg_r',(1-up)*skirt*(1-left)]];
    }
    function isHead(i,[x,y,z]) { return i<4 || i===6 || (i===4 && y>5.45 && z<1.1); }
    // Store an inverse skin transform so the custom shop pose restores the GLB
    // even where the sleeve uses a blend of several joints.
    function dePose(point,normal,skin) {
        let q = [0,0,0,0], d = [0,0,0,0];
        const reference = inv(placed.get(skin[0][0]).rotation);
        for (const [name,weight] of skin) {
            const b = placed.get(name);
            const rotation = inv(b.rotation);
            const translation = sub(b.source,rotate(b.point,rotation));
            const sign = dot(reference,rotation)<0 ? -1 : 1;
            q = add(q,scale(rotation,weight*sign));
            d = add(d,scale(quaternion([...translation,0],rotation),weight*sign*.5));
        }
        const inverseLength = 1/Math.hypot(...q);
        const rotation = scale(q,inverseLength);
        const translation = scale(quaternion(scale(d,inverseLength),inv(rotation)).slice(0,3),2);
        return [rotate(sub(point,translation),inv(rotation)),rotate(normal,inv(rotation))];
    }
    const half = new DataView(new ArrayBuffer(2));
    function writeHalf(buf,at,values) {
        for (const [i,v] of values.entries()) {
            assert(Number.isFinite(v));
            half.setFloat16(0,v,true); buf.writeUInt16LE(half.getUint16(0,true),at+2*i);
        }
    }
    const models = [];
    for (const head of [true,false]) {
        const palette = new Map(), boxes = [], primitives = [];
        for (const {i,points,normals,uv,triangles} of parts) {
            const faces = [];
            for (let f=0; f<triangles.length; f+=3) {
                if (isHead(i,points[triangles[f]])===head) faces.push(...triangles.slice(f,f+3));
            }
            if (!faces.length) continue;
            const unique = [...new Set(faces)];
            const lookup = new Map(unique.map((index,i)=>[index,i]));
            const vb = Buffer.alloc(unique.length*64), ib = Buffer.alloc(faces.length*4);
            for (const [j,id] of unique.entries()) {
                const point = points[id], at = j*64;
                const skin = weights(i,point,head).filter(([,w])=>w>1e-6).sort((a,b)=>b[1]-a[1]).slice(0,4);
                const total = skin.reduce((sum,[,w])=>sum+w,0);
                for (const item of skin) item[1]/=total;
                const [p,n] = dePose(toGame(point),unit(normals[id]),skin);
                const tangent = unit(cross(Math.abs(n[1])<.99?[0,1,0]:[1,0,0],n));
                p.forEach((v,k)=>vb.writeFloatLE(v,at+4*k));
                [n,tangent,cross(n,tangent)].forEach((v,k)=>writeHalf(vb,at+12+8*k,v));
                writeHalf(vb,at+56,uv[id]);
                writeHalf(vb,at+60,[.5,.5]);
                for (const [k,[name,weight]] of skin.entries()) {
                    const joint = prefix+name;
                    if (!palette.has(joint)) {
                        palette.set(joint,palette.size);
                        boxes.push([Array(3).fill(Infinity),Array(3).fill(-Infinity)]);
                    }
                    const slot = palette.get(joint);
                    vb[at+36+k] = slot; vb.writeFloatLE(weight,at+40+4*k);
                    p.forEach((v,axis) => { boxes[slot][0][axis] = Math.min(v,boxes[slot][0][axis]); boxes[slot][1][axis] = Math.max(v,boxes[slot][1][axis]); });
                }
            }
            faces.forEach((id,j)=>ib.writeUInt32LE(lookup.get(id),j*4));
            const value = Buffer.alloc(4); value.writeFloatLE(1);
            // Use the native unlit skinned material to preserve the source colors.
            const material = {vs:['default_skined_vs'], ps:['s_anim_colormap_lod_0'], vu:[[]],
                pu:[[{name:'ColorMultiple',values:value}]], textures:[[{name:'ColorMap',path:colorPaths[i]}]]};
            primitives.push({...primitiveTemplate,vb,ib,material,faces:faces.length/3,vertices:unique.length,cull:2,blend:0});
        }
        assert(palette.size>0 && palette.size<=69);
        const bounds = Buffer.alloc(boxes.length*24);
        boxes.flat(2).forEach((v,i)=>bounds.writeFloatLE(v,i*4));
        const payload = writeActorMesh({type:2,bones:[...palette.keys()],bounds,primitives,physics:Buffer.alloc(0)});
        assert(writeActorMesh(readActorMesh(payload,10)).equals(payload));
        const resource = `${avatar}/head/${head?'helmet':'hair'}/mesh_custom_hana_${head?'head':'body'}_lod0.mesh.cache`;
        save('assets',resource,payload,meshTemplate);
        models.push({resource,triangles:primitives.reduce((sum,p)=>sum+p.faces,0),palette:palette.size});
    }
    assert.equal(models.reduce((sum,m)=>sum+m.triangles,0),parts.reduce((sum,p)=>sum+p.triangles.length/3,0));
    const report = {key:'hana',meshes:models,originalBones:original.length,addedBones:bones.length-original.length,height,previewPose};
    fs.writeFileSync(path.join(output,'model-verification.json'),JSON.stringify(report,null,2)+'\n');
    console.log({meshes:models,originalBones:original.length,addedBones:report.addedBones,height});
} finally {
    for (const archive of archives) archive.close();
}
