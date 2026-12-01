import {modelPose,rotate} from './retarget-skin.mjs';
import {createContinuousMapping,applyContinuousMapping} from './continuous-skin.mjs';

const add=(a,b)=>a.map((v,i)=>v+b[i]),sub=(a,b)=>a.map((v,i)=>v-b[i]),mul=(a,s)=>a.map(v=>v*s),length=a=>Math.hypot(...a);
const inv=q=>{const n=q.reduce((s,v)=>s+v*v,0);return [-q[0]/n,-q[1]/n,-q[2]/n,q[3]/n];};
function align(a,b){const norm=v=>mul(v,1/length(v));a=norm(a);b=norm(b);const d=a.reduce((s,v,i)=>s+v*b[i],0);if(d<-.999999){const axis=norm(Math.abs(a[0])<.9?[0,-a[2],a[1]]:[-a[1],a[0],0]);return [...axis,0];}const q=[a[1]*b[2]-a[2]*b[1],a[2]*b[0]-a[0]*b[2],a[0]*b[1]-a[1]*b[0],1+d],n=length(q);return mul(q,1/n);}

export function buildCostumeRig(nativeBones,canonicalSourceBones){
 if(nativeBones[0]?.parent!==-1||nativeBones[0].position.some(v=>Math.abs(v)>1e-8)||nativeBones[0].rotation.some((v,i)=>Math.abs(v-(i===3?1:0))>1e-8))throw Error('Costume rig requires the native identity root');
 const nativePose=modelPose(nativeBones),sourcePose=modelPose(canonicalSourceBones),sm=new Map(canonicalSourceBones.map((b,i)=>[b.name.toLowerCase(),i])),nm=new Map(nativeBones.map((b,i)=>[b.name.toLowerCase(),i]));
 const head=nm.get('head'),sourceHead=sm.get('head'),scale=nativePose[head].position[1]/sourcePose[sourceHead].position[1],prefix='fca_rig_',positions=[],inferred=[];
 function sourceName(name){
  if(/^finger2_[abc]_[lr]$/.test(name)&&!sm.has(name)&&sm.has(name.replace('finger2_','finger3_')))return name.replace('finger2_','finger3_');
  if(/^finger3_[abc]_[lr]$/.test(name)&&!sm.has(name.replace('finger3_','finger2_'))&&sm.has(name))return null;
  if(name==='hat')return null;
  return sm.has(name)?name:null;
 }
 for(let i=0;i<nativeBones.length;i++){
  const b=nativeBones[i],name=b.name.toLowerCase(),src=sourceName(name);
  if(src!==null){positions.push(mul(sourcePose[sm.get(src)].position,scale));continue;}
  if(/^finger[34]_[abc]_[lr]$/.test(name)){
   const side=name.at(-1),wrist=nm.get('wrist_'+side),middle=nm.get('finger2_a_'+side),sourceWrist=sm.get('wrist_'+side),sourceMiddle=sm.get(sourceName('finger2_a_'+side)),a=sub(nativePose[middle].position,nativePose[wrist].position),b=sub(sourcePose[sourceMiddle].position,sourcePose[sourceWrist].position),s=length(b)*scale/length(a),q=align(a,b);
   positions.push(add(mul(sourcePose[sourceWrist].position,scale),rotate(mul(sub(nativePose[i].position,nativePose[wrist].position),s),q)));inferred.push({name:nativeBones[i].name,method:'uniform palm transform',scale:s});continue;
  }
  if(name==='hat'){positions.push(add(positions[head],[0,.10,0]));inferred.push({name:b.name,method:'head attachment; source hat at origin excluded'});continue;}
  const parent=b.parent;if(parent<0)positions.push([0,0,0]);else positions.push(add(positions[parent],mul(sub(nativePose[i].position,nativePose[parent].position),scale)));
  inferred.push({name:b.name,method:'parent offset scaled',scale});
 }
 const costumeBones=nativeBones.map((b,i)=>({name:b.name,parent:b.parent,position:b.parent<0?positions[i]:rotate(sub(positions[i],positions[b.parent]),inv(nativePose[b.parent].rotation)),rotation:[...b.rotation]}));
 // The client initializes only bone zero as a root. Attach the costume chain
 // to that identity bone so every later global pose is actually calculated.
 const costumePose=modelPose(costumeBones),combinedBones=[...nativeBones.map(b=>({...b,position:[...b.position],rotation:[...b.rotation]})),...costumeBones.map(b=>({...b,name:prefix+b.name,parent:b.parent<0?0:b.parent+nativeBones.length,position:[...b.position],rotation:[...b.rotation]}))];
 const report={canonicalSource:'leader_tp_skeleton',scale,nativeCount:nativeBones.length,costumeCount:costumeBones.length,combinedCount:combinedBones.length,costumeRootParent:0,inferred,maxPositionError:Math.max(...costumePose.map((b,i)=>length(sub(b.position,positions[i])))),maxGlobalRotationError:Math.max(...costumePose.map((b,i)=>length(sub(b.rotation,nativePose[i].rotation))))};
 return {nativeBones,costumeBones,combinedBones,prefix,report};
}

const mappingCache=new WeakMap();
export function retargetCostumeMesh(mesh,sourceBones,rig){
 let bySource=mappingCache.get(rig);if(!bySource){bySource=new WeakMap();mappingCache.set(rig,bySource);}let mapping=bySource.get(sourceBones);if(!mapping){mapping=createContinuousMapping(sourceBones,rig.costumeBones,{symmetric:false});bySource.set(sourceBones,mapping);}
 const result=applyContinuousMapping(mesh,mapping);mesh.bones=mesh.bones.map(n=>rig.prefix+n);
 return {...result,...mapping.report,prefix:rig.prefix};
}

