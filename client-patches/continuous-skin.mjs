import {modelPose} from './retarget-skin.mjs';

const sub=(a,b)=>a.map((x,i)=>x-b[i]),len=a=>Math.hypot(...a),dot=(a,b)=>a.reduce((s,x,i)=>s+x*b[i],0);
const norm=a=>{const n=len(a);return n>1e-10?a.map(x=>x/n):[0,1,0];};
const mirror=a=>[-a[0],a[1],a[2]];
function solve(a,b){
 const n=a.length,m=b[0].length,A=a.map((r,i)=>[...r,...b[i]]);
 for(let k=0;k<n;k++){
  let best=k;for(let i=k+1;i<n;i++)if(Math.abs(A[i][k])>Math.abs(A[best][k]))best=i;
  if(Math.abs(A[best][k])<1e-12)throw Error('Singular RBF system');
  [A[k],A[best]]=[A[best],A[k]];const d=A[k][k];for(let j=k;j<n+m;j++)A[k][j]/=d;
  for(let i=0;i<n;i++)if(i!==k){const f=A[i][k];if(Math.abs(f)<1e-30)continue;for(let j=k;j<n+m;j++)A[i][j]-=f*A[k][j];}
 }
 return A.map(r=>r.slice(n));
}
function half(h){const s=h&0x8000?-1:1,e=(h>>>10)&31,m=h&1023;return s*(e===0?2**-14*m/1024:e===31?(m?NaN:Infinity):2**(e-15)*(1+m/1024));}
function toHalf(n){if(!Number.isFinite(n))throw Error('Nonfinite direction');const sign=n<0?0x8000:0;n=Math.abs(n);if(n<2**-14)return sign|Math.round(n*2**24);let e=Math.floor(Math.log2(n)),m=Math.round((n/2**e-1)*1024);if(m===1024){m=0;e++;}return sign|((e+15)<<10)|m;}
function determinant(j){return j[0][0]*(j[1][1]*j[2][2]-j[1][2]*j[2][1])-j[0][1]*(j[1][0]*j[2][2]-j[1][2]*j[2][0])+j[0][2]*(j[1][0]*j[2][1]-j[1][1]*j[2][0]);}
function normalMatrix(j,v){
 const a=j[0],b=j[1],c=j[2];
 const cof=[[b[1]*c[2]-b[2]*c[1],b[2]*c[0]-b[0]*c[2],b[0]*c[1]-b[1]*c[0]],[c[1]*a[2]-c[2]*a[1],c[2]*a[0]-c[0]*a[2],c[0]*a[1]-c[1]*a[0]],[a[1]*b[2]-a[2]*b[1],a[2]*b[0]-a[0]*b[2],a[0]*b[1]-a[1]*b[0]]];
 const d=determinant(j),sign=d<0?-1:1;return norm(cof.map(r=>dot(r,v)*sign));
}
export function createContinuousMapping(sourceBones,targetBones,options={}){
 const sourcePose=modelPose(sourceBones),targetPose=modelPose(targetBones),sm=new Map(sourceBones.map((b,i)=>[b.name.toLowerCase(),i])),tm=new Map(targetBones.map((b,i)=>[b.name.toLowerCase(),i]));
 function mappedName(name){name=name.toLowerCase();if(/^finger3_[abc]_[lr]$/.test(name)&&!sm.has(name.replace('finger3_','finger2_')))name=name.replace('finger3_','finger2_');return name;}
 const controls=[],degenerateControls=[];
 function add(name,a,b){const old=controls.find(c=>len(sub(c.source,a))<1e-6);if(old){degenerateControls.push({name,coincidentWith:old.name,targetDifference:len(sub(old.target,b))});return;}controls.push({name,source:a,target:b});}
 const anatomy=['hip','back_b','chest','head',...['l','r'].flatMap(s=>['shoulder','arm','elbow','wrist','hand','leg','knee','ankle','toe','toetip','heel','thumb_a','thumb_b','thumb_c','finger1_a','finger1_b','finger1_c','finger2_a','finger2_b','finger2_c','finger3_a','finger3_b','finger3_c','finger4_a','finger4_b','finger4_c'].map(x=>x+'_'+s))];
 const usedTargets=new Set();for(const name of anatomy){const i=sm.get(name),n=mappedName(name),j=tm.get(n);if(i===undefined||j===undefined||usedTargets.has(n))continue;usedTargets.add(n);add(name,sourcePose[i].position,targetPose[j].position);}
 // Optional exact reflection removes incidental submillimetre rig asymmetry.
 if(options.symmetric!==false){for(const c of controls.filter(c=>c.name.endsWith('_l'))){const r=controls.find(r=>mappedName(r.name)===c.name.replace(/_l$/,'_r'));if(!r)continue;const a=c.source.map((v,i)=>(v+mirror(r.source)[i])/2),b=c.target.map((v,i)=>(v+mirror(r.target)[i])/2);c.source=a;c.target=b;r.source=mirror(a);r.target=mirror(b);}}
 const height=targetPose[tm.get('head')].position[1]/sourcePose[sm.get('head')].position[1];
 const n=controls.length,p=c=>[1,...c.source],reg=options.regularization??1e-7;
 const A=Array.from({length:n+4},()=>Array(n+4).fill(0)),B=Array.from({length:n+4},()=>[0,0,0]);
 for(let i=0;i<n;i++){for(let j=0;j<n;j++)A[i][j]=len(sub(controls[i].source,controls[j].source))+(i===j?reg:0);for(let j=0;j<4;j++)A[i][n+j]=A[n+j][i]=p(controls[i])[j];B[i]=controls[i].target;}
 const coefficients=solve(A,B);
 function evaluate(x,withJacobian=false){
  const y=coefficients[n].map((v,k)=>v+coefficients[n+1][k]*x[0]+coefficients[n+2][k]*x[1]+coefficients[n+3][k]*x[2]);
  const J=withJacobian?Array.from({length:3},(_,k)=>[0,1,2].map(i=>coefficients[n+1+i][k])):null;
  for(let i=0;i<n;i++){const d=sub(x,controls[i].source),r=len(d);for(let k=0;k<3;k++){y[k]+=coefficients[i][k]*r;if(J&&r>1e-9)for(let q=0;q<3;q++)J[k][q]+=coefficients[i][k]*d[q]/r;}}
  return withJacobian?{position:y,jacobian:J}:y;
 }
 function bone(name){let i=sm.get(name.toLowerCase());if(i===undefined)throw Error('Missing source bone '+name);while(i>=0){const j=tm.get(mappedName(sourceBones[i].name));if(j!==undefined)return targetBones[j].name;i=sourceBones[i].parent;}throw Error('Unmapped bone '+name);}
 const anchorErrors=controls.map(c=>({name:c.name,error:len(sub(evaluate(c.source),c.target))}));
 const symmetryErrors=controls.map(c=>len(sub(evaluate(mirror(c.source)),mirror(evaluate(c.source)))));
 return {evaluate,bone,height,controls,coefficients,report:{controls:n,degenerateControls,maxAnchorError:Math.max(...anchorErrors.map(x=>x.error)),anchorErrors,maxControlSymmetryError:Math.max(...symmetryErrors)}};
}

