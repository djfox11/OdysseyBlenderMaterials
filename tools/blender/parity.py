"""Renders a package in Blender and compares it with an Odyssey Particle Studio capture of the same view.

blender -b --factory-startup --python tools/blender/parity.py -- <package.json> <studio.png> <studio.json> <out dir>

The studio capture is the whole window; studio.json (--capture-info) gives the viewport rectangle and camera, which the
package was exported with. Blender renders with EEVEE, one sample, Standard view transform (clamp + sRGB, as the
studio's Cafe Shader Studio view shows the light buffer), no dithering, transparent film. The comparison covers pixels
the model covers in Blender (alpha 1, eroded by 2 px to skip edge antialiasing) and writes parity.json plus
comparison.png (studio | Blender | difference × 8). A package with a sky is also rendered with it, and the sky compared
where the model leaves the background (parity.json "sky", sky_comparison.png); capture the studio with --no-grid.
"""

import json
import sys
from pathlib import Path

import bpy
import numpy as np

argv = sys.argv[sys.argv.index("--") + 1:]
package_path, studio_png, studio_json, out_dir = (Path(a).resolve() for a in argv[:4])
out_dir.mkdir(parents=True, exist_ok=True)
sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "blender"))

bpy.ops.wm.read_factory_settings(use_empty=True)
from smo_materials import package  # noqa: E402  (after the factory reset, which clears modules' scene state)

messages = []
objects, camera, data = package.load(package_path, report=messages.append)
package.set_sun_shadows(bpy.context.scene, False)  # the studio draws no sun shadows
for m in messages:
    print("note:", m)

scene = bpy.context.scene
# The studio samples material textures trilinearly with 8x anisotropy (its sky's horizon band depends on it).
bpy.context.preferences.system.anisotropic_filter = "FILTER_8"
engines ={item.identifier for item in bpy.types.RenderSettings.bl_rna.properties["engine"].enum_items}
scene.render.engine = "BLENDER_EEVEE_NEXT" if "BLENDER_EEVEE_NEXT" in engines else "BLENDER_EEVEE"
scene.eevee.taa_render_samples = 1
scene.render.filter_size = 0.01
scene.render.film_transparent = True
scene.render.dither_intensity = 0
scene.view_settings.view_transform = "Standard"
scene.view_settings.look = "None"
scene.view_settings.exposure = 0
scene.view_settings.gamma = 1
scene.display_settings.display_device = "sRGB"
world = bpy.data.worlds.new("black")
if bpy.app.version < (5, 0, 0):
    world.use_nodes = True  # always on (and deprecated) from 5.0
world.node_tree.nodes["Background"].inputs["Strength"].default_value = 0
scene.world = world

view_layer = scene.view_layers[0]
for name, kind in (("smo_lightBuf", "COLOR"), ("smo_baseColor", "COLOR"), ("smo_normal", "COLOR"),
                   ("smo_roughness", "VALUE"), ("smo_metalness", "VALUE")):
    aov = view_layer.aovs.add()
    aov.name, aov.type = name, kind

sky_objects = [o for o in objects if o.get("smo_role") == "sky"]
for obj in sky_objects:  # the model's comparison leaves the sky out; it is compared separately below
    obj.hide_render = True

settings = scene.render.image_settings
if hasattr(settings, "media_type"):  # 5.0+: the format list depends on the media type
    settings.media_type = "MULTI_LAYER_IMAGE"
settings.file_format = "OPEN_EXR_MULTILAYER"
settings.color_depth = "32"
scene.render.filepath = str(out_dir / "blender.exr")
bpy.ops.render.render(write_still=True)
if hasattr(settings, "media_type"):
    settings.media_type = "IMAGE"
settings.file_format = "PNG"
settings.color_mode = "RGBA"
settings.color_depth = "8"
scene.render.filepath = str(out_dir / "blender.png")
bpy.ops.render.render(write_still=True)


def pixels(path):
    image = bpy.data.images.load(str(path))
    w, h = image.size
    array = np.array(image.pixels[:], dtype=np.float32).reshape(h, w, 4)[::-1]  # top row first
    bpy.data.images.remove(image)
    return array


