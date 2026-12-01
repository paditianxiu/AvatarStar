import fs from 'node:fs';
import path from 'node:path';
import { execFileSync } from 'node:child_process';
import { PdeArchive, decodeCache, luaStrings, sha256 } from './pde-format.mjs';
import { appendResources } from './pde-batch.mjs';
import { cacheChecksum, cacheHeader, encodeCache } from './cache-format.mjs';
import { embedOriginal, prototypes } from './lua-chunk.mjs';
import { readStaticMesh, avatarStarBlendMode } from './scene-mesh.mjs';
import { coverMaterialSlots, renderMapCover } from './render-map-cover.mjs';

const [mainPath, localePath, sourceRoot, importManifestPath, directory, previewOption] = process.argv.slice(2);
if (!directory) throw Error('Usage: node client-patches/patch-map-covers.mjs <main PDE> <zh_cn PDE> <Final Combat cache> <map import manifest> <build directory>');
const stage = path.resolve(directory);
for (const dir of ['art', 'covers', 'textures', 'renders']) fs.mkdirSync(path.join(stage, dir), { recursive: true });
const main = new PdeArchive(mainPath), locale = new PdeArchive(localePath);
const actorsPath = path.join(path.dirname(localePath), 'AvatarStar_actors.pde');
const actors = fs.existsSync(actorsPath) ? new PdeArchive(actorsPath) : null;
const mainEntries = new Map(main.entries().map(e => [e.path, e]));
const localeEntries = new Map(locale.entries().map(e => [e.path, e]));
const actorEntries = new Map((actors?.entries() ?? []).map(e => [e.path, e]));
const plans = [], rebuilds = new Map(), textures = new Map();
const prefix = 'ui/mapsandbg/previewmaps', importedCovers = 'ui/zh_cn/mapsandbg/mapsicon';
const area = 'scripts/lobby/createroom.lua';
function asset(name) {
  if (mainEntries.has(name)) return main.data(mainEntries.get(name));
  if (localeEntries.has(name)) return locale.data(localeEntries.get(name));
  if (actorEntries.has(name)) return actors.data(actorEntries.get(name));
  return null;
}
function register(key, name, kind, file) {
  plans.push({ key, name, kind, file });
  return `/${prefix}/roomcovers/${key}.tga`;
}
function published(key, name, cacheFile) {
  const bytes = fs.readFileSync(path.join(sourceRoot, cacheFile));
  fs.writeFileSync(path.join(stage, 'art', key + '.image'), decodeCache(bytes));
  return register(key, name, 'original', cacheFile);
}
function render(key, name, meshPath, converted, bounds) {
  const native = converted && asset(converted + '.cache');
  const bytes = native || fs.readFileSync(path.join(sourceRoot, meshPath + '.cache'));
  const mesh = readStaticMesh(decodeCache(bytes, false), native ? 10 : 8);
  for (const primitive of mesh.primitives) {
    if (!native) primitive.blend = avatarStarBlendMode(primitive.blend);
    if (!primitive.visible || ![0, 1].includes(primitive.blend)) continue;
    for (const item of coverMaterialSlots(primitive.material)) {
      if (textures.has(item.path)) continue;
      const name = item.path.replace(/^\//, '').toLowerCase() + '.cache';
      const file = path.join(sourceRoot, name);
      const content = native ? asset(name) : fs.existsSync(file) ? fs.readFileSync(file) : null;
      if (!content) continue;
      const tag = sha256(content).slice(0, 24);
      const raw = path.join(stage, 'textures', `${tag}.image`);
      if (!fs.existsSync(raw)) fs.writeFileSync(raw, decodeCache(content));
      textures.set(item.path, path.join(stage, 'textures', `${tag}.rgba`));
    }
  }
  rebuilds.set(key, { primitives: mesh.primitives, bounds });
  return register(key, name, 'scene', native ? converted : meshPath);
}
function prepareImages(mode) {
  execFileSync('py', ['-3.14', path.resolve('client-patches/prepare-map-cover-images.py'), stage, mode], { stdio: 'inherit' });
}

const mappings = new Map();
for (const level of [38, 39, 51, 52, 53, 10004, 10005, 10010]) {
  const key = 'level' + level;
  const artworkKey = level === 10010 ? 'level10002' : key.replace(/^level1000([45])$/, 'level100$1');
  const pic = `${prefix}/skinc_smallmap_${artworkKey}.tga`;
  if (!asset(pic + '.cache')) throw Error('Missing native cover: ' + key);
  const disabled = `${prefix}/skinc_smallmap_${artworkKey}_disabled.tga`;
  mappings.set(key, [`/${pic}`, asset(disabled + '.cache') ? `/${disabled}` : `/${pic}`]);
}
const nativeRenders = [
  [43, '威特利尔城堡', 'scene_ww01'], [44, '沉暮山谷', 'scene_ww02'],
  [46, '地图 46', 'level46', [-42, -35, 85, 65]],
  [47, '地图 47', 'level47', [-32, -30, 82, 62]],
  [48, '地图 48', 'level48', [-25, -32, 31, 31]],
  [49, '地图 49', 'sence_baopo25'], [50, '地图 50', 'scene_baopo24'],
  [10006, '地图 10006', 'scene_boss06'], [10007, '地图 10007', 'scene_boss07'],
  [10008, '地图 10008', 'scene_boss08'],
];
for (const [level, title, mesh, bounds] of nativeRenders) {
  const cover = render(`level${level}`, title, null, `mesh/scene/level${level}/${mesh}.mesh`, bounds);
  mappings.set(`level${level}`, [cover, cover]);
}
const manifest = JSON.parse(fs.readFileSync(importManifestPath, 'utf8'));
for (const map of manifest.maps) {
  const key = map.code.toLowerCase();
  const number = /^level(\d+)/.exec(map.sourceScene)?.[1];
  const original = `${importedCovers}/lb_battlefield_map_lv${number}_b.dds.cache`;
  const cover = fs.existsSync(path.join(sourceRoot, original)) && number !== '52'
    ? published(key, map.name, original)
    : render(key, map.name, `mesh/scene/${map.sourceScene}/scene.mesh`, map.mesh,
      key === 'level98' ? [-86, -76, 82, 54] : map.playableBounds);
  mappings.set(key, [cover, cover]);
}

// Every map advertised by the server must have either a native or repaired cover.
const catalog = JSON.parse(fs.readFileSync('src/AvatarStar.Server.Game/Config/lobby_levels.json', 'utf8'));
const icons = main.data(mainEntries.get('scripts/sys/iconsd.lua'));
const nativePreviewPaths = new Set(luaStrings(icons).map(v => v.text.toLowerCase()));
const catalogCovers = new Map();
for (const key of new Set(catalog.levels.map(l => l.name.toLowerCase()))) {
  const original = `/${prefix}/skinc_smallmap_${key}.tga`;
  const cover = mappings.get(key)?.[0] ?? original;
  if (!mappings.has(key) && !(nativePreviewPaths.has(cover) && asset(cover.slice(1) + '.cache')))
    throw Error('Catalog map is missing a cover: ' + key);
  catalogCovers.set(key, cover);
}
fs.writeFileSync(path.join(stage, 'plans.json'), JSON.stringify(plans, null, 2));
prepareImages('textures');
const images = new Map();
function getTexture(name) {
  const filename = textures.get(name);
  if (!filename || !fs.existsSync(filename)) return null;
  if (!images.has(filename)) {
    const bytes = fs.readFileSync(filename);
    images.set(filename, { width: bytes.readUInt32LE(0), height: bytes.readUInt32LE(4), data: bytes.subarray(8) });
  }
  return images.get(filename);
}
for (const [key, { primitives, bounds }] of rebuilds) {
  const yaw = ['level48', 'level49', 'level50', 'level98', 'level104'].includes(key) ? -.8 : .65;
  const pitch = ['level46', 'level47', 'level48', 'level89', 'level98', 'level104'].includes(key) ? .34 : .54;
  const { width, height, rgba } = renderMapCover(primitives, getTexture, { yaw, pitch, bounds });
  const header = Buffer.alloc(8);
  header.writeUInt32LE(width, 0);
  header.writeUInt32LE(height, 4);
  fs.writeFileSync(path.join(stage, 'renders', key + '.rgba'), Buffer.concat([header, rgba]));
}
prepareImages('covers');
if (previewOption === '--preview') {
  main.close();
  locale.close();
  actors?.close();
  process.exit(0);
}

const resources = new Map();
const template = asset(`${prefix}/skinc_smallmap_level1.tga.cache`);
const textureType = decodeCache(template, false).readUInt32LE(0);
for (const plan of plans) {
  const compiledTexture = path.join(stage, 'covers', plan.key + '.tga');
  const tga = fs.readFileSync(compiledTexture);
  const target = mappings.get(plan.key)[0];
  const header = Buffer.alloc(8);
  header.writeUInt32LE(textureType, 0);
  header.writeUInt32LE(tga.length, 4);
  const cache = encodeCache(Buffer.concat([header, tga]), template, target);
  if (cache.readUInt32LE(cacheHeader(cache).base + 4) !== cacheChecksum(cache, target)) throw Error('Wrong cache checksum: ' + target);
  const output = compiledTexture + '.cache';
  fs.writeFileSync(output, cache);
  resources.set(target.slice(1) + '.cache', output);
}
const coverMappings = [...mappings].map(([key, [enabled]]) => `    ${key} = "${enabled}",`).join('\n');
const iconScript = `local function original() end
local function install()
  local paths = {
${coverMappings}
  }
  Icons.RoomPreviewMaps = setmetatable({}, {
    __index = function(covers, key)
      local path = paths[key]
      if path then
        local image = Gui.Image(path, Vector4(0, 0, 0, 0))
        if image then
          rawset(covers, key, image)
          return image
        end
      end
      return Icons.PreviewMaps[key]
    end,
  })
end
original()
install()
`;
function compileScript(name, source) {
  const scriptPath = path.join(stage, `${name}.lua`);
  const chunkPath = scriptPath + 'c';
  fs.writeFileSync(scriptPath, source);
  execFileSync(path.resolve('tools/unpdec/Release/Lua/luac.exe'), ['-o', chunkPath, scriptPath]);
  return fs.readFileSync(chunkPath);
}
function saveScript(name, bytes) {
  luaStrings(bytes);
  const file = path.join(stage, name.replaceAll('/', '_') + 'c');
  fs.writeFileSync(file, bytes);
  resources.set(name, file);
}
const iconsPath = 'scripts/sys/iconsd.lua';
const iconStrings = luaStrings(icons);
let originalIcons = icons;
if (iconStrings.some(s => s.text === 'RoomPreviewMaps')) {
  const embedded = prototypes(icons).children[0];
  originalIcons = Buffer.concat([icons.subarray(0, 12), icons.subarray(embedded.start, embedded.end)]);
}
saveScript(iconsPath, embedOriginal(compileScript('room-cover-icons', iconScript), originalIcons));

// The room list and the created room both call PlayGame.UpdateRoomInfoPanel.
// Redirect only the preview reads. Keep the existing map ID, room fields and AI hooks.
function useRoomPreviews(bytes, script, expectedReads) {
  const strings = luaStrings(bytes);
  const reads = strings.filter(s => s.kind === 'constant' && s.text === 'PreviewMaps');
  const patched = strings.filter(s => s.kind === 'constant' && s.text === 'RoomPreviewMaps');
  if (!reads.length && patched.length === expectedReads) return bytes;
  if (reads.length !== expectedReads || patched.length) throw Error('Unexpected room preview references in ' + script);
  const name = Buffer.from('RoomPreviewMaps\0');
  const length = Buffer.alloc(4);
  length.writeUInt32LE(name.length);
  const parts = [];
  let offset = 0;
  for (const read of reads) {
    parts.push(bytes.subarray(offset, read.offset), length, name);
    offset = read.end;
  }
  return Buffer.concat([...parts, bytes.subarray(offset)]);
}
const roomScript = main.data(mainEntries.get(area));
if (luaStrings(roomScript).some(s => s.text === 'roomCoverPaths')) {
  // Replace the earlier standalone card callback when updating a previously patched client.
  const source = `local function setup_ui_map_picture(ib, row, col, map_key)
  local pic = ib:GetDisplayPicture(row, col)
  pic.Text = map_key
  pic.ForeGroundImage = Icons.RoomPreviewMaps[string.lower(pic.Text)]
  pic.BeStatic = string.len(pic.Text) == 0
  function pic.EventClick(sender, e)
    what_map_name_select = pic.Text
    print(what_map_name_select)
    ib:AllPictureHL(false)
    pic.Highlighted = true
  end
end
return setup_ui_map_picture
`;
  const callbackChunk = compileScript('room-cover-card', source);
  const callback = prototypes(callbackChunk).children[0];
  const marker = luaStrings(roomScript).find(s => s.kind === 'constant' && s.text === 'roomCoverPaths');
  const target = prototypes(roomScript).children.find(p => marker.offset >= p.start && marker.end <= p.end);
  if (!target || target.upvalueCount || callback.upvalueCount) throw Error('Unexpected map-card callback in ' + area);
  saveScript(area, Buffer.concat([roomScript.subarray(0, target.start), callbackChunk.subarray(callback.start, callback.end), roomScript.subarray(target.end)]));
} else {
  saveScript(area, useRoomPreviews(roomScript, area, 1));
}
for (const name of ['scripts/lobby/playgame.lua', 'scripts/lobby/battlegameroom.lua']) {
  saveScript(name, useRoomPreviews(main.data(mainEntries.get(name)), name, 1));
}
main.close();
locale.close();
actors?.close();
const candidate = path.join(stage, 'AvatarStar.pde');
fs.copyFileSync(mainPath, candidate, fs.constants.COPYFILE_EXCL);
const report = appendResources(candidate, resources);
fs.writeFileSync(path.join(stage, 'verification.json'), JSON.stringify({ ...report, covers: [...mappings], catalogCovers: [...catalogCovers], plans }, null, 2));
console.log(JSON.stringify({ catalogMaps: catalogCovers.size, mapCovers: mappings.size, recovered: mappings.size - plans.length, original: plans.filter(x => x.kind === 'original').length,
  rendered: rebuilds.size, bytes: report.newSize, resources: report.resources.length }, null, 2));

