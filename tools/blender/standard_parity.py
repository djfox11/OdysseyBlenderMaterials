"""The standard-input adapter's fidelity test: Kuribo rebuilt as a generic importer would (Z-up vertex data scaled to `unit`, custom
split normals from the game's, UV maps UVMap/UVMap.001 in Blender's v, a Col colour attribute, BFRES-named material
slots, none of our attributes), materials applied from a --no-meshes package in standard mode, rendered from the
studio's camera and compared with its capture (as tools/blender/parity.py).

blender -b --factory-startup --python tools/blender/standard_parity.py -- <mesh package.json> <materials package.json>
    <studio.png> <studio.json> <out dir> [unit] [mikktspace|gametangent]

The mesh package (a normal export, with --camera from the capture) supplies the geometry; the materials package
(BlenderExport --no-meshes, same lighting) the materials. Pass absolute paths."""
import json
import struct
import sys
from pathlib import Path

import bpy
import numpy as np
from mathutils import Matrix

args = sys.argv[sys.argv.index("--") + 1:]
mesh_package, materials_package, studio_png, studio_json, out_dir = (Path(a).resolve() for a in args[:5])
unit = float(args[5]) if len(args) > 5 else 0.01
mode = args[6] if len(args) > 6 else "mikktspace"  # mikktspace | gametangent (the game's, as an attribute)
out_dir.mkdir(parents=True, exist_ok=True)
sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "blender"))
bpy.ops.wm.read_factory_settings(use_empty=True)
from smo_materials import graph, package  # noqa: E402

source = json.loads(mesh_package.read_text(encoding="utf-8"))
data = (mesh_package.parent / source["binary"]).read_bytes()
to_blender = Matrix.Rotation(1.5707963, 3, "X")


def floats(offset, count):
    return np.array(struct.unpack_from(f"<{count}f", data, offset), np.float32)


scene = bpy.context.scene
objects = []
slots = {}
for info in source["meshes"]:
    if info.get("role") == "sky":
        continue
    n = info["vertexCount"]
    attributes = info["attributes"]
    positions = floats(attributes["Pw"]["offset"], n * 3).reshape(n, 3)
    normals = floats(attributes["Nw_n"]["offset"], n * 3).reshape(n, 3)
    rotation = np.array(to_blender, np.float32)
    positions = positions @ rotation.T * unit
    normals = normals @ rotation.T
    indices = struct.unpack_from(f"<{info['indexCount']}I", data, info["indices"])
    mesh = bpy.data.meshes.new(info["name"].split("/")[-1])
    mesh.vertices.add(n)
    mesh.vertices.foreach_set("co", positions.ravel())
    mesh.loops.add(len(indices))
    mesh.loops.foreach_set("vertex_index", indices)
    triangles = len(indices) // 3
    mesh.polygons.add(triangles)
    mesh.polygons.foreach_set("loop_start", range(0, triangles * 3, 3))
    mesh.update()
    mesh.shade_smooth()
    mesh.normals_split_custom_set_from_vertices([tuple(v) for v in normals])
    loop_vertices = np.array(indices)
    for layer, attribute in (("UVMap", "aTexCoord0"), ("UVMap.001", "aTexCoord1")):
        uv = floats(attributes[attribute]["offset"], n * 2).reshape(n, 2)
        uv[:, 1] = 1.0 - uv[:, 1]
        uv_layer = mesh.uv_layers.new(name=layer)
        uv_layer.data.foreach_set("uv", uv[loop_vertices].ravel())
    tangents = floats(attributes["Tw_n"]["offset"], n * 3).reshape(n, 3) @ rotation.T
    signs = floats(attributes["tangentSign"]["offset"], n)
    tangent_layer = mesh.attributes.new("smo_tangent", "FLOAT_COLOR", "POINT")
    tangent_layer.data.foreach_set("color", np.concatenate([tangents, signs[:, None]], axis=1).ravel())
    colour = mesh.color_attributes.new("Col", "FLOAT_COLOR", "POINT")
    colour.data.foreach_set("color", floats(attributes["aColor"]["offset"], n * 4))
    material_name = source["materials"][info["material"]]["name"]
    if material_name not in slots:
        slots[material_name] = bpy.data.materials.new(material_name)
    mesh.materials.append(slots[material_name])
    obj = bpy.data.objects.new(mesh.name, mesh)
    scene.collection.objects.link(obj)
    objects.append(obj)