export function applyContinuousMapping(mesh,mapping){
 if(mesh.type!==2)throw Error('Expected skinned mesh');
 const mapped=mesh.bones.map(n=>mapping.bone(n)),names=[...new Set(mapped)],ids=new Map(names.map((n,i)=>[n,i])),boxes=names.map(()=>({min:[Infinity,Infinity,Infinity],max:[-Infinity,-Infinity,-Infinity]}));
 let count=0,minDet=Infinity,negativeJacobian=0,maxSymmetry=0;
 for(const primitive of mesh.primitives){primitive.vb=Buffer.from(primitive.vb);const vb=primitive.vb;for(let p=0;p<vb.length;p+=64){
  const x=[0,1,2].map(i=>vb.readFloatLE(p+i*4)),{position:y,jacobian:J}=mapping.evaluate(x,true),det=determinant(J);minDet=Math.min(minDet,det);if(det<=0)negativeJacobian++;
  const sy=mapping.evaluate(mirror(x));maxSymmetry=Math.max(maxSymmetry,len(sub(sy,mirror(y))));
  for(let k=0;k<3;k++)vb.writeFloatLE(y[k],p+k*4);
  for(const offset of [12,20,28]){const v=[0,1,2].map(i=>half(vb.readUInt16LE(p+offset+i*2))),out=offset===12?normalMatrix(J,v):norm(J.map(row=>dot(row,v)));for(let k=0;k<3;k++)vb.writeUInt16LE(toHalf(out[k]),p+offset+k*2);}
  const weights=new Map();let sum=0;for(let k=0;k<4;k++){const w=vb.readFloatLE(p+40+4*k);if(!Number.isFinite(w)||w<0)throw Error('Invalid skin weight');if(w===0)continue;const mappedName=mapped[vb[p+36+k]];if(mappedName===undefined)throw Error('Invalid palette index');const id=ids.get(mappedName);weights.set(id,(weights.get(id)??0)+w);sum+=w;}
  if(sum<.98||sum>1.02)throw Error('Unnormalized source weights '+sum);const entries=[...weights];for(let k=0;k<4;k++){vb[p+36+k]=entries[k]?.[0]??0;vb.writeFloatLE((entries[k]?.[1]??0)/sum,p+40+4*k);}
  for(const [id] of entries)for(let k=0;k<3;k++){boxes[id].min[k]=Math.min(boxes[id].min[k],y[k]);boxes[id].max[k]=Math.max(boxes[id].max[k],y[k]);}count++;
 }}
 mesh.bones=names;mesh.bounds=Buffer.alloc(names.length*24);boxes.forEach((b,i)=>[...b.min,...b.max].forEach((v,j)=>mesh.bounds.writeFloatLE(Number.isFinite(v)?v:0,i*24+j*4)));
 return {vertices:count,minJacobianDeterminant:minDet,negativeJacobianVertices:negativeJacobian,maxVertexMirrorError:maxSymmetry,mappedBones:names.length};
}

export function edgeStatistics(source,target){
 const ratios=[];for(let k=0;k<source.primitives.length;k++){const a=source.primitives[k],b=target.primitives[k],point=(vb,i)=>[0,1,2].map(k=>vb.readFloatLE(i*64+4*k));for(let j=0;j<a.ib.length;j+=12){const ids=[0,1,2].map(k=>a.ib.readUInt32LE(j+4*k));for(let k=0;k<3;k++){const i=ids[k],n=ids[(k+1)%3],u=len(sub(point(a.vb,i),point(a.vb,n))),v=len(sub(point(b.vb,i),point(b.vb,n)));if(u>1e-5)ratios.push(v/u);}}}
 ratios.sort((a,b)=>a-b);const at=q=>ratios[Math.floor((ratios.length-1)*q)];return {edges:ratios.length,min:at(0),p01:at(.01),p50:at(.5),p99:at(.99),max:at(1),above3:ratios.filter(x=>x>3).length};
}

