import fs from 'node:fs';
import path from 'node:path';
import zlib from 'node:zlib';
import { execFileSync } from 'node:child_process';
import { PdeArchive, decodeCache, sha256 } from './pde-format.mjs';
import { bake } from './build-ai-navigation.mjs';
import { collisionTriangles } from './scene-collision.mjs';

const [packagePath, stage, output = 'src/AvatarStar.Server.Game/Config/AiNavigation', filter] = process.argv.slice(2);
if (!stage) throw Error('Usage: node client-patches/build-native-navigation.mjs <AvatarStar.pde> <staging directory> [output directory] [LEVEL codes]');
const catalog = JSON.parse(fs.readFileSync('src/AvatarStar.Server.Game/Config/lobby_levels.json', 'utf8'));
const levels = [...new Set(catalog.levels.filter(level => !level.imported && level.gameType !== 9).map(level => level.name))];
const selected = filter ? new Set(filter.split(',')) : null;
const scriptDirectory = path.resolve(stage, 'scripts');
fs.mkdirSync(scriptDirectory, { recursive: true });
fs.mkdirSync(output, { recursive: true });
const archive = new PdeArchive(packagePath);
const entries = new Map(archive.entries().map(entry => [entry.path, entry]));
const decoder = path.resolve('tools/unpdec/Release/Lua/unluac.exe');
const graphs = new Map();
const report = [];
const failures = [];
const numbers = text => text.split(',').map(Number);
const retainedMaps = new Set(['LEVEL50', 'LEVEL51', 'LEVEL52', 'LEVEL53']);

function playableGraph(nodes, bounds) {
  // Collision includes the enclosing sky and scenery under the play area. Choose
  // a substantial connected floor near the playable height and map center.
  const [minX, minZ, maxX, maxZ] = bounds;
  const centerX = (minX + maxX) / 2;
  const centerZ = (minZ + maxZ) / 2;
  const visited = new Uint8Array(nodes.length);
  let best = [];
  let bestScore = 0;
  for (let index = 0; index < nodes.length; index++) {
    if (visited[index]) continue;
    const component = [index];
    visited[index] = 1;
    let weight = 0;
    for (const nodeId of component) {
      const node = nodes[nodeId];
      const centerDistance = Math.hypot((node[0] - centerX) / (maxX - minX), (node[2] - centerZ) / (maxZ - minZ));
      weight += Math.exp(-Math.abs(node[1]) / 12) / (1 + centerDistance);
      for (const edge of node.slice(3)) {
        if (visited[edge]) continue;
        component.push(edge);
        visited[edge] = 1;
      }
    }
    if (component.length < 100) continue;
    const score = weight / Math.sqrt(component.length);
    if (score > bestScore) {
      best = component;
      bestScore = score;
    }
  }
  const ids = new Map(best.map((node, index) => [node, index]));
  return best.map(node => [...nodes[node].slice(0, 3), ...nodes[node].slice(3).map(edge => ids.get(edge))]);
}

for (const level of levels) {
  if (selected && !selected.has(level)) continue;
  const filename = path.join(output, `${level}.json.gz`);
  if (!selected && retainedMaps.has(level)) continue;
  try {
    const script = entries.get(`mesh/scene/${level.toLowerCase()}/script.lua.cache`);
    if (!script) throw Error('Missing level script');
    const chunk = decodeCache(archive.data(script), false).subarray(8);
    const staged = path.join(scriptDirectory, level);
    fs.writeFileSync(staged + '.luac', chunk);
    execFileSync(decoder, [staged + '.luac']);
    const lua = fs.readFileSync(staged + '.lua', 'utf8');
    const collisions = [...new Set([...lua.matchAll(/^level:AddPhysx\("([^"]+)\.mesh"\)/gm)]
      .map(([, mesh]) => `mesh/scene/${mesh.toLowerCase()}.physx.cache`))];
    if (!collisions.length) throw Error('Level script has no scene collision reference');
    const mapInfo = lua.match(/^level:SetMapInfo\(([^)]+)\)/m)?.[1];
    if (!mapInfo) throw Error('Missing map bounds');
    const [x, z, width, length] = numbers(mapInfo);
    const bounds = [x - width / 2, z - length / 2, x + width / 2, z + length / 2];
    if (!bounds.every(Number.isFinite) || width <= 0 || length <= 0) throw Error('Invalid map bounds');
    const dead = [...lua.matchAll(/^level:AddDeadAABB\(Vector3\(([^)]+)\), Vector3\(([^)]+)\)\)/gm)]
      .map(([, min, max]) => [...numbers(min), ...numbers(max)]);
    const key = sha256(Buffer.from(JSON.stringify([collisions, bounds, dead])));
    let graph = graphs.get(key);
    if (!graph) {
      console.log(`Baking ${level}`);
      const triangles = collisions.flatMap(resource => {
        const entry = entries.get(resource);
        if (!entry) throw Error(`Missing scene collision ${resource}`);
        return collisionTriangles(archive.data(entry));
      });
      if (!triangles.length) throw Error('Empty scene collision');
      const nodes = playableGraph(bake(triangles, dead, bounds), bounds);
      if (nodes.length < 30) throw Error(`Only ${nodes.length} reachable navigation points`);
      graph = {
        nodes: nodes.length,
        triangles: triangles.length,
        zip: zlib.gzipSync(JSON.stringify({ version: 1, cellSize: 1, nodes, triangles }), { level: 9 }),
      };
      graphs.set(key, graph);
    }
    fs.writeFileSync(filename, graph.zip);
    report.push({ level, nodes: graph.nodes, triangles: graph.triangles, collisions, bounds, deadVolumes: dead.length });
    console.log(`${level}: ${graph.nodes} points`);
  } catch (error) {
    failures.push({ level, error: error.message });
    console.error(`${level}: ${error.message}`);
  }
}
archive.close();
fs.writeFileSync(path.join(stage, 'native-navigation.json'), JSON.stringify({ generated: report, failures }, null, 2));
if (failures.length) process.exitCode = 1;
