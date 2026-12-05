import fs from 'node:fs';
import path from 'node:path';
import {execFileSync} from 'node:child_process';
import {PdeArchive, sha256} from './pde-format.mjs';
import {appendResources} from './pde-batch.mjs';
import {embedOriginal, prototypes} from './lua-chunk.mjs';
import {cacheHeader, cacheChecksum} from './cache-format.mjs';

const [game, assets, output, tools, originalPackDir] = process.argv.slice(2).map(arg => path.resolve(arg));
if (!tools) {
  throw Error('Usage: node client-patches/patch-custom-avatar-shop.mjs <game-directory> <converted-resources> <new-output> <Remake-Game/tools/Lua> [original-package-directory]');
}

const shopPath = 'scripts/lobby/shop/shop.lua';
const textPath = 'scripts/game_text.lua';
const main = 'AvatarStar.pde';
const locale = 'AvatarStar_zh_cn.pde';
const textId = 'id_custom_naxida_card';
const tabId = 'id_custom_avatar_shop_tab';
const selector = '9001';
fs.mkdirSync(output);

function readEntry(pack, resource) {
  const archive = new PdeArchive(path.join(originalPackDir ?? game, pack));
  try {
    const entry = archive.entries().find(item => item.type === 1 && item.path.toLowerCase() === resource);
    if (!entry) throw Error(`Missing ${resource} in ${pack}`);
    return archive.data(entry);
  } finally {
    archive.close();
  }
}

function compile(source, target) {
  const luac = path.join(tools, 'luac.exe');
  execFileSync(luac, ['-o', target, source]);
  execFileSync(luac, ['-p', target]);
  prototypes(fs.readFileSync(target));
}

// Insert a second entry in buy_st[5] at the original table constructor. Keep
// all original child prototypes, including Show, purchase and preview callbacks.
function addAvatarTab(original) {
  prototypes(original);
  const codeCountAt = 16 + original.readUInt32LE(12) + 12;
  const codeStart = codeCountAt + 4;
  const codeCount = original.readUInt32LE(codeCountAt);
  const constantsAt = codeStart + codeCount * 4;
  const constantCount = original.readUInt32LE(constantsAt);
  const uint = value => {
    const bytes = Buffer.alloc(4);
    bytes.writeUInt32LE(value);
    return bytes;
  };
  const luaString = value => {
    const bytes = Buffer.from(value + '\0', 'utf8');
    return Buffer.concat([uint(bytes.length), bytes]);
  };
  const constants = [];
  let constantsEnd = constantsAt + 4;
  for (let i = 0; i < constantCount; i++) {
    const type = original[constantsEnd++];
    let value;
    if (type === 4) {
      const length = original.readUInt32LE(constantsEnd);
      constantsEnd += 4;
      value = original.toString('utf8', constantsEnd, constantsEnd + length - 1);
      constantsEnd += length;
    } else if (type === 3) {
      constantsEnd += 8;
    } else if (type === 1) {
      constantsEnd++;
    } else if (type !== 0) {
      throw Error('Unsupported Shop Lua constant');
    }
    constants.push(value);
  }

  const code = Array.from({length: codeCount}, (_, i) => original.readUInt32LE(codeStart + 4 * i));
  // The in-game Lua 5.2-alpha layout is also defined by the local unluac OpcodeMap.
  const abc = (op, a, b, c) => (op | (a << 6) | (c << 14) | (b << 23)) >>> 0;
  // In this chunk format the LOADK operand is one-based.
  const loadk = (a, index) => (1 | (a << 6) | ((index + 1) << 14)) >>> 0;
  const newTable = (a, arrayHint) => abc(10, a, arrayHint, 0);
  const move = (a, b) => abc(0, a, b, 0);
  const call = (a, inputs, outputs) => abc(28, a, inputs, outputs);
  const setList = (a, count) => abc(34, a, count, 1);
  const normalSelector = constants.indexOf('1');
  const normalTab = constants.indexOf('button_common_Normal_Avatar_Card');
  if (normalSelector < 0 || normalTab < 0 || constants.includes(tabId)) throw Error('Unexpected Shop constants');
  const regularConstructor = [newTable(24, 1), newTable(25, 1), loadk(26, normalSelector), move(27, 0),
    loadk(28, normalTab), call(27, 2, 0), setList(25, 0), setList(24, 1), setList(19, 5)];
  const matches = code.flatMap((word, i) => word === regularConstructor[0] &&
    regularConstructor.every((value, j) => code[i + j] === value) ? [i] : []);
  if (matches.length !== 1) throw Error('Expected one original avatar subtab constructor');
  const [constructor] = matches;
  const insertAt = constructor + 7;
  const extra = [newTable(26, 1), loadk(27, constantCount), move(28, 0),
    loadk(29, constantCount + 1), call(28, 2, 0), setList(26, 0)];
  const relocate = pc => pc < insertAt ? pc : pc + extra.length;
  const jumpOps = new Set([22, 31, 32, 38]);
  for (let pc = 0; pc < code.length; pc++) {
    if (!jumpOps.has(code[pc] & 63)) continue;
    const target = pc + 1 + (code[pc] >>> 14) - 131071;
    if (target < 0 || target >= code.length || (pc < insertAt) !== (target < insertAt)) {
      throw Error('Unexpected jump involving the Shop table constructor');
    }
  }
  code[constructor] = newTable(24, 2);
  code[insertAt] = setList(24, 2);
  code.splice(insertAt, 0, ...extra);

  // Preserve the rest of the script verbatim, then update original source/debug
  // program counters to describe the insertion in the root prototype.
  const before = prototypes(original);
  const rootDebug = before.children.at(-1).end;
  const upvalueCount = original.readUInt32LE(rootDebug);
  const linesAt = rootDebug + 4 + 2 * upvalueCount;
  const lineCount = original.readUInt32LE(linesAt);
  if (lineCount !== codeCount) throw Error('Expected source lines for the original Shop chunk');
  const lineStart = linesAt + 4;
  const lines = original.subarray(lineStart, lineStart + 4 * lineCount);
  const insertedLines = Buffer.alloc(extra.length * 4);
  for (let i = 0; i < extra.length; i++) insertedLines.writeUInt32LE(lines.readUInt32LE(4 * (insertAt - 1)), 4 * i);
  const localsAt = lineStart + 4 * lineCount;
  const debugTail = Buffer.from(original.subarray(localsAt));
  const localCount = debugTail.readUInt32LE(0);
  let offset = 4;
  for (let i = 0; i < localCount; i++) {
    offset += 4 + debugTail.readUInt32LE(offset);
    debugTail.writeUInt32LE(relocate(debugTail.readUInt32LE(offset)), offset);
    debugTail.writeUInt32LE(relocate(debugTail.readUInt32LE(offset + 4)), offset + 4);
    offset += 8;
  }
  const patched = Buffer.concat([
    original.subarray(0, codeCountAt), uint(code.length), ...code.map(uint),
    uint(constantCount + 2), original.subarray(constantsAt + 4, constantsEnd),
    Buffer.from([4]), luaString(selector), Buffer.from([4]), luaString(tabId),
    original.subarray(constantsEnd, linesAt), uint(code.length),
    lines.subarray(0, insertAt * 4), insertedLines, lines.subarray(insertAt * 4), debugTail,
  ]);
  const after = prototypes(patched);
  if (after.children.length !== before.children.length || after.children.some((child, i) =>
    !patched.subarray(child.start, child.end).equals(original.subarray(before.children[i].start, before.children[i].end)))) {
    throw Error('Original Shop callback bytecode changed');
  }
  return patched;
}

