"""Export faceted forest props and their shared albedo atlas. Requires NumPy and Pillow."""

from pathlib import Path

import numpy as np
from PIL import Image


ROOT = Path(__file__).resolve().parents[2] / "Assets/_Project/Art/Biomes"
MESHES = ROOT / "Purge/Forest/Meshes"
TEXTURES = ROOT / "Forest/Textures"


class Mesh:
    def __init__(self):
        self.triangles = []

    def face(self, points, uv, outward):
        points, uv = list(points), list(uv)
        if np.dot(np.cross(points[1] - points[0], points[2] - points[0]), outward) < 0:
            points.reverse()
            uv.reverse()
        for i in range(1, len(points) - 1):
            self.triangles.append(((points[0], points[i], points[i + 1]), (uv[0], uv[i], uv[i + 1])))

    def tube(self, centers, radii, sides, phase=0.0, caps=(), bark_rim=False, moss=False):
        centers = np.array(centers)
        forward = centers[-1] - centers[0]
        forward /= np.linalg.norm(forward)
        guide = np.array([0., 0., 1.] if abs(forward[1]) > 0.9 else [0., 1., 0.])
        right = np.cross(forward, guide)
        right /= np.linalg.norm(right)
        up = np.cross(forward, right)
        angles = phase + np.arange(sides) * 2 * np.pi / sides
        circle = np.column_stack((np.cos(angles), np.sin(angles)))
        direction = circle[:, :1] * right + circle[:, 1:] * up
        # Alternate irregularities keep cuts, bark and broken branches visibly faceted.
        ratio = np.array([1.0, 0.88, 1.07, 0.92, 1.03, 0.94][:sides])
        rings = [center + radius * direction * ratio[:, None] for center, radius in zip(centers, radii)]
        if bark_rim:
            rings[-1][:, 1] += [0.010, -0.013, 0.004, 0.014, -0.010, 0.006]
        for k, (base, top) in enumerate(zip(rings, rings[1:])):
            for i in range(sides):
                j = (i + 1) % sides
                strip = (i * 3) % 8
                a, b = 0.08 + 0.072 * strip, 0.40 + 0.072 * strip
                v0, v1 = 0.12 + 0.76 * k / (len(rings) - 1), 0.12 + 0.76 * (k + 1) / (len(rings) - 1)
                moss_panel = moss and k == 0 and min(direction[i, 1], direction[j, 1]) > 0.35
                self.face((base[i], base[j], top[j], top[i]),
                          [atlas(2 if moss_panel else 0, u, v)
                           for u, v in ((a, v0), (b, v0), (b, v1), (a, v1))],
                          direction[i] + direction[j])
        for end in caps:
            cap = rings[end]
            cap_direction = forward if end == -1 else -forward
            inset = 0.84 if bark_rim else 1.0
            inner = cap.mean(axis=0) + inset * (cap - cap.mean(axis=0))
            if bark_rim:
                for i in range(sides):
                    j = (i + 1) % sides
                    u = 0.12 + i * 0.09
                    self.face((cap[i], cap[j], inner[j], inner[i]),
                              [atlas(0, a, b) for a, b in
                               ((u, 0.49), (u + 0.25, 0.49), (u + 0.25, 0.55), (u, 0.55))],
                              cap_direction)
            uv = [atlas(1, 0.5 + 0.43 * u, 0.5 + 0.43 * v) for u, v in circle * ratio[:, None]]
            self.face(inner, uv, cap_direction)

    def shrub_lobe(self, center, size, sides, phase, tint, seed):
        rng = np.random.default_rng(seed)
        angles = phase + np.arange(sides) * 2 * np.pi / sides
        radius = rng.uniform(0.82, 1.10, sides)
        x, y, z = center
        ring = np.column_stack((x + size[0] * radius * np.cos(angles),
                                y + rng.uniform(-0.2, 0.16, sides) * size[1],
                                z + size[2] * radius * np.sin(angles)))
        top = np.array([x - 0.13 * size[0], y + size[1], z + 0.16 * size[2]])
        bottom = np.array([x, max(0.018, y - size[1]), z])
        for i in range(sides):
            j = (i + 1) % sides
            u, v = rng.uniform(0.10, 0.55, 2)
            for tip, cap in ((top, tint), (bottom, 2)):
                self.face((ring[i], ring[j], tip), [atlas(cap, a, b) for a, b in
                          ((u, v), (u + 0.31, v), (u + 0.15, v + 0.34))],
                          (ring[i] + ring[j] + tip) / 3 - center)

    def save(self, name):
        vertices, uv, faces = [], [], []
        for index, (triangle, coords) in enumerate(self.triangles, 1):
            for x, y, z in triangle:
                # Unity converts OBJ's right-handed coordinates to its left-handed space.
                vertices.append(f"v {-x:.5f} {y:.5f} {z:.5f}")
            uv.extend(f"vt {u:.5f} {v:.5f}" for u, v in coords)
            indices = [index * 3 - i for i in (0, 1, 2)]
            faces.append("f " + " ".join(f"{i}/{i}" for i in indices))
        content = [f"o {name}", *vertices, *uv, "s off", *faces]
        (MESHES / f"{name}.obj").write_text("\n".join(content) + "\n", encoding="utf-8")
        print(f"{name}: {len(faces)} triangles")