info = json.loads(studio_json.read_text())
x0, y0 = (int(round(v)) for v in info["viewport"]["min"])
blender = pixels(out_dir / "blender.png")
h, w = blender.shape[:2]
studio = pixels(studio_png)[y0:y0 + h, x0:x0 + w]

mask = blender[..., 3] > 0.999
for _ in range(2):  # erode: drop pixels next to the silhouette
    inner = mask.copy()
    inner[1:] &= mask[:-1]
    inner[:-1] &= mask[1:]
    inner[:, 1:] &= mask[:, :-1]
    inner[:, :-1] &= mask[:, 1:]
    mask = inner
diff = np.abs(blender[..., :3] - studio[..., :3]) * 255
per_pixel = diff.max(axis=2)[mask]
sky_stats = None
if sky_objects:
    # The sky: rendered behind the model, compared where the model leaves the background (dilated by 2 px), outside
    # the studio's text overlays (the top and bottom 32 px of its viewport). Capture the studio with --no-grid.
    for obj in sky_objects:
        obj.hide_render = False
    scene.render.film_transparent = False
    scene.render.filepath = str(out_dir / "blender_sky.png")
    bpy.ops.render.render(write_still=True)
    with_sky = pixels(out_dir / "blender_sky.png")
    background = blender[..., 3] < 0.001
    for _ in range(2):
        inner = background.copy()
        inner[1:] &= background[:-1]
        inner[:-1] &= background[1:]
        inner[:, 1:] &= background[:, :-1]
        inner[:, :-1] &= background[:, 1:]
        background = inner
    background[:32] = background[-32:] = False
    sky_diff = np.abs(with_sky[..., :3] - studio[..., :3]).max(axis=2) * 255
    per_sky = sky_diff[background]
    if background.any():
        sky_stats = {"pixels": int(background.sum()), "mean": float(per_sky.mean()), "p50": float(np.percentile(per_sky, 50)),
                     "p95": float(np.percentile(per_sky, 95)), "within8": float((per_sky <= 8).mean())}
    sky_heat = np.zeros_like(studio[..., :3])
    sky_heat[background] = np.clip(sky_diff[background, None] * 8 / 255, 0, 1)
    strip = np.concatenate([studio[..., :3], with_sky[..., :3], sky_heat], axis=1)
    rgba = np.concatenate([strip, np.ones(strip.shape[:2] + (1,), np.float32)], axis=2)
    image = bpy.data.images.new("sky_comparison", rgba.shape[1], rgba.shape[0], alpha=True)
    image.pixels.foreach_set(rgba[::-1].ravel())
    image.filepath_raw = str(out_dir / "sky_comparison.png")
    image.file_format = "PNG"
    image.save()

stats = {
    "pixels": int(mask.sum()),
    "mean": float(diff[mask].mean()) if mask.any() else None,
    "p50": float(np.percentile(per_pixel, 50)) if mask.any() else None,
    "p95": float(np.percentile(per_pixel, 95)) if mask.any() else None,
    "p99": float(np.percentile(per_pixel, 99)) if mask.any() else None,
    "max": float(per_pixel.max()) if mask.any() else None,
    "within2": float((per_pixel <= 2).mean()) if mask.any() else None,
    "within8": float((per_pixel <= 8).mean()) if mask.any() else None,
    "sky": sky_stats,
    "notes": messages,
}
(out_dir / "parity.json").write_text(json.dumps(stats, indent=2))
print("parity:", json.dumps({k: v for k, v in stats.items() if k != "notes"}))

# studio | Blender (over the studio's background) | difference x 8 inside the mask
alpha = blender[..., 3:4]
composite = blender[..., :3] * alpha + studio[..., :3] * (1 - alpha)
heat = np.zeros_like(studio[..., :3])
heat[mask] = np.clip(diff[mask] * 8 / 255, 0, 1)
strip = np.concatenate([studio[..., :3], composite, heat], axis=1)
rgba = np.concatenate([strip, np.ones(strip.shape[:2] + (1,), np.float32)], axis=2)
image = bpy.data.images.new("comparison", rgba.shape[1], rgba.shape[0], alpha=True)
image.pixels.foreach_set(rgba[::-1].ravel())
image.filepath_raw = str(out_dir / "comparison.png")
image.file_format = "PNG"
image.save()
