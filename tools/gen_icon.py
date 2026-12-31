#!/usr/bin/env python3
"""opmibar 图标生成器（纯标准库，无需 Pillow）。
黑底 + 黄色双波浪曲线，延续原版小米家庭音响 App 图标的造型。
输出：512/256/128/64/48/32/24/16 PNG 与多尺寸 ICO。
"""
import math, os, struct, zlib

S = 512
R = 112.0  # 圆角半径

# 设计空间中的曲线（三次贝塞尔），与 opmibar.svg 保持一致
MAIN = [
    ((-30, 300), (95, 150), (210, 95), (300, 170)),
    ((300, 170), (365, 225), (392, 320), (470, 350)),
    ((470, 350), (510, 366), (540, 360), (560, 345)),
]
SUB = [
    ((-30, 375), (100, 380), (190, 300), (300, 285)),
    ((300, 285), (405, 270), (455, 330), (560, 330)),
]
DOTS = [(96, 180), (210, 132), (300, 170), (398, 312), (470, 350)]

def bezier(p0, p1, p2, p3, n=48):
    pts = []
    for i in range(n + 1):
        t = i / n
        u = 1 - t
        x = u*u*u*p0[0] + 3*u*u*t*p1[0] + 3*u*t*t*p2[0] + t*t*t*p3[0]
        y = u*u*u*p0[1] + 3*u*u*t*p1[1] + 3*u*t*t*p2[1] + t*t*t*p3[1]
        pts.append((x, y))
    return pts

def polyline(segments):
    pts = []
    for seg in segments:
        p = bezier(*seg)
        if pts and math.hypot(pts[-1][0] - p[0][0], pts[-1][1] - p[0][1]) < 1e-6:
            p = p[1:]
        pts.extend(p)
    return pts

def dist_field(points):
    """到折线的最小距离（逐像素；只更新线段包围盒）"""
    W = S
    inf = 1e9
    d = [inf] * (W * W)
    for (x1, y1), (x2, y2) in zip(points, points[1:]):
        dx, dy = x2 - x1, y2 - y1
        L2 = dx*dx + dy*dy
        pad = 70
        xa = max(0, int(min(x1, x2) - pad)); xb = min(W - 1, int(max(x1, x2) + pad))
        ya = max(0, int(min(y1, y2) - pad)); yb = min(W - 1, int(max(y1, y2) + pad))
        for y in range(ya, yb + 1):
            py = y + 0.5
            row = y * W
            for x in range(xa, xb + 1):
                px = x + 0.5
                t = 0.0 if L2 == 0 else max(0.0, min(1.0, ((px - x1)*dx + (py - y1)*dy) / L2))
                cx, cy = x1 + t*dx, y1 + t*dy
                dd = (px - cx)**2 + (py - cy)**2
                i = row + x
                if dd < d[i]:
                    d[i] = dd
    return [math.sqrt(v) if v < 1e8 else 1e9 for v in d]

def clamp(v, a=0.0, b=1.0):
    return a if v < a else b if v > b else v

def lerp(a, b, t):
    return a + (b - a) * t

def mix(c1, c2, t):
    return tuple(lerp(c1[i], c2[i], t) for i in range(3))

def render():
    W = S
    main = dist_field(polyline(MAIN))
    sub = dist_field(polyline(SUB))
    px = [0.0] * (W * W * 4)  # RGBA float 0..1
    for y in range(W):
        py = y + 0.5
        for x in range(W):
            pxc = x + 0.5
            i = y * W + x
            # 圆角矩形 SDF
            qx = abs(pxc - 255.5) - (256 - R)
            qy = abs(py - 255.5) - (256 - R)
            sd = math.hypot(max(qx, 0), max(qy, 0)) + min(max(qx, qy), 0) - R
            cov = clamp(0.5 - sd)
            if cov <= 0:
                continue
            # 背景：黑到深灰竖向渐变
            t = y / (W - 1)
            col = (lerp(20, 7, t) / 255, lerp(21, 8, t) / 255, lerp(26, 11, t) / 255)

            # 内描边（很淡的金色圆角边）
            edge = clamp(1 - abs(sd + 2.2) / 1.8) * 0.26
            col = mix(col, (1.0, 0.79, 0.24), edge)

            # 细副波浪
            cs = clamp(6.0 - sub[i]) * 0.58
            if cs > 0:
                col = mix(col, (1.0, 0.66, 0.22), cs)

            # 主曲线光晕
            dm = main[i]
            if dm < 80:
                g = math.exp(-(dm / 26.0) ** 2) * 0.38
                col = mix(col, (1.0, 0.68, 0.18), g)

            # 主曲线本体（黄→金橙渐变）
            ms = clamp(18.0 - dm)
            if ms > 0:
                gx = x / (W - 1)
                mcol = mix((255 / 255, 226 / 255, 128 / 255), (255 / 255, 176 / 255, 32 / 255), gx)
                col = mix(col, mcol, ms)
                # 中央高光
                hi = clamp(4.6 - dm) * 0.5
                col = mix(col, (1.0, 0.965, 0.80), hi)

            # 5 个频段圆点
            for (dx0, dy0) in DOTS:
                dd = math.hypot(pxc - dx0, py - dy0)
                if dd < 34:
                    halo = clamp((34 - dd) / 12.0) * 0.16
                    col = mix(col, (1.0, 0.82, 0.30), halo)
                    core = clamp(11.0 - dd)
                    if core > 0:
                        col = mix(col, (1.0, 0.93, 0.62), core)

            o = i * 4
            px[o] = col[0]; px[o+1] = col[1]; px[o+2] = col[2]; px[o+3] = cov
    return px

