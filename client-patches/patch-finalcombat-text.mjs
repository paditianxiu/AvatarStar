import fs from 'node:fs';
import path from 'node:path';
import {spawnSync} from 'node:child_process';
import {PdeArchive, luaStrings, sha256} from './pde-format.mjs';
import {embedOriginal} from './lua-chunk.mjs';
import {appendResources} from './pde-batch.mjs';

const [game, output, cleanLocale] = process.argv.slice(2);
if (!game || !output) throw Error('Usage: patch-finalcombat-text.mjs <game-directory> <new-output> [clean-language-pack]');
const server = 'src/AvatarStar.Server.Game';
const resource = 'scripts/game_text.lua';
const locale = 'AvatarStar_zh_cn.pde';
const readJson = file => JSON.parse(fs.readFileSync(path.join(server, file), 'utf8').replace(/^\uFEFF/, ''));
const dictionary = readJson('Config/game_text_id_to_text.json');
const categories = readJson('Resources/shop_config.json').shop.categories;
const cards = readJson('Resources/avatar_cards.json').cards;
const levels = readJson('Config/lobby_levels.json').levels;
const importedMaps = readJson('Config/finalcombat_maps.json').maps;
const localePath = cleanLocale ?? path.join(game, locale);
function loadText(archivePath) {
  const archive = new PdeArchive(archivePath);
  try {
    return archive.data(archive.entries().find(entry => entry.type === 1 && entry.path === resource));
  } finally {
    archive.close();
  }
}
const original = loadText(localePath);
const keys = chunk => luaStrings(chunk).filter(value => value.kind === 'constant').map(value => value.text);
const localized = new Set([...keys(original), ...keys(loadText(path.join(game, 'AvatarStar.pde')))]);
if (localized.has('id_fca_butcher_0_darkmetal02')) throw Error('Use a locale archive before this patch as input');

const costumeFamilies = {
  baroque: '巴洛克', body: '经典', butcher: '经典机枪手', celestial: '天神',
  classics: '经典', darkmetal: '暗黑金属', devilgirl: '恶魔少女', egao: '趣味战甲',
  engineer: '工程专家', fashion: '时尚潮装', fca: '战队制服', firebat: '经典火焰兵',
  fireman: '经典火箭兵', gangdom: '帮派风范', kingboxing: '拳王', korea: '韩式潮装',
  leader: '经典突击兵', musician: '音乐家', newyear: '新年', nurseli: '李护士',
  nurseluo: '罗护士', nursezhang: '张护士', officelady: '经典狙击手', pilot: '飞行员',
  pirate: '海盗', policewoman: '女警', racer: '赛车手', riot: '防暴队员', seal: '海豹突击队',
  starburst: '星爆战甲', steampunk: '蒸汽朋克', superman: '超能战士', vampire: '吸血鬼',
};
const costumeVariants = {a: '甲款', b: '乙款', s: '特别版', g: '金装版', f: '改装版'};
const occupations = {leader: '突击兵', officelady: '狙击手', butcher: '机枪手', fireman: '火箭兵',
  firebat: '火焰兵', nurse: '护士', engineer: '工程兵'};
function costumeName(key) {
  const match = /^id_fca_([a-z]+)_([01])_([a-z]+)_?(\d*)(?:_([a-z]))?$/.exec(key);
  if (!match) throw Error('Unknown costume code ' + key);
  const [, occupation, team, family, number, variant] = match;
  if (!occupations[occupation] || !costumeFamilies[family] || (variant && !costumeVariants[variant])) {
    throw Error('Missing Chinese costume label ' + key);
  }
  return `${occupations[occupation]}·${costumeFamilies[family]}${number}${costumeVariants[variant] ?? ''}（${team === '0' ? '红' : '蓝'}）`;
}

const categoryLabels = {
  Equip_stick_sh: '棍棒', Equip_smg: '冲锋枪', Equip_wing_indie: '翅膀', Equip_knives: '近战武器',
  Equip_shield: '盾牌', Equip_bow: '弓', Equip_badge: '徽章', Equip_rpg: '火箭发射器',
  Equip_machinegun: '机枪', Equip_knives_sh: '近战武器', Equip_sniperrifle: '狙击枪',
  Equip_grenadelauncher: '榴弹发射器', Equip_crossbow: '弩', Equip_sprayer: '喷射器',
  Equip_shotgun: '霰弹枪', Equip_pistol: '手枪', Equip_grenade: '手榴弹', Item_baoxiang: '宝箱',
  Item_gesture: '表情动作', Item_pet_food: '宠物饲料', Item_loudspeaker: '喇叭',
  Item_blueprint: '图纸', Item_libao: '礼包', Item_intensify_luck: '强化道具',
  Item_instrument_life: '乐器道具', Item_piece: '装备碎片', Item_first_aid_kit_pet: '急救用品',
  Item_yaoshi: '钥匙',
};
const itemNames = {
  intensify_lock: '强化锁', intensify_luck: '强化幸运符', intensify_notch: '强化开槽券',
  intensify_release: '强化解除券', intensify_translation: '强化转移券', intensify_unchain: '强化解锁券',
  leechdom_blood_serum: '血清', leechdom_cardiac: '强心剂', leechdom_first_aid_kit: '急救包',
  leechdom_first_aid_kit_pet: '宠物急救包', loudspeaker: '喇叭', loudspeaker_blue: '蓝色喇叭',
  loudspeaker_disabled: '停用喇叭', loudspeaker_gold: '金色喇叭', loudspeaker_green: '绿色喇叭',
  loudspeaker_purple: '紫色喇叭', loudspeaker_red: '红色喇叭',
};
const weaponNames = {airgun: '气枪', batons: '双短棍', bazookas: '火箭筒', captainhook: '船长铁钩',
  claspknife: '折叠刀', drum: '战鼓'};
