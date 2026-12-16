"""Render the claymore's inventory icon from its mesh and albedo texture.

Usage: python render_icon.py <mesh.obj> <albedo.png> <out.png> [width height]

The mesh and texture come from verify_bundle.py's export (the MON-50 LOD0 mesh and
its _D texture). The icon is drawn the way EFT draws item icons: transparent
background, the item lit from the upper left and fitted to the cell. A 1x2 item is
64x127 px per scale step, so the default output is 128x254 (scale 2).
"""
import sys

import numpy as np
from PIL import Image, ImageFilter

SUPERSAMPLE = 4


def load_obj(path):
    verts, uvs, norms, faces = [], [], [], []
    with open(path) as f:
        for line in f:
            parts = line.split()
            if not parts:
                continue
            if parts[0] == "v":
                verts.append([float(x) for x in parts[1:4]])
            elif parts[0] == "vt":
                uvs.append([float(x) for x in parts[1:3]])
            elif parts[0] == "vn":
                norms.append([float(x) for x in parts[1:4]])
            elif parts[0] == "f":
                idx = [[int(i) - 1 for i in p.split("/")] for p in parts[1:]]
                for k in range(1, len(idx) - 1):
                    faces.append([idx[0], idx[k], idx[k + 1]])
    return np.array(verts), np.array(uvs), np.array(norms), np.array(faces)


def rot(axis, deg):
    a = np.radians(deg)
    c, s = np.cos(a), np.sin(a)
    if axis == "x":
        return np.array([[1, 0, 0], [0, c, -s], [0, s, c]])
    if axis == "y":
        return np.array([[c, 0, s], [0, 1, 0], [-s, 0, c]])
    return np.array([[c, -s, 0], [s, c, 0], [0, 0, 1]])


def main():
    obj, tex_path, out = sys.argv[1:4]
    width = int(sys.argv[4]) if len(sys.argv) > 4 else 128
    height = int(sys.argv[5]) if len(sys.argv) > 5 else 254

    v, vt, vn, faces = load_obj(obj)
    tex = np.asarray(Image.open(tex_path).convert("RGB"), dtype=np.float32) / 255.0
    th, tw = tex.shape[:2]

    # OBJ space (UnityPy flips x): +X is the mine's convex front, Y its width, Z up.
    # Turn it into view space: x right, y up, z toward the viewer, then yaw it a
    # little so the curved face and one side read, and tilt it toward the camera.
    to_view = np.array([[0, 1, 0], [0, 0, 1], [1, 0, 0]], dtype=float)
    m = rot("x", 14) @ rot("y", -38) @ to_view
    pv = v @ m.T
    pn = vn @ m.T
    pn /= np.linalg.norm(pn, axis=1, keepdims=True) + 1e-9

    W, H = width * SUPERSAMPLE, height * SUPERSAMPLE
    lo, hi = pv[:, :2].min(0), pv[:, :2].max(0)
    margin = 0.06
    scale = min(W * (1 - 2 * margin) / (hi[0] - lo[0]), H * (1 - 2 * margin) / (hi[1] - lo[1]))
    center = (lo + hi) / 2
    sx = (pv[:, 0] - center[0]) * scale + W / 2
    sy = H / 2 - (pv[:, 1] - center[1]) * scale
    sz = pv[:, 2]

    color = np.zeros((H, W, 3), np.float32)
    zbuf = np.full((H, W), -np.inf, np.float32)
    light = np.array([-0.45, 0.6, 0.65])
    light /= np.linalg.norm(light)
    fill = np.array([0.6, -0.1, 0.5])
    fill /= np.linalg.norm(fill)

    for f in faces:
        vi, ti, ni = f[:, 0], f[:, 1], f[:, 2]
        x, y, z = sx[vi], sy[vi], sz[vi]
        x0, x1 = int(max(np.floor(x.min()), 0)), int(min(np.ceil(x.max()), W - 1))
        y0, y1 = int(max(np.floor(y.min()), 0)), int(min(np.ceil(y.max()), H - 1))
        if x1 < x0 or y1 < y0:
            continue
        den = (y[1] - y[2]) * (x[0] - x[2]) + (x[2] - x[1]) * (y[0] - y[2])
        if abs(den) < 1e-12:
            continue
        gx, gy = np.meshgrid(np.arange(x0, x1 + 1) + 0.5, np.arange(y0, y1 + 1) + 0.5)
        w0 = ((y[1] - y[2]) * (gx - x[2]) + (x[2] - x[1]) * (gy - y[2])) / den
        w1 = ((y[2] - y[0]) * (gx - x[2]) + (x[0] - x[2]) * (gy - y[2])) / den
        w2 = 1 - w0 - w1
        inside = (w0 >= 0) & (w1 >= 0) & (w2 >= 0)
        if not inside.any():
            continue
        depth = w0 * z[0] + w1 * z[1] + w2 * z[2]
        region = zbuf[y0:y1 + 1, x0:x1 + 1]
        closer = inside & (depth > region)
        if not closer.any():
            continue
        uv = w0[..., None] * vt[ti[0]] + w1[..., None] * vt[ti[1]] + w2[..., None] * vt[ti[2]]
        n = w0[..., None] * pn[ni[0]] + w1[..., None] * pn[ni[1]] + w2[..., None] * pn[ni[2]]
        n /= np.linalg.norm(n, axis=-1, keepdims=True) + 1e-9
        if n[closer][:, 2].mean() < 0:
            n = -n
        u = np.clip((uv[..., 0] % 1.0) * (tw - 1), 0, tw - 1).astype(int)
        vv = np.clip((1 - (uv[..., 1] % 1.0)) * (th - 1), 0, th - 1).astype(int)
        albedo = tex[vv, u]
        diffuse = np.clip(n @ light, 0, 1) * 0.85 + np.clip(n @ fill, 0, 1) * 0.25 + 0.28
        rim = np.clip(1 - n[..., 2], 0, 1) ** 3 * 0.15
        shade = albedo * diffuse[..., None] + rim[..., None]
        region[closer] = depth[closer]
        color[y0:y1 + 1, x0:x1 + 1][closer] = shade[closer]

    alpha = np.isfinite(zbuf).astype(np.float32)
    rgba = np.dstack([np.clip(color, 0, 1), alpha])
    img = Image.fromarray((rgba * 255).astype(np.uint8), "RGBA")
    img = img.resize((width, height), Image.LANCZOS)

    # A soft dark contour, like EFT's icon renderer leaves around items.
    a = img.split()[3]
    shadow = a.filter(ImageFilter.MaxFilter(3)).filter(ImageFilter.GaussianBlur(1.0))
    base = Image.new("RGBA", img.size, (0, 0, 0, 0))
    base.putalpha(shadow.point(lambda p: int(p * 0.55)))
    base.alpha_composite(img)
    base.save(out)
    print(f"wrote {out} ({width}x{height})")


if __name__ == "__main__":
    main()
