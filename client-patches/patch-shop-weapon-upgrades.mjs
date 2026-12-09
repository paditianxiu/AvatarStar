import fs from 'node:fs';
import { luaStrings } from '../tools/localization/client-localization.mjs';

// Work on the exact original chunks checked by the installer. Only replace instruction
// ranges and append constants. Existing instructions, prototypes and UI resources stay intact.
const word = n => {
  const bytes = Buffer.alloc(4);
  bytes.writeUInt32LE(n);
  return bytes;
};
const abc = (op, a, b, c) => op + (a << 6) + (b << 23) + (c << 14);
const abx = (op, a, bx) => op + (a << 6) + (bx * 16384);
const jump = distance => abx(22, 0, 131071 + distance);
const getglobal = (register, key) => abx(5, register, key);
const setglobal = (register, key) => abx(7, register, key);
const getfield = (register, object, key) => abc(6, register, object, key + 255);
const ret = abc(30, 0, 1, 0);
const move = (target, source) => abc(0, target, source, 0);
const luaString = text => {
  const data = Buffer.from(text + '\0');
  return Buffer.concat([Buffer.of(4), word(data.length), data]);
};
const luaNumber = number => {
  const data = Buffer.alloc(9);
  data[0] = 3;
  data.writeDoubleLE(number, 1);
  return data;
};

export function editChunk(original, patches, { stripLineInfo = false } = {}) {
  luaStrings(original);
  let cursor = 12;
  const edits = [];
  const u32 = () => {
    const value = original.readUInt32LE(cursor);
    cursor += 4;
    return value;
  };
  const string = () => { const size = u32(); cursor += size; };
  const replace = (start, end, bytes) => edits.push({ start, end, bytes });

  function prototype(path) {
    string();
    const stackAt = cursor + 10;
    cursor += 12;
    const codeCountAt = cursor;
    const codeCount = u32();
    const codeAt = cursor;
    cursor += codeCount * 4;
    const constCountAt = cursor;
    const constCount = u32();
    const pending = [];
    for (let i = 0; i < constCount; i++) {
      const tag = original[cursor++];
      if (tag === 4) string();
      else if (tag === 3) cursor += 8;
      else if (tag === 1) cursor++;
    }
    const constEnd = cursor;
    const childCountAt = cursor;
    const childCount = u32();
    for (let i = 0; i < childCount; i++) prototype(`${path}/${i}`);
    const childEnd = cursor;
    const upvalueCount = u32();
    cursor += 2 * upvalueCount;
    const linesAt = cursor;
    const lineCount = u32();
    cursor += lineCount * 4;
    const omitLines = typeof stripLineInfo === 'function' ? stripLineInfo(path) : stripLineInfo;
    if (omitLines && lineCount > 0) replace(linesAt, cursor, word(0));
    const patch = patches[path];
    if (patch) {
      if (lineCount !== codeCount) throw new Error(`Unexpected debug lines in ${path}`);
      const code = Array.from({ length: codeCount }, (_, i) => original.readUInt32LE(codeAt + i * 4));
      const expect = (index, instruction) => {
        if (code[index] !== instruction) throw new Error(`Unexpected instruction ${path}:${index}`);
      };
      const set = (index, instruction) => { code[index] = instruction; };
      const constant = value => {
        pending.push(typeof value === 'number' ? luaNumber(value) : luaString(value));
        return constCount + pending.length;
      };
      const subprototypes = [];
      const appendPrototype = bytes => {
        subprototypes.push(bytes);
        return childCount + subprototypes.length - 1;
      };
      const { at = 0, added = [], stack = original[stackAt] } = patch({ code, expect, set, constant, appendPrototype });
      if (subprototypes.length > 0) {
        replace(childCountAt, childCountAt + 4, word(childCount + subprototypes.length));
        replace(childEnd, childEnd, Buffer.concat(subprototypes));
      }
      if (stack > original[stackAt]) replace(stackAt, stackAt + 1, Buffer.of(stack));
      // Preserve jump targets when inserting by default. A jump to the insertion point
      // runs the new instructions, which lets both paths through SetData add the new row.
      for (let pc = 0; pc < code.length; pc++) {
        const op = code[pc] & 63;
        if (![22, 31, 32].includes(op)) continue;
        const target = pc + 1 + (code[pc] >>> 14) - 131071;
        if (pc < at && target > at) code[pc] += added.length * 16384;
        if (pc >= at && target <= at) code[pc] -= added.length * 16384;
      }
      code.splice(at, 0, ...added);
      replace(codeCountAt, constCountAt, Buffer.concat([word(code.length), ...code.map(word)]));
      replace(constCountAt, constCountAt + 4, word(constCount + pending.length));
      replace(constEnd, constEnd, Buffer.concat(pending));
      if (!omitLines) {
        const lineAt = linesAt + 4 + at * 4;
        replace(linesAt, linesAt + 4, word(lineCount + added.length));
        replace(lineAt, lineAt, Buffer.concat(added.map(() => original.subarray(lineAt, lineAt + 4))));
      }
      const localCount = u32();
      for (let i = 0; i < localCount; i++) {
        string();
        for (let endpoint = 0; endpoint < 2; endpoint++) {
          const fieldAt = cursor;
          const pc = u32();
          if (pc >= at) replace(fieldAt, fieldAt + 4, word(pc + added.length));
        }
      }
    } else {
      const localCount = u32();
      for (let i = 0; i < localCount; i++) { string(); cursor += 8; }
    }
    const nameCount = u32();
    for (let i = 0; i < nameCount; i++) string();
  }

  prototype('root');
  if (cursor !== original.length) throw new Error('Unexpected Lua chunk size');
  let end = 0;
  const parts = [];
  for (const edit of edits.sort((a, b) => a.start - b.start || a.end - b.end)) {
    if (edit.start < end) throw new Error('Overlapping Lua edits');
    parts.push(original.subarray(end, edit.start), edit.bytes);
    end = edit.end;
  }
  const patched = Buffer.concat([...parts, original.subarray(end)]);
  luaStrings(patched);
  return patched;
}

