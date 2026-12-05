import fs from 'node:fs';
import path from 'node:path';
import {spawnSync} from 'node:child_process';
import {PdeArchive,decodeCache,sha256} from './pde-format.mjs';
import {cacheHeader,rekeyCache,cacheChecksum} from './cache-format.mjs';
import {decodeCacheNative} from './cache-native.mjs';
import {estimateActorPacks,partitionActorPacks} from './partition-actor-packs.mjs';

// Rebuild from the installed archive inventories so previous weapon/icon fixes
// survive. Native rig resources stay available before the lobby mounts actors;
// selected imported map resources provide safe space in the actor archive.
const changes=path.resolve(process.argv[2]);
const output=path.resolve(process.argv[3]);
const args=process.argv.slice(2);
const mainOnly=args.includes('--main-only');
const preservePlacement=mainOnly||args.includes('--preserve-placement');
const game=path.resolve(args.slice(2).find(arg=>!arg.startsWith('--'))??'C:/Game/AvatarStar');
if(!args[0]||!args[1])throw Error('Usage: build-character-rig-repair-pde.mjs <changes/resources> <new-output> [game-directory] [--main-only|--preserve-placement]');
if (fs.existsSync(path.join(game,'AvatarStar_costumes.pde'))) {
 throw Error('This two-archive builder cannot update a split costume rig. Use build-costume-pack.mjs for new costumes.');
}
if(fs.existsSync(output))throw Error('Choose a new output directory');
fs.mkdirSync(output,{recursive:true});
const walk=(root,prefix='')=>fs.readdirSync(root,{withFileTypes:true}).flatMap(e=>e.isDirectory()?walk(path.join(root,e.name),prefix+e.name+'/'):[prefix+e.name]);
const changed=new Map(walk(changes).map(p=>[p,path.join(changes,p)]));
const compression=path.join(output,'compression');fs.mkdirSync(compression);
const adapter=path.resolve('.tmpbuild/pde-rebuild/pack-adapter/bin/Release/net8.0/PackAdapter.dll');
function run(args,label){const r=spawnSync('dotnet',[adapter,...args],{encoding:'utf8',maxBuffer:64*1024*1024});fs.writeFileSync(path.join(output,label+'.log'),(r.stdout??'')+(r.stderr??''));if(r.error||r.status!==0)throw r.error??Error(label+' failed, see log');}
const jobs=[];let cacheBytes=0;
for(const [p,filename] of changed){
 const cache=fs.readFileSync(filename);
 if(!p.endsWith('.cache'))throw Error('Unexpected repair resource '+p);
 const raw=decodeCache(cache,false),header=cacheHeader(cache);
 if(cache[header.base+12]!==0x6e){
  if(!decodeCacheNative(cache,false,{fill:0xcd}).equals(raw)||cacheChecksum(cache,'/'+p.slice(0,-6))!==cache.readUInt32LE(header.base+4))throw Error('Invalid prepared repair cache '+p);
  cacheBytes+=cache.length;continue;
 }
 const input=path.join(compression,jobs.length+'.raw'),qlz=path.join(compression,jobs.length+'.qlz');
 fs.writeFileSync(input,raw);jobs.push({file:p,input,output:qlz});
}
const list=path.join(compression,'jobs.json');fs.writeFileSync(list,JSON.stringify(jobs));
if(jobs.length)run(['compress-list',list,path.join(compression,'complete.txt')],'compression');
for(const job of jobs){
 const original=fs.readFileSync(changed.get(job.file)),raw=fs.readFileSync(job.input),qlz=fs.readFileSync(job.output);
 const bytes=Buffer.alloc(33+qlz.length);original.copy(bytes,0,0,8);bytes.writeUInt32LE(qlz.length+9,12);bytes.writeUInt32LE(1,20);bytes[24]=0x6f;bytes.writeUInt32LE(qlz.length+9,25);bytes.writeUInt32LE(raw.length,29);qlz.copy(bytes,33);
 const keyed=rekeyCache(bytes,'/'+job.file.slice(0,-6));
 if(!decodeCache(keyed,false).equals(raw)||!decodeCacheNative(keyed,false,{fill:0xcd}).equals(raw)||cacheChecksum(keyed,'/'+job.file.slice(0,-6))!==keyed.readUInt32LE(cacheHeader(keyed).base+4))throw Error('Invalid compressed cache '+job.file);
 const filename=job.output+'.cache';fs.writeFileSync(filename,keyed);
 changed.set(job.file,filename);cacheBytes+=keyed.length;
}
console.log('Compressed and verified repair caches',changed.size,cacheBytes);
const mainFolder=path.join(output,'main-resources'),actorFolder=path.join(output,'actor-resources');
fs.mkdirSync(mainFolder);fs.mkdirSync(actorFolder);
const inventory=new Map(),installed=[];
const pending=new Set(changed.keys());
const nativeBaseline=path.resolve('.tmpbuild/pde-native-compression/all-resources');
const customAvatarAsset = p => /^mesh\/character\/thirdperson\/avatar\/(?:head\/(?:hair|helmet)\/(?:mesh|tex)|skin\/tex)_custom_[a-z0-9_]+\.(?:mesh|dds)\.cache$/.test(p);
const commonNative=p=>p==='skeleton/basemodel.skel.cache'||customAvatarAsset(p)||(/^animation\/character\/.+\.anim\.cache$/.test(p)&&fs.existsSync(path.join(nativeBaseline,p)));
for(const [name,folder] of [['AvatarStar.pde',mainFolder],['AvatarStar_actors.pde',actorFolder]]){
 const filename=path.join(game,name),archive=new PdeArchive(filename);let count=0;
 installed.push({name,bytes:archive.size,sha256:sha256(fs.readFileSync(filename))});
 try{for(const entry of archive.entries().filter(e=>e.type===1)){
  const p=entry.path.toLowerCase();if(inventory.has(p))throw Error('Installed archives contain duplicate '+p);
  const replacement=changed.has(p)?fs.readFileSync(changed.get(p)):null;
  if(mainOnly&&replacement&&folder!==mainFolder)throw Error('Patch requires a change to the actor archive: '+p);
  const data=replacement??archive.data(entry);
  const destination=preservePlacement?folder:commonNative(p)?mainFolder:folder;
  if(!mainOnly||destination===mainFolder){
   const filename=path.join(destination,p);fs.mkdirSync(path.dirname(filename),{recursive:true});fs.writeFileSync(filename,data);
  }
  inventory.set(p,{archive:destination===actorFolder?'AvatarStar_actors.pde':'AvatarStar.pde',bytes:data.length,sha256:sha256(data),changed:pending.delete(p)});count++;
 }}finally{archive.close();}
 console.log(mainOnly&&folder===actorFolder?'Verified existing archive':'Materialized',name,count);
}
if(preservePlacement&&pending.size)throw Error('Placement-preserving repair must replace existing resources: '+[...pending].join(', '));
for(const p of pending){
 const data=fs.readFileSync(changed.get(p));
 const main=commonNative(p),filename=path.join(main?mainFolder:actorFolder,p);fs.mkdirSync(path.dirname(filename),{recursive:true});fs.writeFileSync(filename,data);inventory.set(p,{archive:main?'AvatarStar.pde':'AvatarStar_actors.pde',bytes:data.length,sha256:sha256(data),changed:true});
}
const partition=new Map([...inventory].map(([p,v])=>[p,{archive:v.archive,bytes:v.bytes}]));
const {relocations:mapRelocations,estimates:partitionEstimates}=preservePlacement
 ?{relocations:[],estimates:estimateActorPacks(partition)}
 :partitionActorPacks(partition);