def atlas(tile, u, v):
    return (tile * 32 + 2.5 + 27 * u) / 128, (2.5 + 59 * v) / 64


def bake_atlas():
    rng = np.random.default_rng(5917)
    y, x = np.indices((64, 32))
    fine = rng.normal(0, 1.8, x.shape)
    bark = 6 * np.sin(x * 1.22 + 0.6 * np.sin(y * 0.11)) + 4.5 * np.sin(x * 0.57 + y * 0.04)
    dx, dy = (x - 13.5) / 13.8, (y - 33.5) / 29.5
    angle = np.arctan2(dy, dx)
    radius = np.hypot(dx, dy) * (1 + 0.13 * np.sin(3 * angle) + 0.07 * np.cos(5 * angle))
    growth = -24 * np.maximum(0, np.cos(21 * radius + 0.46 * np.sin(2 * angle))) ** 3 - 10 * radius
    crack = (dx > 0.18) & (np.abs(dy + 0.23 * dx + 0.05 * np.sin(dx * 9)) < 0.06)
    growth -= 23 * crack
    leaves = 5 * np.sin(x * 0.37 + y * 0.29) + 3 * np.sin(x * 0.76 - y * 0.45)
    for _ in range(165):
        cx, cy = rng.uniform([0, 0], [32, 64])
        angle = rng.uniform(0, 2 * np.pi)
        dx, dy = x - cx, y - cy
        length = (dx * np.cos(angle) + dy * np.sin(angle)) / rng.uniform(1.0, 2.8)
        width = (dx * np.sin(angle) - dy * np.cos(angle)) / rng.uniform(0.55, 1.15)
        leaves += rng.uniform(-12, 19) * np.clip(1 - length**2 - width**2, 0, 1)
    colors = [(94, 65, 42), (157, 113, 72), (60, 85, 37), (106, 130, 53)]
    tiles = [np.array(color) + (value + fine)[..., None] for color, value in
             zip(colors, (bark, growth, leaves, leaves))]
    gravel = 19 * np.sin(x * 0.24) + 2.4 * fine
    tiles[0][56:] = np.array([139, 134, 116]) + gravel[56:, :, None]
    image = np.concatenate(tiles, axis=1)
    Image.fromarray(np.clip(image, 0, 255).astype(np.uint8)).save(
        TEXTURES / "forest_prop_atlas.png", optimize=True)


