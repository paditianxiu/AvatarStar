from pathlib import Path
from PIL import Image, ImageDraw, ImageFont, ImageOps
import struct
import sys

stage = Path(sys.argv[1])
mode = sys.argv[2]
if mode == 'textures':
    for file in (stage / 'textures').glob('*.image'):
        decoded = file.with_suffix('.rgba')
        if decoded.exists():
            continue
        try:
            with Image.open(file) as image:
                image = image.convert('RGBA')
                image.thumbnail((512, 512), Image.Resampling.LANCZOS)
                decoded.write_bytes(struct.pack('<II', *image.size) + image.tobytes())
        except (OSError, ValueError, NotImplementedError):
            # A few scenery materials use cubemaps or formats the cover renderer cannot sample.
            continue
else:
    import json
    plans = json.loads((stage / 'plans.json').read_text(encoding='utf-8'))
    cover_dir = stage / 'covers'
    cover_dir.mkdir(exist_ok=True)
    font = ImageFont.truetype('C:/Windows/Fonts/msyhbd.ttc', 19)
    border = Image.new('RGB', (8 * 170, ((len(plans) + 7) // 8) * 111), '#382d28')
    sheet = ImageDraw.Draw(border)
    for idx, plan in enumerate(plans):
        key, kind, name = plan['key'], plan['kind'], plan['name']
        source = stage / 'art' / f'{key}.image'
        if kind == 'scene':
            pixels = (stage / 'renders' / f'{key}.rgba').read_bytes()
            image = Image.frombytes('RGBA', struct.unpack_from('<II', pixels), pixels[8:])
        else:
            with Image.open(source) as file:
                image = file.convert('RGBA')
        image = ImageOps.fit(image, (306, 172), method=Image.Resampling.LANCZOS)
        if kind == 'scene':
            draw = ImageDraw.Draw(image, 'RGBA')
            for y in range(132, 172):
                draw.line((0, y, 306, y), fill=(12, 20, 26, int((y - 132) / 40 * 206)))
            draw.text((295, 164), name, font=font, anchor='rb', fill='white', stroke_width=2, stroke_fill='#253340')
        # Match existing lobby art: uncompressed 32-bit TGA with alpha.
        image.save(cover_dir / f'{key}.tga')
        thumb = image.resize((166, 94), Image.Resampling.LANCZOS)
        x, y = (idx % 8) * 170, (idx // 8) * 111
        border.paste(thumb, (x, y), thumb)
        sheet.text((x + 4, y + 94), key, fill='white')
    border.save(stage / 'map-covers-preview.png')
