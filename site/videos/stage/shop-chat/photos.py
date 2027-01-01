#!/usr/bin/env python3
# Draws the shop's three product pictures (tent.png, stove.png, headlamp.png)
# beside this file: flat drawings, no photo of a real product.
import pathlib
from PIL import Image, ImageDraw

HERE, S = pathlib.Path(__file__).parent, 3
def canvas(sky, ground):
    im = Image.new('RGB', (420 * S, 300 * S), sky); d = ImageDraw.Draw(im)
    d.rectangle([0, 225 * S, 420 * S, 300 * S], fill=ground)
    return im, d
def p(*xy): return [(x * S, y * S) for x, y in xy]
def box(a, b, c, e): return [a * S, b * S, c * S, e * S]
def save(im, name): im.resize((420, 300), Image.LANCZOS).quantize(64).save(HERE / name, optimize=True)

im, d = canvas('#dbeafe', '#86a873')
d.polygon(p((40, 240), (210, 60), (380, 240)), fill='#ea7a2c')
d.polygon(p((210, 60), (290, 240), (380, 240)), fill='#c75f1a')
d.polygon(p((210, 60), (160, 240), (250, 240)), fill='#5b2c0d')
d.polygon(p((210, 60), (160, 240), (190, 240)), fill='#f6a36a')
d.line(p((40, 240), (15, 255)), fill='#444', width=3 * S); d.line(p((380, 240), (405, 255)), fill='#444', width=3 * S)
save(im, 'tent.png')

im, d = canvas('#e8eef3', '#b9a58a')
d.rounded_rectangle(box(155, 175, 265, 255), 16 * S, fill='#3f7f5f')
d.rectangle(box(195, 145, 225, 180), fill='#8b949e')
d.rectangle(box(135, 135, 285, 147), fill='#30363d')
for x in (150, 180, 210, 240, 270):
    d.polygon(p((x - 11, 135), (x, 98), (x + 11, 135)), fill='#3b82f6'); d.polygon(p((x - 5, 135), (x, 115), (x + 5, 135)), fill='#fbbf24')
d.rounded_rectangle(box(135, 40, 285, 95), 8 * S, fill='#9aa4b0'); d.line(p((285, 58), (345, 50)), fill='#30363d', width=9 * S)
save(im, 'stove.png')

im, d = canvas('#1f2a44', '#141c2f')
d.polygon(p((255, 130), (420, 40), (420, 235)), fill='#f7e08a')
d.arc(box(60, 70, 290, 250), 150, 385, fill='#d9485f', width=24 * S)
d.rounded_rectangle(box(190, 100, 268, 165), 14 * S, fill='#c9d1d9'); d.ellipse(box(238, 108, 278, 157), fill='#fff7cf')
save(im, 'headlamp.png')