def main():
    stump = Mesh()
    stump.tube([(0., 0.02, 0.), (0.02, 0.12, -0.02), (0.035, 0.39, -0.01)],
               [0.29, 0.22, 0.192], 6, phase=0.3, caps=(-1,), bark_rim=True)
    for angle, length in ((0.15, 0.43), (2.33, 0.38), (4.38, 0.41)):
        x, z = np.cos(angle), np.sin(angle)
        stump.face(tuple(np.array(p) for p in ((x * 0.12, 0.19, z * 0.12),
                   (x * 0.20 + z * 0.12, 0.018, z * 0.20 - x * 0.12), (x * length, 0.014, z * length))),
                   [atlas(0, 0.20, 0.70), atlas(0, 0.75, 0.22), atlas(0, 0.20, 0.14)], [0, 1, 0])
        stump.face(tuple(np.array(p) for p in ((x * 0.12, 0.19, z * 0.12),
                   (x * 0.20 - z * 0.12, 0.018, z * 0.20 + x * 0.12), (x * length, 0.014, z * length))),
                   [atlas(0, 0.20, 0.70), atlas(0, 0.75, 0.22), atlas(0, 0.20, 0.14)], [0, 1, 0])
    stump.save("ForestStump")

    log = Mesh()
    log.tube([(-0.75, 0.17, -0.09), (-0.25, 0.15, -0.045), (0.73, 0.12, 0.04)],
             [0.18, 0.145, 0.081], 6, phase=0.32, caps=(0, -1), moss=True)
    log.tube([(-0.34, 0.18, 0.015), (-0.15, 0.26, 0.36)],
             [0.068, 0.026], 4, phase=0.5, caps=(-1,))
    log.tube([(0.21, 0.13, -0.035), (0.48, 0.19, -0.31)],
             [0.05, 0.018], 4, phase=0.5, caps=(-1,))
    log.save("ForestFallenTree")

    bush = Mesh()
    bush.shrub_lobe((-0.15, 0.20, 0.04), (0.29, 0.18, 0.27), 6, 0.24, 2, 3)
    bush.shrub_lobe((0.16, 0.27, 0.09), (0.29, 0.24, 0.27), 6, 0.55, 3, 5)
    bush.shrub_lobe((0.02, 0.19, -0.23), (0.31, 0.18, 0.23), 5, 0.4, 3, 7)
    bush.save("ForestBushFull")

    bush = Mesh()
    bush.shrub_lobe((-0.12, 0.16, 0.05), (0.24, 0.145, 0.26), 5, 0.51, 2, 11)
    bush.shrub_lobe((0.13, 0.17, -0.075), (0.245, 0.17, 0.24), 6, 0.4, 3, 13)
    bush.save("ForestBushLow")

    grit = Mesh()
    for x, z, width, tint in ((-0.18, 0.06, 0.13, 0), (0.04, -0.07, 0.092, 1),
                               (0.15, 0.14, 0.069, 0), (-0.10, -0.20, 0.061, 1)):
        base = np.array([(x-width, 0.01, z), (x, 0.012, z-width*0.68),
                         (x+width*0.84, 0.01, z+width*0.13), (x-width*0.18, 0.01, z+width*0.76)])
        peak = np.array([x-width*0.16, width*0.43, z+width*0.15])
        for i in range(len(base)):
            grit.face((base[i], base[(i+1) % len(base)], peak),
                      [atlas(0, 0.22, 0.027), atlas(0, 0.65, 0.035), atlas(0, 0.35+0.15*tint, 0.055)],
                      [0, 1, 0])
    grit.save("ForestPebbles")

    twigs = Mesh()
    twigs.tube([(-0.31, 0.033, -0.16), (0.31, 0.037, 0.10)],
               [0.039, 0.017], 4, phase=0.36, caps=(0,))
    twigs.tube([(-0.045, 0.042, -0.035), (0.085, 0.046, -0.24)],
               [0.026, 0.012], 4, phase=0.45)
    twigs.save("ForestTwigs")

    fern = Mesh()
    for i, length in enumerate((0.39, 0.31, 0.41, 0.29, 0.37, 0.34)):
        angle = i * 2 * np.pi / 6 + (0.18 if i % 2 else -0.07)
        axis = np.array([np.cos(angle), 0., np.sin(angle)])
        side = np.array([-axis[2], 0., axis[0]])
        arch = 0.15 + 0.025 * (i % 3)
        def stem(t):
            return axis * t * length + [0, 0.035 + arch * np.sin(t * np.pi * 0.92), 0]
        start, middle, tip = (stem(t) for t in (0.08, 0.58, 1))
        fern.face((start, middle + side * 0.017, tip, middle - side * 0.017),
                  [atlas(2, 0.22, 0.15), atlas(3, 0.17, 0.51),
                   atlas(3, 0.50, 0.84), atlas(3, 0.75, 0.50)], [0, 1, 0])
        for t, width in ((0.25, 0.077), (0.43, 0.079), (0.61, 0.064), (0.78, 0.042)):
            for handedness in (-1, 1):
                base = stem(t)
                edge = base + side * (width * handedness) + axis * 0.043 + [0, -0.014, 0]
                fern.face((base, stem(t + 0.14), edge),
                          [atlas(2, 0.32, 0.44), atlas(3, 0.56, 0.77), atlas(3, 0.77, 0.57)],
                          [0, 1, 0])
    fern.save("ForestFern")
    bake_atlas()


if __name__ == "__main__":
    main()