const originalBytes = readEntry(main, shopPath);
const shopBinary = path.join(output, 'shop.luac');
fs.writeFileSync(shopBinary, addAvatarTab(originalBytes));
execFileSync(path.join(tools, 'luac.exe'), ['-p', shopBinary]);

const sourceBytes = readEntry(locale, textPath);
const textOverlay = path.join(output, 'game-text-overlay.lua');
const textBinary = path.join(output, 'game-text.luac');
fs.writeFileSync(textOverlay, `local function original() end
local function install()
  game:AddUTF8Text("${tabId}", "自研角色")
  game:AddUTF8Text("${textId}", "纳西妲")
end
install()
original()
`);
compile(textOverlay, textBinary);
fs.writeFileSync(textBinary, embedOriginal(fs.readFileSync(textBinary), sourceBytes));
execFileSync(path.join(tools, 'luac.exe'), ['-p', textBinary]);

const mainChanges = new Map([[shopPath, shopBinary]]);
const avatarPath = 'mesh/character/thirdperson/avatar';
const expectedAssets = [
  `${avatarPath}/head/hair/mesh_custom_naxida_body_lod0.mesh.cache`,
  `${avatarPath}/head/helmet/mesh_custom_naxida_head_lod0.mesh.cache`,
  ...[0, 3, 5, 6, 7].map(n => `${avatarPath}/head/helmet/tex_custom_naxida_${n}.dds.cache`),
  ...['c', 'm'].map(channel => `${avatarPath}/skin/tex_custom_naxida_hidden_skin_${channel}.dds.cache`),
];
for (const resource of expectedAssets) {
  const filename = path.join(assets, resource);
  const data = fs.readFileSync(filename);
  const {base} = cacheHeader(data);
  if (cacheChecksum(data, '/' + resource.slice(0, -6)) !== data.readUInt32LE(base + 4)) {
    throw Error(`Resource checksum mismatch for ${resource}`);
  }
  mainChanges.set(resource, filename);
}

const packages = {};
for (const [name, changes] of [[main, mainChanges], [locale, new Map([[textPath, textBinary]])]]) {
  const from = path.join(game, name);
  const base = path.join(originalPackDir ?? game, name);
  const target = path.join(output, name);
  fs.copyFileSync(base, target, fs.constants.COPYFILE_EXCL);
  packages[name] = {
    originalSha256: sha256(fs.readFileSync(from)),
    baseSha256: sha256(fs.readFileSync(path.join(originalPackDir ?? game, name))),
    ...appendResources(target, changes),
    sha256: sha256(fs.readFileSync(target)),
  };
}
fs.writeFileSync(path.join(output, 'pack-verification.json'), JSON.stringify(packages, null, 2) + '\n');
console.log(JSON.stringify(Object.fromEntries(Object.entries(packages).map(([name, pack]) =>
  [name, {files: pack.afterFiles, updated: pack.resources.length, bytes: pack.newSize}]))));
