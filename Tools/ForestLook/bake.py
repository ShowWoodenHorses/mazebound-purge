"""Rebuild Forest 1 textures from its saved layout. Requires numpy, scipy and Pillow."""

import re
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw
from scipy import ndimage


ROOT = Path(__file__).resolve().parents[2] / "Assets/_Project"
TEXTURES = ROOT / "Art/Biomes/Forest/Textures"
PIXELS_PER_CELL = 8
TREE_SHADOW_SCALE = 1.5

# Height and maximum horizontal diameter in cells, measured from the fitted Unity prefabs.
CANOPIES = {
    "SM_Tree_Pine_01": (2.87, 1.60, 8),
    "SM_Tree_Pine_02": (2.45, 1.60, 9),
    "SM_Tree_Birch_02": (3.10, 1.60, 11),
    "SM_Tree_Birch_Small_01": (1.88, 1.27, 8),
    "SM_Env_Tree_Birch_01": (3.31, 1.60, 11),
    "SM_Env_Tree_Birch_02": (2.86, 1.60, 11),
    "SM_Env_Tree_Fruit_01": (1.77, 1.60, 9),
    "SM_Env_Tree_Fruit_02": (1.98, 1.60, 9),
}


def assignments(level, layer, shape):
    block = level.split(f"    _{layer}Assignments:\n", 1)[1].split("\n    _", 1)[0]
    return np.array([name.strip() for name in re.findall(r"_variantId:([^\n]*)", block)],
                    dtype=object).reshape(shape)


def read_level():
    level = (ROOT / "Data/Levels/Level_Forest_01.asset").read_text(encoding="utf-8")
    width = int(re.search(r"^    _width: (\d+)$", level, re.M)[1])
    height = int(re.search(r"^    _height: (\d+)$", level, re.M)[1])
    shape = height, width
    surfaces = re.search(r"^    _surfaces: ([a-f0-9]+)$", level, re.M)[1]
    ground = np.frombuffer(bytes.fromhex(surfaces), dtype=np.uint8).reshape(shape) == 3
    walls = assignments(level, "wall", shape)
    decor = assignments(level, "decor", shape)
    overrides = level.split("    _cellOverrides:", 1)[1].split("\n    _", 1)[0]
    for x, y, layer, name in re.findall(
        r"_x: (\d+)\n +_y: (\d+)\n +_floor: 0\n +_layer: ([12])\n"
        r" +_choice:\n +_variantId:([^\n]*)", overrides
    ):
        (walls if layer == "1" else decor)[int(y), int(x)] = name.strip()
    return ground, np.where(walls != "", walls, decor)


def smooth_noise(rng, shape, sigma, mode="reflect"):
    noise = ndimage.gaussian_filter(rng.standard_normal(shape), sigma, mode=mode)
    return noise / noise.std()


def centerline(road):
    """Thin a smoothed road footprint to a one-pixel centerline."""
    road = np.pad(road.copy(), 1)
    while True:
        changed = False
        for first in (True, False):
            neighbors = [
                np.roll(np.roll(road, dy, 0), dx, 1)
                for dy, dx in ((1, 0), (1, -1), (0, -1), (-1, -1),
                               (-1, 0), (-1, 1), (0, 1), (1, 1))
            ]
            n, _, e, _, s, _, w, _ = neighbors
            count = np.sum(neighbors, axis=0)
            transitions = np.sum([a & ~b for a, b in zip(neighbors, neighbors[1:] + neighbors[:1])],
                                 axis=0)
            corner = (n & e & (s | w)) if first else (s & w & (n | e))
            remove = road & (count >= 2) & (count <= 6) & (transitions == 1) & ~corner
            changed |= remove.any()
            road &= ~remove
        if not changed:
            return road[1:-1, 1:-1]


