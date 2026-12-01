import fs from 'node:fs';import path from 'node:path';import zlib from 'node:zlib';
import {sha256} from './pde-format.mjs';
import {bake} from './build-ai-navigation.mjs';
import {collisionTriangles} from './scene-collision.mjs';
const [stage='.tmpbuild/finalcombat-maps/import',output='src/AvatarStar.Server.Game/Config/AiNavigation']=process.argv.slice(2);
const manifest=JSON.parse(fs.readFileSync(path.join(stage,'manifest.json'),'utf8')),report=[];
fs.mkdirSync(output,{recursive:true});
for(const map of manifest.maps){
  const bytes=fs.readFileSync(path.join(stage,'resources',map.physics+'.cache')),hash=sha256(bytes),file=path.join(output,map.code+'.json.gz'),stamp=path.join(stage,map.code+'.nav.json');
  const regionHash=sha256(Buffer.from(JSON.stringify([map.deadVolumes,map.playableBounds])));
  if(fs.existsSync(file)&&fs.existsSync(stamp)){const old=JSON.parse(fs.readFileSync(stamp,'utf8'));if(old.physics===hash&&old.regionHash===regionHash){report.push(old);console.log(map.code+' navigation already verified');continue;}}
  console.log('Baking '+map.code+' '+map.name);const triangles=collisionTriangles(bytes),nodes=bake(triangles,map.deadVolumes,map.playableBounds);
  if(nodes.length<30)throw Error(map.code+' has no usable connected floor');
  fs.writeFileSync(file,zlib.gzipSync(JSON.stringify({version:1,cellSize:1,nodes,triangles}),{level:9}));
  const r={level:map.code,nodes:nodes.length,triangles:triangles.length,physics:hash,regionHash};report.push(r);fs.writeFileSync(stamp,JSON.stringify(r));console.log(JSON.stringify(r));
}
fs.writeFileSync(path.join(output,'finalcombat-sources.json'),JSON.stringify(report,null,2)+'\n');
