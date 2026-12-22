from PIL import Image, ImageDraw, ImageFont
import os, math

out = r"artifacts\media-fixtures"
os.makedirs(out, exist_ok=True)

def font(size):
    for f in ("msyhbd.ttc", "msyh.ttc", "arial.ttf"):
        p = os.path.join(r"C:\Windows\Fonts", f)
        if os.path.exists(p):
            try:
                return ImageFont.truetype(p, size)
            except Exception:
                pass
    return ImageFont.load_default()

# 4:3 static custom standby
W, H = 1440, 1080
img = Image.new("RGB", (W, H), (12, 54, 48))
d = ImageDraw.Draw(img)
for y in range(H):
    t = y / H
    d.line([(0, y), (W, y)], fill=(int(10 + 20 * t), int(70 - 25 * t), int(60 + 30 * t)))
d.rectangle((60, 60, W - 60, H - 60), outline=(120, 230, 190), width=4)
d.text((140, 260), "CUSTOM STANDBY", font=font(110), fill=(230, 255, 245))
d.text((145, 430), "自定义待机画面 · 4:3 静态图片", font=font(54), fill=(170, 235, 210))
d.ellipse((W - 480, H - 480, W - 160, H - 160), fill=(30, 120, 100), outline=(150, 240, 210), width=5)
d.text((130, H - 160), "PNG · 1440 × 1080", font=font(44), fill=(150, 220, 200))
img.save(os.path.join(out, "standby_custom_4x3.png"))

# animated GIF
frames = []
for i in range(12):
    im = Image.new("RGB", (640, 360), (15, 24, 44))
    dr = ImageDraw.Draw(im)
    a = i / 12 * 2 * math.pi
    cx = int(320 + 180 * math.cos(a))
    cy = int(180 + 100 * math.sin(a))
    dr.ellipse((cx - 55, cy - 55, cx + 55, cy + 55), fill=(70 + int(120 * (i / 11)), 160, 250))
    dr.text((24, 20), "GIF 动图 · 循环待机画面", font=font(28), fill=(210, 235, 255))
    dr.text((24, 310), f"frame {i + 1}/12", font=font(22), fill=(130, 180, 230))
    frames.append(im)
frames[0].save(os.path.join(out, "standby_custom_anim.gif"), save_all=True, append_images=frames[1:], duration=90, loop=0)
print("generated")
