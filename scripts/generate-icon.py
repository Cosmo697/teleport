"""Generate Teleport's multi-resolution Matte Graphite & Burnished Gold .ico file.

Uses pure Python stdlib (zero external packages). Stores <=48px frames as classic
32bpp DIB BMP-in-ICO for maximum Windows / Inno Setup compatibility and larger
frames (64, 128, 256) as crisp PNG-in-ICO.
"""
import math
import os
import struct
import zlib


def clamp(v: float, lo: float = 0.0, hi: float = 1.0) -> float:
    return lo if v < lo else (hi if v > hi else v)


def lerp(a: float, b: float, t: float) -> float:
    return a + (b - a) * t


def render_rgba(size: int) -> bytes:
    """Render supersampled (2x) anti-aliased Teleport portal emblem."""
    out = bytearray(size * size * 4)
    cx = (size - 1) / 2.0
    cy = (size - 1) / 2.0
    radius = size * 0.475
    sub = 2  # 2x2 supersampling

    for y in range(size):
        for x in range(size):
            sr = sg = sb = sa = 0.0
            for sy in range(sub):
                for sx in range(sub):
                    px = x + (sx + 0.5) / sub - 0.5
                    py = y + (sy + 0.5) / sub - 0.5
                    dx = px - cx
                    dy = py - cy
                    dist = math.sqrt(dx * dx + dy * dy) / radius

                    if dist > 1.02:
                        continue

                    edge_a = 1.0 if dist <= 0.96 else clamp((1.02 - dist) / 0.06)
                    # Matte graphite base (#16171A)
                    r, g, b = 22.0, 23.0, 26.0
                    # Subtle radial sheen
                    sheen = clamp(1.0 - dist * 0.7) * 8.0
                    r += sheen
                    g += sheen
                    b += sheen + 2.0

                    # Brushed graphite outer rim
                    if 0.86 <= dist <= 0.965:
                        rim_t = 1.0 - abs(dist - 0.915) / 0.055
                        rim_t = clamp(rim_t)
                        r = lerp(r, 74.0, rim_t)
                        g = lerp(g, 76.0, rim_t)
                        b = lerp(b, 82.0, rim_t)

                    # Subtle gold inner halo around ring
                    ring_dist = abs(dist - 0.56)
                    if ring_dist < 0.24:
                        glow = clamp(1.0 - ring_dist / 0.24) ** 2.2 * 0.28
                        r = lerp(r, 212.0, glow)
                        g = lerp(g, 175.0, glow)
                        b = lerp(b, 55.0, glow)

                    # Burnished gold -> champagne portal ring
                    if ring_dist <= 0.145:
                        ring_t = clamp(1.0 - ring_dist / 0.145)
                        # Smooth bevel edge on ring
                        ring_a = clamp(ring_t * 3.0)
                        grad = clamp((px + (size - py)) / (size * 1.9))
                        rr = lerp(176.0, 245.0, grad)
                        rg = lerp(138.0, 222.0, grad)
                        rb = lerp(30.0, 148.0, grad)
                        r = lerp(r, rr, ring_a)
                        g = lerp(g, rg, ring_a)
                        b = lerp(b, rb, ring_a)

                    # Glowing gold portal core dot
                    if dist <= 0.20:
                        core_t = clamp(1.0 - dist / 0.20)
                        core_a = clamp(core_t * 2.4)
                        r = lerp(r, 244.0, core_a)
                        g = lerp(g, 214.0, core_a)
                        b = lerp(b, 118.0, core_a)

                    sr += r * edge_a
                    sg += g * edge_a
                    sb += b * edge_a
                    sa += edge_a

            n = sub * sub
            idx = (y * size + x) * 4
            if sa > 0.0:
                out[idx + 0] = int(clamp(sr / sa, 0, 255))
                out[idx + 1] = int(clamp(sg / sa, 0, 255))
                out[idx + 2] = int(clamp(sb / sa, 0, 255))
                out[idx + 3] = int(clamp((sa / n) * 255.0, 0, 255))

    return bytes(out)


def encode_png(size: int, rgba: bytes) -> bytes:
    def chunk(tag: bytes, data: bytes) -> bytes:
        crc = zlib.crc32(tag + data) & 0xFFFFFFFF
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", crc)

    raw = bytearray()
    stride = size * 4
    for y in range(size):
        raw.append(0)  # filter byte = None
        raw.extend(rgba[y * stride : (y + 1) * stride])

    ihdr = struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0)
    return (
        b"\x89PNG\r\n\x1a\n"
        + chunk(b"IHDR", ihdr)
        + chunk(b"IDAT", zlib.compress(bytes(raw), 9))
        + chunk(b"IEND", b"")
    )


def encode_dib_ico_entry(size: int, rgba: bytes) -> bytes:
    bgra = bytearray(size * size * 4)
    for y in range(size):
        dst_y = size - 1 - y
        for x in range(size):
            si = (y * size + x) * 4
            di = (dst_y * size + x) * 4
            bgra[di + 0] = rgba[si + 2]
            bgra[di + 1] = rgba[si + 1]
            bgra[di + 2] = rgba[si + 0]
            bgra[di + 3] = rgba[si + 3]

    mask_row_bytes = ((size + 31) // 32) * 4
    and_mask = b"\x00" * (mask_row_bytes * size)
    header = struct.pack(
        "<IIIHHIIIIII",
        40,
        size,
        size * 2,
        1,
        32,
        0,
        len(bgra) + len(and_mask),
        0,
        0,
        0,
        0,
    )
    return header + bytes(bgra) + and_mask


def build_ico(sizes: list[int]) -> bytes:
    payloads: list[tuple[int, bytes]] = []
    for sz in sizes:
        rgba = render_rgba(sz)
        if sz <= 48:
            payloads.append((sz, encode_dib_ico_entry(sz, rgba)))
        else:
            payloads.append((sz, encode_png(sz, rgba)))

    out = bytearray(struct.pack("<HHH", 0, 1, len(payloads)))
    offset = 6 + 16 * len(payloads)
    for sz, data in payloads:
        w = 0 if sz >= 256 else sz
        h = 0 if sz >= 256 else sz
        out.extend(struct.pack("<BBBBHHII", w, h, 0, 0, 1, 32, len(data), offset))
        offset += len(data)
    for _, data in payloads:
        out.extend(data)
    return bytes(out)


def main() -> None:
    repo_root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    out_path = os.path.join(repo_root, "desktop", "Teleport.App", "Assets", "teleport.ico")
    os.makedirs(os.path.dirname(out_path), exist_ok=True)
    ico = build_ico([16, 32, 48, 64, 128, 256])
    with open(out_path, "wb") as f:
        f.write(ico)
    print(f"Wrote {out_path} ({len(ico)} bytes)")


if __name__ == "__main__":
    main()
