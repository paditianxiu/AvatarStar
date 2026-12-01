// Renders a three-quarter scene view for maps that shipped without lobby art.
const width = 338, height = 216;
const half = new Float32Array(65536);
for (let value = 0; value < half.length; value++) {
  const exponent = value >> 10 & 31, fraction = value & 1023;
  half[value] = (value & 32768 ? -1 : 1) * (exponent === 0
    ? fraction * 2 ** -24
    : (1 + fraction / 1024) * 2 ** (exponent - 15));
}

function quantile(values, q) {
  values.sort((a, b) => a - b);
  return values[Math.floor((values.length - 1) * q)];
}

function sample(tex, u, v) {
  const x = Math.floor((u - Math.floor(u)) * tex.width);
  const y = Math.floor((v - Math.floor(v)) * tex.height);
  return (y * tex.width + x) * 4;
}

const surfaceSlot = /^(?:color(?:map)?[0-3]?|decal[1-3]map)$/i;
const skyTexture = /(?:skydome|skybox|\bsky[0-9]|(?:^|[/_])sky(?:[_\d.]|$))/i;

export function coverMaterialSlots(material) {
  return (material?.textures.flat() ?? []).filter(t => surfaceSlot.test(t.name) || t.name === 'LightMap');
}

export function renderMapCover(primitives, textureForPath, { yaw = .65, pitch = .54, bounds } = {}) {
  const rgba = Buffer.alloc(width * height * 4);
  const depth = new Float32Array(width * height).fill(-Infinity);
  for (let y = 0; y < height; y++) {
    const gradient = y / height;
    for (let x = 0; x < width; x++) {
      const at = (y * width + x) * 4;
      rgba[at] = 63 + gradient * 91;
      rgba[at + 1] = 98 + gradient * 74;
      rgba[at + 2] = 133 + gradient * 56;
      rgba[at + 3] = 255;
    }
  }
  const sinYaw = Math.sin(yaw), cosYaw = Math.cos(yaw), sinPitch = Math.sin(pitch), cosPitch = Math.cos(pitch);
  const projected = [];
  const allX = [], allY = [], framedX = [], framedY = [];
  for (const p of primitives) {
    const material = p.material;
    if (!p.visible || !material || ![0, 1].includes(p.blend)) continue;
    const slots = coverMaterialSlots(material);
    const surfaces = slots.filter(t => surfaceSlot.test(t.name));
    if (surfaces.some(t => skyTexture.test(t.path)) || material.ps.some(n => /skybox|skydome/i.test(n))) continue;
    const texture = surfaces.map(t => textureForPath(t.path)).find(Boolean);
    const lightMap = slots.filter(t => t.name === 'LightMap').map(t => textureForPath(t.path)).find(Boolean);
    const vertices = [];
    for (let i = 0; i < p.vertices; i++) {
      const at = i * 52;
      const x = p.vb.readFloatLE(at), y = p.vb.readFloatLE(at + 4), z = p.vb.readFloatLE(at + 8);
      const forward = x * sinYaw + z * cosYaw;
      const across = x * cosYaw - z * sinYaw;
      const down = forward * sinPitch - y * cosPitch;
      vertices.push({ x: across, y: down, z: forward * cosPitch + y * sinPitch,
        u: half[p.vb.readUInt16LE(at + 36)], v: half[p.vb.readUInt16LE(at + 38)],
        lightU: half[p.vb.readUInt16LE(at + 40)], lightV: half[p.vb.readUInt16LE(at + 42)] });
      allX.push(across); allY.push(down);
      if (bounds && x >= bounds[0] && z >= bounds[1] && x <= bounds[2] && z <= bounds[3]) {
        framedX.push(across); framedY.push(down);
      }
    }
    projected.push({ p, vertices, texture, lightMap });
  }
  if (!projected.length) throw Error('No visible scene geometry for map cover');
  const frameX = framedX.length > 100 ? framedX : allX;
  const frameY = framedY.length > 100 ? framedY : allY;
  const minX = quantile(frameX, .025), maxX = quantile(frameX, .975);
  const minY = quantile(frameY, .025), maxY = quantile(frameY, .975);
  // Fill the card with the walkable scene. Clip outlying sky and terrain geometry.
  const zoom = Math.min(.94 * Math.max(width / (maxX - minX), height / (maxY - minY)),
    1.14 * Math.min(width / (maxX - minX), height / (maxY - minY)));
  const offsetX = width / 2 - (minX + maxX) / 2 * zoom;
  const offsetY = height / 2 - (minY + maxY) / 2 * zoom;
  for (const { p, vertices, texture, lightMap } of projected) {
    for (const v of vertices) {
      v.x = v.x * zoom + offsetX;
      v.y = v.y * zoom + offsetY;
      v.z *= zoom;
    }
    for (let face = 0; face < p.faces; face++) {
      const a = vertices[p.ib.readUInt32LE(face * 12)];
      const b = vertices[p.ib.readUInt32LE(face * 12 + 4)];
      const c = vertices[p.ib.readUInt32LE(face * 12 + 8)];
      if (!a || !b || !c) throw Error('Scene face references an absent vertex');
      const dx = b.x - a.x, dy = b.y - a.y, dz = b.z - a.z;
      const ex = c.x - a.x, ey = c.y - a.y, ez = c.z - a.z;
      const area = dx * ey - dy * ex;
      if (Math.abs(area) < .05) continue;
      const nx = dy * ez - dz * ey, ny = dz * ex - dx * ez;
      const light = .66 + .45 * Math.abs((nx * -.35 + ny * -.45 + area * .72) / Math.hypot(nx, ny, area));
      const left = Math.max(0, Math.ceil(Math.min(a.x, b.x, c.x)));
      const right = Math.min(width - 1, Math.floor(Math.max(a.x, b.x, c.x)));
      const top = Math.max(0, Math.ceil(Math.min(a.y, b.y, c.y)));
      const bottom = Math.min(height - 1, Math.floor(Math.max(a.y, b.y, c.y)));
      for (let y = top; y <= bottom; y++) {
        for (let x = left; x <= right; x++) {
          const u = ((x - a.x) * ey - (y - a.y) * ex) / area;
          const v = (dx * (y - a.y) - dy * (x - a.x)) / area;
          if (u < 0 || v < 0 || u + v > 1) continue;
          const z = a.z + u * dz + v * ez;
          const pixel = y * width + x;
          if (z <= depth[pixel]) continue;
          const at = texture ? sample(texture, a.u + u * (b.u - a.u) + v * (c.u - a.u), a.v + u * (b.v - a.v) + v * (c.v - a.v)) : 0;
          if (texture && p.blend === 1 && texture.data[at + 3] < 128) continue;
          depth[pixel] = z;
          const colors = texture?.data ?? [114, 125, 133];
          const lm = lightMap ? sample(lightMap,
            a.lightU + u * (b.lightU - a.lightU) + v * (c.lightU - a.lightU),
            a.lightV + u * (b.lightV - a.lightV) + v * (c.lightV - a.lightV)) : 0;
          for (let ch = 0; ch < 3; ch++) {
            const ambient = lightMap ? .6 + lightMap.data[lm + ch] / 384 : 1;
            rgba[pixel * 4 + ch] = Math.min(255, colors[at + ch] * light * ambient + 6);
          }
        }
      }
    }
  }
  if (depth.filter(z => Number.isFinite(z)).length < width * height / 5) throw Error('Scene is too small in map cover');
  return { width, height, rgba };
}
