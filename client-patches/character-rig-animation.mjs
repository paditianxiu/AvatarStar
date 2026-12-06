import fs from 'node:fs';
import path from 'node:path';
import {decodeCache} from './pde-format.mjs';

export function splitAnimation(raw) {
  let offset=0;
  const u32=()=>{if(offset+4>raw.length)throw Error('Truncated animation');const n=raw.readUInt32LE(offset);offset+=4;return n;};
  if(u32()!==0x500)throw Error('Unexpected animation type');
  const count=u32(),tracks=[];
  if(count>4096)throw Error('Unexpected track count');
  for(let i=0;i<count;i++){
    const start=offset,length=u32();
    if(!length||length>255||offset+length>raw.length)throw Error('Unexpected track name');
    const name=raw.subarray(offset,offset+length).toString('utf8');offset+=length;
    const frames=u32(),values=u32();
    if(!frames||values!==frames*7||offset+values*4>raw.length)throw Error('Unexpected track frames: '+name);
    const data=raw.subarray(offset,offset+values*4);offset+=values*4;
    tracks.push({name,frames,data,bytes:raw.subarray(start,offset)});
  }
  return {tracks,tail:raw.subarray(offset),trackEnd:offset};
}

export function extendAnimation(raw,rig,previewPose) {
  const parsed=splitAnimation(raw),native=new Map(rig.nativeBones.map(b=>[b.name,b])),costume=new Map(rig.costumeBones.map(b=>[b.name,b]));
  const duplicates=[],deltas=[];
  for(const track of parsed.tracks){
    const source=native.get(track.name),target=costume.get(track.name);
    if(!source||!target)continue;
    const name=Buffer.from(rig.prefix+track.name),header=Buffer.alloc(12+name.length),data=Buffer.from(track.data);
    header.writeUInt32LE(name.length);name.copy(header,4);header.writeUInt32LE(track.frames,4+name.length);header.writeUInt32LE(track.frames*7,8+name.length);
    const preview=previewPose?.[track.name];
    if (preview && (preview.position.length!==3 || preview.rotation.length!==4 ||
        ![...preview.position,...preview.rotation].every(Number.isFinite) || Math.abs(Math.hypot(...preview.rotation)-1)>1e-5)) {
      throw Error('Invalid preview pose: '+track.name);
    }
    let maxDelta=0,maxLengthDrift=0,firstLength=null;
    for(let frame=0;frame<track.frames;frame++){
      const at=frame*28,delta=[];
      for(let k=0;k<3;k++){
        const v=track.data.readFloatLE(at+k*4),d=v-source.position[k];delta.push(d);
        if(!Number.isFinite(v))throw Error('Invalid translation');
        data.writeFloatLE(preview ? preview.position[k] : target.position[k]+d,at+k*4);
      }
      if (preview) preview.rotation.forEach((value,k)=>data.writeFloatLE(value,at+12+k*4));
      const boneLength=Math.hypot(...[0,1,2].map(k=>data.readFloatLE(at+k*4)));
      if(firstLength===null)firstLength=boneLength;
      maxLengthDrift=Math.max(maxLengthDrift,Math.abs(boneLength-firstLength));
      maxDelta=Math.max(maxDelta,Math.hypot(...delta));
      if(!preview&&!data.subarray(at+12,at+28).equals(track.data.subarray(at+12,at+28)))throw Error('Rotation unexpectedly changed');
    }
    duplicates.push(Buffer.concat([header,data]));deltas.push({name:track.name,frames:track.frames,maxDelta,maxLengthDrift});
  }
  const header=Buffer.from(raw.subarray(0,8));header.writeUInt32LE(parsed.tracks.length+duplicates.length,4);
  const output=Buffer.concat([header,...parsed.tracks.map(t=>t.bytes),...duplicates,parsed.tail]);
  const check=splitAnimation(output);
  if(!check.tail.equals(parsed.tail))throw Error('Animation metadata tail changed');
  parsed.tracks.forEach((t,i)=>{if(!t.bytes.equals(check.tracks[i].bytes))throw Error('Original track changed');});
  return {bytes:output,deltas,tracks:parsed.tracks.length,addedTracks:duplicates.length,tailBytes:parsed.tail.length};
}


// Shop cards, the fitting room, gestures and some accessory previews load
// independent clips outside thirdperson. Only the full avatar rig belongs
// here: pet and accessory rigs may share names such as root and head.
export function sharedAvatarAnimationPaths(baseline, nativeBones) {
  const root = 'animation/character';
  const avatarNames = nativeBones.map(bone => bone.name).filter(Boolean);
  const files = [];
  for (const group of ['avatar', 'card', 'gesture', 'indie']) {
    const directory = path.join(baseline, root, group);
    for (const filename of fs.readdirSync(directory, {recursive: true})) {
      if (!filename.endsWith('.anim.cache')) continue;
      const virtual = `${root}/${group}/${filename.replaceAll('\\', '/')}`.toLowerCase();
      const {tracks} = splitAnimation(decodeCache(fs.readFileSync(path.join(baseline, virtual)), false));
      const trackNames = new Set(tracks.map(track => track.name));
      if (avatarNames.every(name => trackNames.has(name))) files.push(virtual);
    }
  }
  return files.sort();
}
