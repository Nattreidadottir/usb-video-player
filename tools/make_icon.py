from PIL import Image, ImageDraw
import os, math

size = 512
img = Image.new("RGBA", (size, size), (0, 0, 0, 0))
px = img.load()
# Rounded-square blue gradient background
radius = 112
for y in range(size):
    for x in range(size):
        # supersampled rounded rect mask
        dx = max(radius - x, 0, x - (size - 1 - radius))
        dy = max(radius - y, 0, y - (size - 1 - radius))
        if dx * dx + dy * dy <= radius * radius:
            t = y / (size - 1)
            s = x / (size - 1)
            r = int(34 + (14 - 34) * t + 8 * s)
            g = int(92 + (40 - 92) * t + 20 * s)
            b = int(246 + (166 - 246) * t)
            px[x, y] = (r, g, b, 255)

d = ImageDraw.Draw(img)
# Capture frame / monitor outline
fx0, fy0, fx1, fy1 = 92, 130, 420, 372
d.rounded_rectangle((fx0, fy0, fx1, fy1), radius=30, fill=(9, 20, 52, 92), outline=(255, 255, 255, 238), width=16)
# Play triangle
cx, cy = 262, 252
s = 64
d.polygon([(cx - s * 0.62, cy - s), (cx - s * 0.62, cy + s), (cx + s, cy)], fill=(255, 255, 255, 250))
# Small capture/card detail: bottom stand
d.rounded_rectangle((196, 397, 316, 419), radius=11, fill=(255, 255, 255, 235))
# subtle highlight
d.arc((56, 56, 456, 456), 196, 252, fill=(255, 255, 255, 55), width=10)

out_dir = os.path.join(os.path.dirname(__file__), "..", "src", "Usb3Video.App", "Assets")
os.makedirs(out_dir, exist_ok=True)
png_path = os.path.join(out_dir, "app-icon.png")
img.save(png_path)
sizes = [(16, 16), (20, 20), (24, 24), (32, 32), (40, 40), (48, 48), (64, 64), (128, 128), (256, 256)]
img.save(os.path.join(out_dir, "app.ico"), format="ICO", sizes=sizes)
print("saved", png_path, os.path.join(out_dir, "app.ico"))