def road_detail(ground, rng):
    step = PIXELS_PER_CELL
    road = ndimage.gaussian_filter(ground.repeat(step, 0).repeat(step, 1).astype(float), step * 0.6)
    inside = road > 0.53
    distance = ndimage.distance_transform_edt(inside)
    spine = centerline(inside)
    # Keep wheel marks on routes. Fade them in wide clearings, at spurs and road edges.
    spine &= (distance > 0.7 * step) & (distance < 3.2 * step)
    spine_pixels = ndimage.distance_transform_edt(~spine, return_distances=False, return_indices=True)
    row, col = np.indices(inside.shape)
    offset = np.hypot(row - spine_pixels[0], col - spine_pixels[1]) / step
    wobble = smooth_noise(rng, inside.shape, 4)
    ruts = np.exp(-0.5 * ((offset - 0.53 + 0.035 * wobble) / 0.14) ** 2)
    ruts *= np.clip((distance / step - 0.25) * 1.6, 0, 1)
    ruts *= np.clip(0.77 + 0.18 * wobble, 0.2, 1)
    damp = np.clip((smooth_noise(rng, inside.shape, step * 0.48) - 1.63) * 1.35, 0, 1)
    damp *= np.clip((distance / step - 0.65) * 1.1, 0, 1)
    return ruts, damp


def stamp_shadow(target, x, y, rx, ry, angle, strength):
    step = PIXELS_PER_CELL
    reach = max(rx, ry) * 1.23
    x0, x1 = max(0, int((x - reach + 0.5) * step)), min(target.shape[1], int((x + reach + 0.5) * step) + 1)
    y0, y1 = max(0, int((y - reach + 0.5) * step)), min(target.shape[0], int((y + reach + 0.5) * step) + 1)
    if x0 >= x1 or y0 >= y1:
        return
    row, col = np.ogrid[y0:y1, x0:x1]
    dx, dy = (col + 0.5) / step - 0.5 - x, (row + 0.5) / step - 0.5 - y
    along = (dx * np.cos(angle) + dy * np.sin(angle)) / rx
    across = (-dx * np.sin(angle) + dy * np.cos(angle)) / ry
    stamp = strength * np.clip((1.04 - np.hypot(along, across)) * 3.2, 0, 1)
    area = target[y0:y1, x0:x1]
    np.maximum(area, stamp, out=area)


def canopy_shadows(variants, rng):
    mask = np.zeros(tuple(n * PIXELS_PER_CELL for n in variants.shape))
    theme = (ROOT / "Data/Themes/ForestBiomeTheme.asset").read_text(encoding="utf-8")
    pitch, yaw = map(float, re.search(r"MoonAngles: \{x: ([\d.-]+), y: ([\d.-]+)\}", theme).groups())
    pitch, yaw = np.deg2rad([pitch, yaw])
    angle = np.pi / 2 - yaw
    cast = np.array([np.cos(angle), np.sin(angle)]) / np.tan(pitch)
    for (y, x), name in np.ndenumerate(variants):
        if name in CANOPIES:
            height, diameter, lobes = CANOPIES[name]
            width = diameter * 0.5 * TREE_SHADOW_SCALE
        elif "Bush" in name:
            height, width, lobes = (0.5, 0.35, 5)
        else:
            continue
        shadow_x, shadow_y = np.array([x, y]) + height * 0.5 * cast
        stamp_shadow(mask, x, y, width * 0.58, width * 0.55, angle, 0.77)
        stamp_shadow(mask, shadow_x, shadow_y, width, width, angle, 0.52)
        for layer in range(lobes):
            lobe_angle = layer * 2 * np.pi / lobes + rng.uniform(-0.25, 0.25)
            distance = width * rng.uniform(0.32, 0.59)
            px = shadow_x + np.cos(lobe_angle) * distance
            py = shadow_y + np.sin(lobe_angle) * distance
            radius = width * rng.uniform(0.30, 0.43)
            stamp_shadow(mask, px, py, radius * 1.13, radius, lobe_angle, rng.uniform(0.42, 0.67))
    breakup = np.clip(0.89 + 0.14 * smooth_noise(rng, mask.shape, 1.35), 0.35, 1)
    return ndimage.gaussian_filter(mask * breakup, 0.62)


