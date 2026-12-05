import fs from 'node:fs';
import path from 'node:path';

const main='AvatarStar.pde',actors='AvatarStar_actors.pde',block=4096,limit=0x80000000;

// Match PDEPack's padded file/directory blocks and one allocation table per
// 1024 data blocks. Only populated directories are materialized by callers.
export function estimateActorPacks(inventory){
 const estimates={};
 for(const archive of [main,actors]){
  const directories=new Map([['',new Set()]]);let files=0,payloadBytes=0,dataBlocks=0;
  for(const [resource,item] of inventory){
   if(item.archive!==archive)continue;
   if(!Number.isSafeInteger(item.bytes)||item.bytes<0)throw Error('Invalid resource size: '+resource);
   const parts=resource.split('/');if(parts.some(p=>!p||p==='.'||p==='..'))throw Error('Invalid resource path: '+resource);
   let parent='';
   for(let i=0;i<parts.length-1;i++){
    directories.get(parent).add('d:'+parts[i]);
    parent+=(parent?'/':'')+parts[i];if(!directories.has(parent))directories.set(parent,new Set());
   }
   directories.get(parent).add('f:'+parts.at(-1));
   files++;payloadBytes+=item.bytes;dataBlocks+=Math.max(1,Math.ceil(item.bytes/block));
  }
  const directoryBlocks=[...directories.values()].reduce((n,children)=>n+Math.max(1,Math.ceil(children.size/32)),0),allocationBlocks=Math.ceil((dataBlocks+directoryBlocks)/1024);
  estimates[archive]={files,payloadBytes,dataBlocks,directoryBlocks,allocationBlocks,bytes:(dataBlocks+directoryBlocks+allocationBlocks)*block};
 }
 for(const [resource,item] of inventory)if(!estimates[item.archive])throw Error('Unknown resource archive: '+resource);
 return estimates;
}

// Startup needs the common skeleton and native animations before the lobby's
// mount hook runs. Balance only explicitly imported scene meshes, which are
// first read when entering a match after the actor archive is mounted.
export function partitionActorPacks(inventory,mapManifest=path.resolve('.tmpbuild/finalcombat-maps/import/manifest.json')){
 const maps=JSON.parse(fs.readFileSync(mapManifest,'utf8').replace(/^\uFEFF/,''));
 if(!Array.isArray(maps.maps))throw Error('Invalid imported-map manifest');
 const whitelist=new Set(maps.maps.map(map=>{
  if(typeof map.mesh!=='string'||!/^mesh\/scene\/level\d+\/scene\.mesh$/i.test(map.mesh))throw Error('Invalid map mesh in manifest');
  return map.mesh.toLowerCase()+'.cache';
 }));
 const candidates=[...inventory].filter(([resource,item])=>item.archive===main&&whitelist.has(resource)).sort((a,b)=>b[1].bytes-a[1].bytes||a[0].localeCompare(b[0]));
 let estimates=estimateActorPacks(inventory);const relocations=[];
 for(const [resource,item] of candidates){
  const before=estimates[main].bytes-estimates[actors].bytes;if(before<=0)break;
  item.archive=actors;const after=estimateActorPacks(inventory);
  if(Math.abs(after[main].bytes-after[actors].bytes)>=Math.abs(before)){item.archive=main;continue;}
  relocations.push({path:resource,from:main,to:actors,bytes:item.bytes});estimates=after;
 }
 if (estimates[main].bytes >= limit) {
  // Imported map collision loads at match entry along with the scene mesh.
  // Only use collision belonging to maps whose mesh is in the actor archive.
  const collision = maps.maps.flatMap(map => {
   const mesh = map.mesh.toLowerCase();
   const expected = mesh.replace(/\.mesh$/, '.physx');
   if (map.physics?.toLowerCase() !== expected || inventory.get(mesh+'.cache')?.archive !== actors) return [];
   const resource = expected+'.cache';
   const item = inventory.get(resource);
   return item?.archive === main ? [[resource, item]] : [];
  }).sort((a,b) => b[1].bytes-a[1].bytes || a[0].localeCompare(b[0]));
  const mainTarget = limit - 16*1024*1024;
  for (const [resource, item] of collision) {
   if (estimates[main].bytes <= mainTarget) break;
   item.archive = actors;
   const after = estimateActorPacks(inventory);
   if (after[actors].bytes >= limit) {
    item.archive = main;
    continue;
   }
   relocations.push({path:resource,from:main,to:actors,bytes:item.bytes});
   estimates = after;
  }
 }
 for(const [archive,estimate] of Object.entries(estimates))if(estimate.bytes>=limit)throw Error('Cannot partition below native signed 2 GiB limit: '+archive+' estimated '+estimate.bytes);
 return {relocations,estimates};
}
