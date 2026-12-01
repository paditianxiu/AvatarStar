import fs from 'node:fs';
import path from 'node:path';
import {decodeCache,luaStrings} from './pde-format.mjs';
import {cacheHeader,cacheChecksum} from './cache-format.mjs';
import {decodeCacheNative} from './cache-native.mjs';
import {readActorMesh,writeActorMesh,readSkeleton} from './actor-mesh.mjs';
import {retargetSkin} from './retarget-skin.mjs';
import {syncShaderSamplerReflection} from './shader-samplers.mjs';
import {extendAnimation,sharedAvatarAnimationPaths} from './character-rig-animation.mjs';
import {buildCostumeRig} from './costume-rig.mjs';

const stage=path.resolve(process.argv[2]??'.tmpbuild/finalcombat-actors/import'),manifest=JSON.parse(fs.readFileSync(path.join(stage,'manifest.json'),'utf8'));
const base=manifest.baseline,resource=path.join(stage,'resources');let checks=0,caches=0,vertices=0;
const check=(condition,message)=>{checks++;if(!condition)throw Error(message);};
function file(p){p=p.replace(/^\//,'').toLowerCase();const f=path.join(resource,p);return fs.existsSync(f)?f:path.join(base,p);}
function exists(p){check(fs.existsSync(file(p)), 'Missing dependency '+p);}
const nativeBones=readSkeleton(decodeCache(fs.readFileSync(path.join(base,'skeleton/basemodel.skel.cache')),false));
const combinedBones=readSkeleton(decodeCache(fs.readFileSync(file('skeleton/basemodel.skel.cache')),false)),names=new Set(combinedBones.map(b=>b.name));
let rig=null,rigClips=0,addedTracks=0;
const sharedAvatarClips=new Set();
if(manifest.rig){
 check(manifest.rig.version===2,'Supported costume rig version');
 check(manifest.rig.nativeCount===nativeBones.length,'Native rig count');
 check(combinedBones.length===nativeBones.length*2,'Independent costume skeleton chain');
 const prefix=manifest.rig.prefix;
 check(typeof prefix==='string'&&prefix.length>0,'Costume bone prefix');
 nativeBones.forEach((bone,i)=>{
  check(JSON.stringify(combinedBones[i])===JSON.stringify(bone),'Original native bone preserved '+bone.name);
  const costume=combinedBones[i+nativeBones.length];
  check(costume.name===prefix+bone.name,'Costume bone name '+bone.name);
  check(costume.parent===(bone.parent<0?0:bone.parent+nativeBones.length),'Costume hierarchy '+bone.name);
  check(costume.rotation.every((v,k)=>v===bone.rotation[k]),'Costume bind rotation '+bone.name);
 });
 check(combinedBones.filter(b=>b.parent===-1).length===1,'Client has exactly one initialized root');
 // Rebuild the double-precision authoring pose before comparing animation
 // bytes. Reading its float32 skeleton would introduce a second rounding step.
 rig=buildCostumeRig(nativeBones,readSkeleton(decodeCache(fs.readFileSync(path.join(manifest.source,'skeleton/leader_tp_skeleton.skel.cache')),false)));
 rig.combinedBones.forEach((bone,i)=>check(bone.position.every((v,k)=>Math.abs(v-combinedBones[i].position[k])<1e-7),'Generated costume bind position '+bone.name));
 const nativeOverrides=new Set(manifest.nativeOverrides??[]);
 check(nativeOverrides.has('skeleton/basemodel.skel.cache'),'Common skeleton override recorded');
 for(const p of sharedAvatarAnimationPaths(base,nativeBones)){
  sharedAvatarClips.add(p);
  check(manifest.resources.includes(p)&&nativeOverrides.has(p),'Avatar preview and gesture clip extended '+p);
 }
 const walk=(root,prefix='')=>fs.readdirSync(root,{withFileTypes:true}).flatMap(e=>e.isDirectory()?walk(path.join(root,e.name),prefix+e.name+'/'):[prefix+e.name]);
 for(const p of walk(path.join(base,'animation/character/thirdperson')).filter(p=>p.endsWith('.anim.cache'))){
  const virtual='animation/character/thirdperson/'+p;
  check(manifest.resources.includes(virtual)&&nativeOverrides.has(virtual),'Native character state extended '+virtual);
 }
}
for(const p of manifest.resources){const bytes=fs.readFileSync(file(p));if(!p.endsWith('.cache')){luaStrings(bytes);continue;}
 const h=cacheHeader(bytes),raw=decodeCache(bytes,false);check(decodeCacheNative(bytes,false,{fill:0xcd}).equals(raw),'Native cache mismatch '+p);check(cacheChecksum(bytes,'/'+p.slice(0,-6))===bytes.readUInt32LE(h.base+4),'Cache CRC '+p);caches++;
 if(p.endsWith('.lua.cache'))luaStrings(raw.subarray(8));
 if(rig&&(sharedAvatarClips.has(p)||/^animation\/character\/thirdperson\/.*\.anim\.cache$/.test(p))){
  let source=path.join(base,p);
  if(!fs.existsSync(source)){
   const match=p.match(/^animation\/character\/thirdperson\/male\/([^/]+)\/(.+)$/),set=manifest.animations.find(a=>a.id===match?.[1]);
   check(!!set,'Imported character animation source '+p);
   source=path.join(base,'animation/character/thirdperson/male',set.base,match[2]);
  }
  const expected=extendAnimation(decodeCache(fs.readFileSync(source),false),rig);
  check(raw.equals(expected.bytes),'Original tracks, costume tracks and metadata preserved '+p);
  rigClips++;addedTracks+=expected.addedTracks;
 }
 if(!p.endsWith('.mesh.cache'))continue;
 const mesh=readActorMesh(raw,10);check(writeActorMesh(mesh).equals(raw),'Mesh serialization '+p);
 check(mesh.bones.length<=96,'DX9 per-mesh bone palette '+p);
 if(p.includes('/avatar/head/')){
  check(mesh.bones.every(n=>names.has(n)),'Common skeleton bone names '+p);
  if(rig)check(mesh.bones.every(n=>n.startsWith(rig.prefix)),'Costume uses independent bone chain '+p);
 }
 for(const prim of mesh.primitives){check(prim.ib.every((v,i)=>i%4!==0||prim.ib.readUInt32LE(i)<prim.vertices),'Triangle indices '+p);const stride=mesh.type===2?64:52,readsAllPaletteSlots=prim.material?.vs.includes('default_skined_vs')??false;
  for(let i=0;i<prim.vb.length;i+=stride){vertices++;for(let k=0;k<3;k++)check(Number.isFinite(prim.vb.readFloatLE(i+k*4)),'Vertex position '+p);
   if(mesh.type===2){let weight=0;for(let k=0;k<4;k++){const w=prim.vb.readFloatLE(i+40+k*4);check(Number.isFinite(w)&&w>=0,'Bone weight '+p);if(w>0||readsAllPaletteSlots)check(prim.vb[i+36+k]<mesh.bones.length,'Bone index, including slots read by the shader '+p);weight+=w;}check(Math.abs(weight-1)<.025,'Normalized weights '+p);}
  }
 const m=prim.material;if(!m)continue;
 if(p.startsWith('mesh/weapon/')){
  check(!m.vs.includes('default_weapon_vs'),'Native weapon vertex shader contract '+p);
  for(const name of m.ps){const shader=decodeCache(fs.readFileSync(file('shader/'+name+'.pd9.cache')),false);check(syncShaderSamplerReflection(shader).changed===0,'Consistent D3DX sampler reflection '+name);}
 }
 m.vs.forEach(n=>exists('shader/'+n+'.vd9.cache'));m.ps.forEach(n=>exists('shader/'+n+'.pd9.cache'));m.textures.flat().forEach(t=>exists(t.path+'.cache'));
 }
}
for(const w of manifest.weapons){
 exists('weapon/'+w.resource+'.lua.cache');exists(w.skeleton+'.cache');exists(w.icon+'.cache');if(w.killIcon)exists(w.killIcon+'.cache');
 exists('ui/skinf/lobby/'+w.resource+'.tga.cache');
 // Engine SetMesh is rooted at /mesh/weapon/, not the source game's prop path.
 for(const model of w.models){check(model.path.startsWith('mesh/weapon/'),'Client weapon model root '+model.path);exists(model.path+'.cache');}
 for(const name of ['idle','idlemenu','change','shoot','reload'])exists(`animation/prop/thirdperson/male/${w.animationSet}/${name}.anim.cache`);
 // Melee uses stdshoot1/2/3 and has no reload. Check the complete native
 // animation contract for this weapon class, including its movement states.
 const nativeDir=path.join(base,'animation/character/thirdperson/male',w.base);
 const required=fs.readdirSync(nativeDir).filter(p=>p.endsWith('.anim.cache'));
 check(required.length>0,'Native animation contract '+w.base);
 for(const name of required)exists(`animation/character/thirdperson/male/${w.animationSet}/${name}`);
}
// Identity rig conversion is independent of the source game's proportions.
const identity=readActorMesh(decodeCache(fs.readFileSync(file('mesh/character/thirdperson/avatar/basemodel/body01.mesh.cache')),false),10),before=identity.primitives.map(p=>Buffer.from(p.vb));retargetSkin(identity,nativeBones,nativeBones);
identity.primitives.forEach((p,j)=>{for(let v=0;v<p.vb.length;v+=64)for(let i=0;i<3;i++)check(Math.abs(p.vb.readFloatLE(v+4*i)-before[j].readFloatLE(v+4*i))<1e-5,'Identity retarget preserves geometry');});
if(rig){check(rigClips===manifest.rig.animations.clips,'Complete extended character animation inventory');check(addedTracks===manifest.rig.animations.addedTracks,'Complete costume animation track inventory');}
const report={checks,caches,vertices,cards:manifest.cards.length,weapons:manifest.weapons.length,rig:rig?{bones:combinedBones.length,clips:rigClips,addedTracks}:null,verifiedAt:new Date().toISOString()};fs.writeFileSync(path.join(stage,'actor-verification.json'),JSON.stringify(report,null,2)+'\n');console.log(report);