def directional_slope(height, mode):
    """Signed surface lighting from a height field, baked before importing into Unity."""
    dx = ndimage.sobel(height, axis=1, mode=mode)
    dy = ndimage.sobel(height, axis=0, mode=mode)
    slope = -0.78 * dx + 0.62 * dy
    scale = np.percentile(np.abs(slope), 92)
    return np.tanh(slope / max(scale, 0.001))


def terrain_relief(ground, tracks, rng):
    step = PIXELS_PER_CELL
    road = ground.repeat(step, 0).repeat(step, 1).astype(float)
    shape = road.shape
    height = sum(weight * smooth_noise(rng, shape, step * spread)
                 for spread, weight in ((2.2, 0.52), (0.85, 0.24), (0.32, 0.07)))
    # The shoulders sit above the track bed; the wheel ruts indent it a little farther.
    height -= 0.42 * ndimage.gaussian_filter(road, step * 0.48)
    height -= 0.11 * ndimage.gaussian_filter(tracks, 0.95)
    return 0.5 + 0.47 * directional_slope(height, "reflect")


def save_soil(rng):
    """Pack earth and leaf albedo into RGB, and repeating short-grass detail into alpha."""
    size = 512
    shape = size, size
    base = np.array([111, 84, 55])
    relief = sum(weight * smooth_noise(rng, shape, spread, "wrap")
                 for spread, weight in ((42, 7), (15, 5.2), (4.8, 4), (1.2, 2.4), (0.4, 2.1)))
    slope = directional_slope(ndimage.gaussian_filter(relief, 1.6, mode="wrap"), "wrap")
    pixels = np.clip(base + (relief + 9 * slope)[..., None] * [1.32, 1, 0.72], 0, 255).astype(np.uint8)
    image = Image.fromarray(pixels).convert("RGB")
    draw = ImageDraw.Draw(image)
    pal = np.array([(149, 100, 48), (177, 115, 49), (130, 102, 52), (125, 92, 63), (123, 114, 97)])
    for _ in range(1600):
        x, y = rng.integers(0, size, 2)
        color = pal[rng.integers(len(pal))] + rng.integers(-19, 20)
        length = rng.uniform(0.7, 3.6)
        angle = rng.uniform(0, 2 * np.pi)
        tangent = np.array([np.cos(angle), np.sin(angle)]) * length
        normal = np.array([-tangent[1], tangent[0]]) * rng.uniform(0.35, 0.65)
        sides = np.array([-tangent, -0.22 * tangent + normal, 0.54 * tangent + normal * 0.6,
                          tangent, 0.29 * tangent - normal * 0.67])
        shifts_x = (0, size) if x < 5 else ((0, -size) if x > size - 5 else (0,))
        shifts_y = (0, size) if y < 5 else ((0, -size) if y > size - 5 else (0,))
        for dx in shifts_x:
            for dy in shifts_y:
                draw.polygon([tuple(p) for p in (sides + [x + dx, y + dy])], fill=tuple(color))
    grass = 142 + sum(weight * smooth_noise(rng, shape, spread, "wrap")
                      for spread, weight in ((18, 19), (5, 14), (1.3, 12), (0.55, 10)))
    grass += 19 * directional_slope(ndimage.gaussian_filter(grass, 1.4, mode="wrap"), "wrap")
    image.putalpha(Image.fromarray(np.clip(grass, 0, 255).astype(np.uint8)))
    image.save(TEXTURES / "forest_track_soil.png", optimize=True)


def main():
    ground, variants = read_level()
    rng = np.random.default_rng(7101)
    tracks, damp = road_detail(ground, rng)
    canopy = canopy_shadows(variants, rng)
    relief = terrain_relief(ground, tracks, np.random.default_rng(8156))
    packed = np.stack((canopy, tracks, damp, relief), axis=-1)
    # Grid rows grow north from the bottom. PNG rows start at the top.
    mask = Image.fromarray(np.rint(packed[::-1] * 255).astype(np.uint8))
    mask.save(TEXTURES / "forest_01_ground_detail.png", optimize=True)
    save_soil(rng)


if __name__ == "__main__":
    main()
