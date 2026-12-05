import json, struct, sys
from pathlib import Path
from collections import Counter

source, output = map(Path, sys.argv[1:])
data = source.read_bytes()
p = 0

def get(fmt):
    global p
    fmt = '<' + fmt
    value = struct.unpack_from(fmt, data, p)
    p += struct.calcsize(fmt)
    return value[0] if len(value) == 1 else value

def skip(count):
    global p
    p += count

def text():
    start = p + 4
    length = get('i')
    skip(length)
    return data[start:p].decode(encoding)

assert get('4s') == b'PMX '
version = get('f')
n = get('B')
enc, extra, vi, ti, mi, bi, _, _ = get('8B')
skip(n - 8)
encoding = ['utf-16-le', 'utf-8'][enc]
unsigned = {1:'B', 2:'H', 4:'I'}
signed = {1:'b', 2:'h', 4:'i'}
meta = [text() for _ in range(4)]
verts, weight_types = [], Counter()
for _ in range(get('i')):
    pos, normal, uv = get('3f'), get('3f'), get('2f')
    skip(extra * 16)
    mode = get('B')
    weight_types[mode] += 1
    count = [1, 2, 4, 2, 4][mode]
    ids = [get(signed[bi]) for _ in range(count)]
    if count == 1:
        weights = [1]
    elif count == 2:
        weight = get('f')
        weights = [weight, 1 - weight]
    else:
        weights = get('4f')
    if mode == 3:
        skip(36)
    skip(4)
    verts.append([pos, normal, uv, [[i, w] for i, w in zip(ids, weights) if w > 1e-7]])
faces = [get(unsigned[vi]) for _ in range(get('i'))]
textures = [text() for _ in range(get('i'))]
materials = []
for _ in range(get('i')):
    name, _english = text(), text()
    rgba = get('4f')
    skip(28)
    flags = get('B')
    skip(20)
    texture, sphere, sphere_mode, toon_mode = get(signed[ti]), get(signed[ti]), get('B'), get('B')
    skip(ti if toon_mode == 0 else 1)
    text()
    materials.append(dict(name=name, texture=texture, rgba=rgba, flags=flags, sphere=sphere, sphere_mode=sphere_mode, indices=get('i')))
bones = []
for _ in range(get('i')):
    name, english, pos, parent = text(), text(), get('3f'), get(signed[bi])
    skip(4)
    flags = get('H')
    skip(bi if flags & 1 else 12)
    inherit = None
    if flags & 0x300:
        inherit = get(signed[bi])
        skip(4)
    if flags & 0x400:
        skip(12)
    if flags & 0x800:
        skip(24)
    if flags & 0x2000:
        skip(4)
    if flags & 0x20:
        skip(bi + 8)
        for _ in range(get('i')):
            skip(bi)
            if get('B'):
                skip(24)
    bones.append(dict(name=name, english=english, pos=pos, parent=parent, inherit=inherit))
assert sum(m['indices'] for m in materials) == len(faces)
assert all(0 <= i < len(verts) for i in faces)
used = Counter(i for v in verts for i, w in v[3])
assert all(0 <= i < len(bones) for i in used)
output.mkdir(parents=True, exist_ok=True)
(output / 'parsed-model.json').write_text(json.dumps(dict(verts=verts, faces=faces, materials=materials, bones=bones, textures=textures, meta=meta), ensure_ascii=False, separators=(',', ':')), encoding='utf-8')
print('vertices', len(verts), 'triangles', len(faces)//3, 'bones', len(bones))