export function patchShop(original) {
  const proxy = 'AvatarStarShopListRpc';
  const payload = fs.readFileSync(new URL('./shop-search.lua', import.meta.url), 'utf8');
  return editChunk(original, {
    root({ code, expect, constant }) {
      const at = code.length - 1;
      expect(at, ret);
      const rpc = constant('rpc');
      const loadin = constant('loadin');
      const module = constant('_M');
      const pcall = constant('pcall');
      const source = constant(payload);
      const name = constant('=shop-search');
      const rpcProxy = constant(proxy);
      // The engine compiles the small add-on with its own Lua VM. The original RPC
      // table is the fallback if the add-on is unavailable.
      return { at, stack: 81, added: [
        getglobal(73, rpc), setglobal(73, rpcProxy),
        getglobal(73, loadin), getglobal(74, module),
        abx(1, 75, source), abx(1, 76, name), abc(28, 73, 4, 2),
        abc(26, 73, 0, 0), jump(8),
        getglobal(74, pcall), move(75, 73),
        move(76, 16), move(77, 22), move(78, 29), move(79, 18), move(80, 23),
        abc(28, 74, 7, 1),
      ] };
    },
    'root/34'({ expect, set, constant }) {
      expect(102, getglobal(4, 32));
      set(102, getglobal(4, constant(proxy)));
      return {};
    },
    'root/41'({ expect, constant }) {
      expect(14, getglobal(2, 5));
      // Ignore any page events fired by updating the pager in response to search.
      return { added: [getglobal(2, constant('AvatarStarShopPaging')), abc(26, 2, 0, 0), jump(1), ret] };
    },
  });
}

export function patchTip(original) {
  return editChunk(original, {
    'root/111'({ expect, constant }) {
      expect(30, abc(4, 3, 0, 0));
      expect(31, abc(11, 3, 3, 263));
      const value = constant('upgradeEffect');
      const label = constant('upgradeLabel');
      const method = constant('SetPerformance');
      const white = constant('white');
      const group = constant(1);
      return { at: 30, stack: 9, added: [
        getfield(7, 0, value), abc(26, 7, 0, 0), jump(8),
        getfield(6, 0, label), abc(26, 6, 0, 0), jump(5),
        abc(4, 3, 0, 0), abc(11, 3, 3, method + 255),
        abx(1, 5, group), getglobal(8, white), abc(28, 3, 6, 1),
      ] };
    },
  });
}
