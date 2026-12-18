"""Generate adaptive artwork from the official Galaxy Store icon in drawable-nodpi."""
from pathlib import Path
from PIL import Image

root = Path(__file__).resolve().parents[1]
folder = root / "src/Gheychi.App/Resources/drawable-nodpi"
icon = Image.open(folder / "samsung_messages_official.png").convert("RGBA")
size = 768
background = Image.new("RGBA", (size, size))
pixels = background.load()
for y in range(size):
    sy = min(max(y - 128, 0), 511)
    edge = next((x for x in range(512) if icon.getpixel((x, sy))[3] > 240), 256)
    color = icon.getpixel((min(edge + 5, 511), sy))
    for x in range(size):
        pixels[x, y] = (color[0], color[1], color[2], 255)
background.alpha_composite(icon, (128, 128))
background.save(folder / "samsung_messages_adaptive.png", optimize=True)
