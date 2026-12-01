import fs from 'node:fs';
import path from 'node:path';
import {spawnSync} from 'node:child_process';
import {PdeArchive,luaStrings,sha256} from './pde-format.mjs';
import {embedOriginal} from './lua-chunk.mjs';
import {partitionActorPacks} from './partition-actor-packs.mjs';

const input=path.resolve(process.argv[2]??'.tmpbuild/finalcombat-actors/import');
const stage=path.resolve(process.argv[3]??'.tmpbuild/finalcombat-actors/split');
const basePde=path.resolve(process.argv[4]??'.tmpbuild/pde-native-compression/AvatarStar.rebuilt.pde');
const manifest=JSON.parse(fs.readFileSync(path.join(input,'manifest.json'),'utf8'));
const limit=0x80000000;
const run=(exe,args)=>{const r=spawnSync(exe,args,{stdio:'inherit'});if(r.error||r.status!==0)throw r.error??Error(exe+' exited '+r.status);};
if(fs.existsSync(stage)&&fs.readdirSync(stage).length)throw Error('Choose a clean output stage');
fs.mkdirSync(stage,{recursive:true});
const extra=path.join(stage,'actor-resources'),hook='scripts/newsys/custommaps.lua';
const marker='finalcombat/actors.mounted';
const markerBytes=Buffer.from('AvatarStar actor resources v1\n');
const loader=path.join(stage,'mount-actor-pack.luac');
run(path.resolve('tools/unpdec/Release/Lua/luac.exe'),['-o',loader,'client-patches/mount-actor-pack.lua']);
const code=embedOriginal(fs.readFileSync(loader),fs.readFileSync(path.join(input,'resources',hook)));
luaStrings(code);
const replacement=path.join(stage,'custommaps.luac');fs.writeFileSync(replacement,code);
const main=path.join(stage,'AvatarStar.pde'),actors=path.join(stage,'AvatarStar_actors.pde');
const adapter=path.resolve('.tmpbuild/pde-rebuild/pack-adapter/bin/Release/net8.0/PackAdapter.dll');
// Replace native resources in the main archive: character selection needs them
// before the lobby mounts the actor pack. Move only whitelisted imported map
// scene meshes to balance size, and keep every virtual path in exactly one pack.
const mainResources=path.join(stage,'main-resources'),importedPaths=new Set(manifest.resources.map(p=>p.toLowerCase())),nativeOverrides=new Set((manifest.nativeOverrides??[]).map(p=>p.toLowerCase()));
fs.mkdirSync(mainResources,{recursive:true});fs.mkdirSync(extra,{recursive:true});
const original=new PdeArchive(basePde),inventory=new Map();let originalFiles=0,partition;
try{
 const entries=new Map();
 for(const entry of original.entries().filter(e=>e.type===1)){
  const p=entry.path.toLowerCase();if(entries.has(p))throw Error('Duplicate baseline resource '+p);
  entries.set(p,entry);inventory.set(p,{archive:'AvatarStar.pde',bytes:entry.size});originalFiles++;
 }
 if(!entries.has(hook))throw Error('Baseline main archive is missing the startup hook');
 for(const p of importedPaths)inventory.set(p,{archive:entries.has(p)||nativeOverrides.has(p)||p===hook?'AvatarStar.pde':'AvatarStar_actors.pde',bytes:p===hook?code.length:fs.statSync(path.join(input,'resources',p)).size});
 inventory.set(marker,{archive:'AvatarStar_actors.pde',bytes:markerBytes.length});
 partition=partitionActorPacks(inventory);
 for(const [p,item] of inventory){
  const folder=item.archive==='AvatarStar.pde'?mainResources:extra,dest=path.join(folder,p);fs.mkdirSync(path.dirname(dest),{recursive:true});
  if(p===hook)fs.writeFileSync(dest,code);
  else if(p===marker)fs.writeFileSync(dest,markerBytes);
  else if(importedPaths.has(p))fs.copyFileSync(path.join(input,'resources',p),dest);
  else fs.writeFileSync(dest,original.data(entries.get(p)));
 }
}finally{original.close();}
run('dotnet',[adapter,'pack',mainResources,main]);
const mainPatch={originalFiles,hook,nativeOverrides:[...nativeOverrides],...partition};
if(fs.statSync(main).size>=limit)throw Error('Main archive exceeds native signed seek limit');
if(fs.statSync(main).size!==partition.estimates['AvatarStar.pde'].bytes)throw Error('Main archive size differs from block estimate');
console.log('Main archive ready',fs.statSync(main).size);
run('dotnet',[adapter,'pack',extra,actors]);
if(fs.statSync(actors).size>=limit)throw Error('Actor archive exceeds native signed seek limit');
if(fs.statSync(actors).size!==partition.estimates['AvatarStar_actors.pde'].bytes)throw Error('Actor archive size differs from block estimate');

// Verify the union against the complete build, including native overrides.
const a=new PdeArchive(main),b=new PdeArchive(actors),index=new Map();
for(const archive of [a,b])for(const entry of archive.entries().filter(e=>e.type===1)){
 if(index.has(entry.path.toLowerCase()))throw Error('Duplicate resource between split archives: '+entry.path);
 for(const block of archive.blocks(entry.block,entry.size))if(archive.real(block)+4096>limit)throw Error('Unreachable native file block');
 index.set(entry.path.toLowerCase(),{archive,entry});
}
let checked=0;
const walk=(dir,prefix='')=>fs.readdirSync(dir,{withFileTypes:true}).flatMap(e=>e.isDirectory()?walk(path.join(dir,e.name),prefix+e.name+'/'):[prefix+e.name]);
const complete=path.join(input,'all-resources'),all=walk(complete);
for(const file of all){const item=index.get(file.toLowerCase());if(!item)throw Error('Missing split resource '+file);
 const expected=file===hook?code:fs.readFileSync(path.join(complete,file));
 if(!item.archive.data(item.entry).equals(expected))throw Error('Split resource mismatch '+file);
 if(++checked%5000===0)console.log('Verified split resources',checked);
}
if(index.size!==all.length+1)throw Error('Unexpected split archive inventory');
a.close();b.close();
const report={version:1,nativeSeekLimit:limit,cards:manifest.cards.length,weapons:manifest.weapons.length,verifiedAt:new Date().toISOString(),files:checked,marker,
 main:{path:main,bytes:fs.statSync(main).size},actors:{path:actors,bytes:fs.statSync(actors).size},hookSha256:sha256(code),mainPatch};
fs.writeFileSync(path.join(stage,'split-verification.json'),JSON.stringify(report,null,2)+'\n');
console.log(JSON.stringify({files:checked,main:report.main,actors:report.actors}));