const mapNames = {
  LEVEL50: '50号地图', id_datalist_Bridge_level51: '大桥',
  id_datalist_Island_Resort_level52: '海岛度假村', id_datalist_Star_Hall_level53: '星光大厅',
  ...Object.fromEntries(importedMaps.map(map => ['id_fc_' + map.code.toLowerCase(), map.name])),
};
const labels = new Map();
const genericItems = [];
const isTextId = key => typeof key === 'string' && /^(?:id_|ui_|tips?_|msgbox_)/i.test(key);
function add(key, value) {
  if (typeof value !== 'string' || !/[\p{Script=Han}]/u.test(value) || /[\p{Script=Thai}\u0000-\u001f]/u.test(value)) {
    throw Error('Missing or invalid Chinese text for ' + key);
  }
  if (labels.has(key) && labels.get(key) !== value) throw Error('Conflicting translation for ' + key);
  labels.set(key, value);
}
function addDescription(key) {
  if (isTextId(key) && !localized.has(key)) add(key, dictionary[key]);
}
for (const card of cards) {
  if (card.importedFrom === 'finalcombat') add(card.display, costumeName(card.display));
  else if (isTextId(card.display) && !localized.has(card.display)) add(card.display, dictionary[card.display]);
  addDescription(card.description);
}
for (const [category, {items}] of Object.entries(categories)) {
  for (const item of items) {
    const {display, description, resource: name, sid} = item;
    if (isTextId(display) && !localized.has(display) && !labels.has(display)) {
      let text = dictionary[display] ?? itemNames[name];
      if (item.importedFrom === 'finalcombat' && weaponNames[name.slice(4)]) {
        text = '大冲锋·' + weaponNames[name.slice(4)];
      }
      if (!text) {
        if (!categoryLabels[category]) throw Error('Missing shop category label ' + category);
        text = `${categoryLabels[category]} ${name.match(/(\d{1,5})(?:_indie)?$/)?.[1] ?? sid}`;
        genericItems.push(display);
      }
      add(display, text);
    }
    addDescription(description);
  }
}
for (const level of levels) {
  for (const key of [level.showName, level.description]) {
    if (mapNames[key]) add(key, mapNames[key]);
    else if (isTextId(key) && !localized.has(key)) add(key, dictionary[key]);
    else if (/^LEVEL\d+$/.test(key) && !localized.has(key)) add(key, `${key.slice(5)}号地图`);
  }
}

add('Samurai', '武士');

const out = path.resolve(output);
fs.mkdirSync(out, {recursive: false});
const lua = path.join(out, 'game_text_overlay.lua');
const compiled = path.join(out, 'game_text_overlay.luac');
const replacement = path.join(out, 'game_text.lua');
const compiler = path.resolve('tools/unpdec/Release/Lua/luac.exe');
const entries = [...labels].sort(([a], [b]) => a.localeCompare(b));
// Register the extension before the original script makes the final nil/nil call.
const assignments = entries.map(([key, value]) => `  game:AddUTF8Text(${JSON.stringify(key)}, ${JSON.stringify(value)})`);
fs.writeFileSync(lua, `local function original() end\nlocal function install()\n${assignments.join('\n')}\nend\ninstall()\noriginal()\n`);
function compile(args) {
  const result = spawnSync(compiler, args, {encoding: 'utf8'});
  if (result.error || result.status !== 0) throw result.error ?? Error(result.stderr);
}
compile(['-o', compiled, lua]);
const patched = embedOriginal(fs.readFileSync(compiled), original);
fs.writeFileSync(replacement, patched);
compile(['-p', replacement]);
const patchedStrings = new Set(keys(patched));
for (const [key, value] of entries) {
  if (!patchedStrings.has(key) || !patchedStrings.has(value)) throw Error('Missing compiled translation ' + key);
}
const outputArchive = path.join(out, locale);
fs.copyFileSync(localePath, outputArchive, fs.constants.COPYFILE_EXCL);
const archive = appendResources(outputArchive, new Map([[resource, replacement]]));
const report = {
  translations: entries.length,
  costumeCards: cards.filter(card => card.importedFrom === 'finalcombat').length,
  importedWeapons: Object.values(categories).flatMap(category => category.items).filter(item => item.importedFrom === 'finalcombat').length,
  importedMaps: importedMaps.length,
  genericItems,
  beforeSha256: sha256(fs.readFileSync(localePath)),
  afterSha256: sha256(fs.readFileSync(outputArchive)),
  archive,
  labels: Object.fromEntries(entries),
};
fs.writeFileSync(path.join(out, 'verification.json'), JSON.stringify(report, null, 2) + '\n');
console.log(JSON.stringify({translations:report.translations, costumes:report.costumeCards, weapons:report.importedWeapons, maps:report.importedMaps, genericItems:genericItems.length, bytes:archive.newSize}));