for(const [name,estimate] of Object.entries(partitionEstimates))if(estimate.bytes>=0x80000000)throw Error('Native signed seek limit would be exceeded: '+name);
for(const relocation of mapRelocations){
 const from=path.join(mainFolder,relocation.path),to=path.join(actorFolder,relocation.path);fs.mkdirSync(path.dirname(to),{recursive:true});fs.renameSync(from,to);inventory.get(relocation.path).archive='AvatarStar_actors.pde';
}
for(const [p,v] of inventory)if(commonNative(p)&&v.archive!=='AvatarStar.pde')throw Error('Early native character resource moved out of main: '+p);
const archives=[];
for(const [name,folder] of [['AvatarStar.pde',mainFolder],['AvatarStar_actors.pde',actorFolder]]){
 const keepInstalled=mainOnly&&folder===actorFolder;
 const filename=path.join(keepInstalled?game:output,name);
 if(!keepInstalled)run(['pack',folder,filename],name+'.pack');
 if(fs.statSync(filename).size>=0x80000000)throw Error('Native signed seek limit exceeded: '+name);
 const archive=new PdeArchive(filename);let count=0;
 try{for(const entry of archive.entries().filter(e=>e.type===1)){
  const p=entry.path.toLowerCase(),expected=inventory.get(p);if(!expected||expected.archive!==name||expected.sha256!==sha256(archive.data(entry)))throw Error('PDE readback mismatch '+p);
  count++;
 }}finally{archive.close();}
 archives.push({name,files:count,bytes:fs.statSync(filename).size,sha256:sha256(fs.readFileSync(filename))});
 if(keepInstalled&&archives.at(-1).sha256!==installed.find(archive=>archive.name===name).sha256)throw Error('Installed actor archive changed during rebuild');
 console.log(keepInstalled?'Verified unchanged':'Rebuilt and verified',archives.at(-1));
}
const report={builtAt:new Date().toISOString(),installed,archives,replacements:mainOnly?['AvatarStar.pde']:archives.map(archive=>archive.name),repairCaches:changed.size,repairBytes:cacheBytes,files:inventory.size,mapRelocations,partitionEstimates,inventory:Object.fromEntries(inventory)};
if(archives.reduce((n,a)=>n+a.files,0)!==inventory.size)throw Error('Combined archive inventory mismatch');
fs.writeFileSync(path.join(output,'pack-verification.json'),JSON.stringify(report,null,2));
console.log('Verified complete archive union',inventory.size);