def to_rgba8(px):
    return bytearray(int(clamp(v) * 255 + 0.5) for v in px)

def write_png(path, w, h, rgba):
    def chunk(tag, data):
        c = struct.pack(">I", len(data)) + tag + data
        return c + struct.pack(">I", zlib.crc32(tag + data) & 0xffffffff)
    raw = bytearray()
    stride = w * 4
    for y in range(h):
        raw.append(0)
        raw.extend(rgba[y * stride:(y + 1) * stride])
    png = b"\x89PNG\r\n\x1a\n"
    png += chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 6, 0, 0, 0))
    png += chunk(b"IDAT", zlib.compress(bytes(raw), 9))
    png += chunk(b"IEND", b"")
    open(path, "wb").write(png)

def resize(rgba, src, dst):
    """区域平均缩放（src→dst）"""
    out = bytearray(dst * dst * 4)
    scale = src / dst
    for oy in range(dst):
        y0 = oy * scale; y1 = (oy + 1) * scale
        sy0, sy1 = int(math.floor(y0)), min(src, int(math.ceil(y1)))
        for ox in range(dst):
            x0 = ox * scale; x1 = (ox + 1) * scale
            sx0, sx1 = int(math.floor(x0)), min(src, int(math.ceil(x1)))
            r = g = b = a = wsum = 0.0
            for sy in range(sy0, sy1):
                wy = min(sy + 1, y1) - max(sy, y0)
                row = sy * src * 4
                for sx in range(sx0, sx1):
                    wx = min(sx + 1, x1) - max(sx, x0)
                    wgt = wx * wy
                    p = row + sx * 4
                    pa = rgba[p + 3] / 255.0
                    r += rgba[p] * pa * wgt; g += rgba[p+1] * pa * wgt; b += rgba[p+2] * pa * wgt
                    a += pa * wgt; wsum += wgt
            o = (oy * dst + ox) * 4
            if a > 0:
                out[o] = int(clamp(r / a / 255.0) * 255 + 0.5)
                out[o+1] = int(clamp(g / a / 255.0) * 255 + 0.5)
                out[o+2] = int(clamp(b / a / 255.0) * 255 + 0.5)
            out[o+3] = int(clamp(a / wsum) * 255 + 0.5)
    return out

def ico_dib_entry(rgba, size):
    """32bpp DIB（含 AND mask），兼容性最好"""
    hdr = struct.pack("<IiiHHIIiiII", 40, size, size * 2, 1, 32, 0, size * size * 4, 0, 0, 0, 0)
    rows = []
    for y in range(size - 1, -1, -1):
        row = bytearray()
        for x in range(size):
            p = (y * size + x) * 4
            row += bytes((rgba[p + 2], rgba[p + 1], rgba[p], rgba[p + 3]))
        rows.append(bytes(row))
    mask_stride = ((size + 31) // 32) * 4
    mask = bytes(mask_stride * size)
    return hdr + b"".join(rows) + mask

def write_ico(path, images):
    # images: list of (size, kind, data)  kind: 'dib' | 'png'
    n = len(images)
    header = struct.pack("<HHH", 0, 1, n)
    offset = 6 + 16 * n
    entries = b""; blobs = b""
    for size, kind, data in images:
        w = 0 if size >= 256 else size
        entries += struct.pack("<BBBBHHII", w, w, 0, 0, 1, 32, len(data), offset)
        blobs += data
        offset += len(data)
    open(path, "wb").write(header + entries + blobs)

def main():
    root = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "icons")
    os.makedirs(root, exist_ok=True)
    px = render()
    rgba = to_rgba8(px)
    write_png(os.path.join(root, "opmibar-512.png"), S, S, rgba)
    cache = {512: rgba}
    sizes = [256, 192, 144, 128, 96, 72, 64, 48, 32, 24, 16]
    for s in sizes:
        small = resize(rgba, S, s)
        cache[s] = small
        write_png(os.path.join(root, f"opmibar-{s}.png"), s, s, small)
    entries = []
    for s in [16, 24, 32, 48, 64, 128]:
        entries.append((s, "dib", ico_dib_entry(cache[s], s)))
    entries.append((256, "png", open(os.path.join(root, "opmibar-256.png"), "rb").read()))
    write_ico(os.path.join(root, "opmibar.ico"), entries)
    print("icons written to", os.path.abspath(root))

if __name__ == "__main__":
    main()