camera = package.build_camera(source["camera"], "studio", scene.collection)
camera.location = camera.location * unit
camera.data.clip_start *= unit
camera.data.clip_end *= unit

notes = []
inputs = graph.MeshInputs(standard=True, uv_maps=("UVMap", "UVMap.001"), color="Col",
                          tangent="smo_tangent" if mode == "gametangent" else "")
applied = package.apply(materials_package, objects, inputs, unit, report=notes.append)
package.set_sun_shadows(bpy.context.scene, False)  # the studio draws no sun shadows
print("applied", applied, "slots;", "notes:", [n for n in notes if "program" not in n])

bpy.context.preferences.system.anisotropic_filter = "FILTER_8"
engines = {i.identifier for i in bpy.types.RenderSettings.bl_rna.properties["engine"].enum_items}
scene.render.engine = "BLENDER_EEVEE_NEXT" if "BLENDER_EEVEE_NEXT" in engines else "BLENDER_EEVEE"
scene.eevee.taa_render_samples = 1
scene.render.filter_size = 0.01
scene.render.film_transparent = True
scene.render.dither_intensity = 0
scene.view_settings.view_transform = "Standard"
world = bpy.data.worlds.new("black")
if bpy.app.version < (5, 0, 0):
    world.use_nodes = True
world.node_tree.nodes["Background"].inputs["Strength"].default_value = 0
scene.world = world
for obj in scene.objects:
    if obj.get("smo_role") == "sky":
        obj.hide_render = True
settings = scene.render.image_settings
if hasattr(settings, "media_type"):
    settings.media_type = "IMAGE"
settings.file_format = "PNG"
settings.color_mode = "RGBA"
scene.render.filepath = str(out_dir / "blender.png")
bpy.ops.render.render(write_still=True)


def pixels(path):
    image = bpy.data.images.load(str(path))
    w, h = image.size
    array = np.array(image.pixels[:], dtype=np.float32).reshape(h, w, 4)[::-1]
    bpy.data.images.remove(image)
    return array


info = json.loads(studio_json.read_text())
x0, y0 = (int(round(v)) for v in info["viewport"]["min"])
blender = pixels(out_dir / "blender.png")
h, w = blender.shape[:2]
studio = pixels(studio_png)[y0:y0 + h, x0:x0 + w]
mask = blender[..., 3] > 0.999
for _ in range(2):
    inner = mask.copy()
    inner[1:] &= mask[:-1]
    inner[:-1] &= mask[1:]
    inner[:, 1:] &= mask[:, :-1]
    inner[:, :-1] &= mask[:, 1:]
    mask = inner
diff = np.abs(blender[..., :3] - studio[..., :3]) * 255
per_pixel = diff.max(axis=2)[mask]
print(f"STANDARD {mode} unit {unit}: pixels {mask.sum()}, mean {diff[mask].mean():.3f}, p95 {np.percentile(per_pixel, 95):.0f}, "
      f"p99 {np.percentile(per_pixel, 99):.0f}, within8 {(per_pixel <= 8).mean() * 100:.2f}%")
heat = np.zeros_like(studio[..., :3])
heat[mask] = np.clip(diff[mask] * 8 / 255, 0, 1)
alpha = blender[..., 3:4]
strip = np.concatenate([studio[..., :3], blender[..., :3] * alpha + studio[..., :3] * (1 - alpha), heat], axis=1)
rgba = np.concatenate([strip, np.ones(strip.shape[:2] + (1,), np.float32)], axis=2)
image = bpy.data.images.new("comparison", rgba.shape[1], rgba.shape[0], alpha=True)
image.pixels.foreach_set(rgba[::-1].ravel())
image.filepath_raw = str(out_dir / "comparison.png")
image.file_format = "PNG"
image.save()
