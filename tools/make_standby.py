from PIL import Image, ImageDraw, ImageFilter, ImageFont
import os, math, random

W, H = 1920, 1080
random.seed(42)
base = Image.new("RGB", (W, H), (8, 12, 24))
px = base.load()
# deep vertical + radial gradient
for y in range(H):
    for x in range(W):
        t = y / H
        dx = (x - W * 0.5) / (W * 0.72)
        dy = (y - H * 0.42) / (H * 0.72)
        d = max(0.0, 1.0 - math.sqrt(dx * dx + dy * dy))
        r = int(7 + 10 * t + 10 * d)
        g = int(12 + 17 * t + 18 * d)
        b = int(28 + 35 * t + 34 * d)
        px[x, y] = (r, g, b)

# soft light streaks / grid
overlay = Image.new("RGBA", (W, H), (0, 0, 0, 0))
od = ImageDraw.Draw(overlay)
for i in range(-10, 24):
    x = i * 120 + 40
    od.line([(x, 0), (x - 360, H)], fill=(100, 150, 255, 12), width=1)
for i in range(14):
    y = 150 + i * 70
    od.line([(0, y), (W, y - 80)], fill=(100, 150, 255, 8), width=1)
# glow blobs
glow = Image.new("RGBA", (W, H), (0, 0, 0, 0))
gd = ImageDraw.Draw(glow)
for cx, cy, rad, col in [(1450, 250, 300, (40, 120, 255, 90)), (360, 870, 380, (90, 70, 230, 70)), (1180, 860, 250, (20, 180, 230, 45))]:
    gd.ellipse((cx - rad, cy - rad, cx + rad, cy + rad), fill=col)
glow = glow.filter(ImageFilter.GaussianBlur(180))
base = Image.alpha_composite(base.convert("RGBA"), glow).convert("RGB")
base = Image.alpha_composite(base.convert("RGBA"), overlay).convert("RGB")
d = ImageDraw.Draw(base)

# thin frame accent
accent = (96, 165, 250)
for x, y, w, h in [(0, 0, W, 6), (0, H - 6, W, 6)]:
    d.rectangle((x, y, x + w, y + h), fill=(22, 34, 56))
# small top-left brand mark
for i, col in enumerate([(64, 140, 255), (125, 211, 252), (167, 139, 250)]):
    d.rounded_rectangle((120 + i * 26, 96, 136 + i * 26, 112), radius=4, fill=col)
font_dir = r"C:\Windows\Fonts"
def font(name, size):
    for f in (name, "msyh.ttc", "segoeui.ttf", "arial.ttf"):
        p = os.path.join(font_dir, f)
        if os.path.exists(p):
            try: return ImageFont.truetype(p, size)
            except Exception: pass
    return ImageFont.load_default()
f_small = font("msyh.ttc", 32)
f_title = font("msyhbd.ttc", 112)
f_sub = font("msyh.ttc", 48)
f_tag = font("segoeuisl.ttf", 34)
d.text((120, 140), "USB CAPTURE  /  STANDBY", font=f_tag, fill=(120, 158, 215))
d.text((116, 372), "USB3 Video", font=f_title, fill=(242, 247, 255))
d.text((122, 548), "等待采集卡信号输入", font=f_sub, fill=(203, 219, 242))
# decorative line + dots
d.rounded_rectangle((122, 646, 560, 652), radius=3, fill=accent)
for i in range(3):
    cx = 142 + i * 38
    d.ellipse((cx - 7, 700 - 7, cx + 7, 700 + 7), fill=(104, 150, 220) if i == 0 else (48, 70, 108))
# monitor pictogram outline on right
x0, y0, x1, y1 = 1260, 300, 1770, 660
d.rounded_rectangle((x0, y0, x1, y1), radius=42, outline=(138, 176, 238), width=8)
d.rounded_rectangle((x0 + 28, y0 + 28, x1 - 28, y1 - 28), radius=24, fill=(13, 24, 46), outline=(47, 77, 128), width=3)
d.rounded_rectangle((1430, y1 + 42, 1600, y1 + 62), radius=10, fill=(138, 176, 238))
d.rounded_rectangle((1380, y1 + 62, 1650, y1 + 82), radius=10, fill=(138, 176, 238))
# inside monitor: animated-looking signal bars (static)
for i, h in enumerate([28, 56, 92, 62, 42, 74, 110, 48, 34]):
    bx = x0 + 100 + i * 48
    d.rounded_rectangle((bx, y1 - 110 - h // 2, bx + 20, y1 - 110 + h // 2), radius=8, fill=(82, 145, 245) if i % 3 else (125, 211, 252))
d.text((x0 + 150, y1 + 120), "NO SIGNAL  ·  WAITING FOR HDMI", font=f_tag, fill=(112, 142, 191))

out_dir = os.path.join(os.path.dirname(__file__), "..", "src", "Usb3Video.App", "Assets")
os.makedirs(out_dir, exist_ok=True)
out = os.path.join(out_dir, "standby_default.png")
base.save(out)
thumb = base.resize((480, 270), Image.Resampling.LANCZOS)
thumb.save(os.path.join(out_dir, "standby_default_thumb.png"))
print("saved", out, os.path.getsize(out))
