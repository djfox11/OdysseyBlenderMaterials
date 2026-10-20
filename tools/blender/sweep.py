"""The Blender half of the model sweep: builds every program's material and times its EEVEE compile.

blender -b --factory-startup --python tools/blender/sweep.py -- <sweep dir> <stage package dir> [shard/count]

<sweep dir>/programs.json comes from tools/sweep_report.py (each program's graph and a material using it). The stage
package (any BlenderExport --lighting <Stage> package) supplies the lighting images and parameters, so materials get
the full stage chain (deferred sun, fog, display) as they would on import; textures are a placeholder image. For each
program it records the importer's warnings, node counts and the time to render one small frame with it (dominated by
EEVEE compiling the material's shader), to <sweep dir>/blender-<shard>.jsonl.
"""

import json
import sys
import time
from pathlib import Path

import bpy

args = sys.argv[sys.argv.index("--") + 1:]
sweep_dir, stage_dir = Path(args[0]).resolve(), Path(args[1]).resolve()
shard, count = (int(v) for v in (args[2] if len(args) > 2 else "0/1").split("/"))
sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "blender"))

bpy.ops.wm.read_factory_settings(use_empty=True)
from smo_materials import graph, package  # noqa: E402

data = json.loads((sweep_dir / "programs.json").read_text(encoding="utf-8"))
stage = json.loads((stage_dir / "package.json").read_text(encoding="utf-8"))

placeholder = sweep_dir / "placeholder.png"
if not placeholder.exists():
    image = bpy.data.images.new("placeholder", 4, 4)
    image.pixels.foreach_set([0.5] * 64)
    image.filepath_raw = str(placeholder)
    image.file_format = "PNG"
    image.save()
    bpy.data.images.remove(image)

scene = bpy.context.scene
engines = {item.identifier for item in bpy.types.RenderSettings.bl_rna.properties["engine"].enum_items}
scene.render.engine = "BLENDER_EEVEE_NEXT" if "BLENDER_EEVEE_NEXT" in engines else "BLENDER_EEVEE"
scene.eevee.taa_render_samples = 1
scene.render.resolution_x = scene.render.resolution_y = 16
scene.render.filepath = str(sweep_dir / f"frame-{shard}.png")
scene.render.image_settings.file_format = "PNG"
scene.view_settings.view_transform = "Standard"
camera = bpy.data.objects.new("camera", bpy.data.cameras.new("camera"))
scene.collection.objects.link(camera)
camera.location = (0, -3, 0)
camera.rotation_euler = (1.5708, 0, 0)
scene.camera = camera
bpy.ops.mesh.primitive_plane_add(size=2, rotation=(1.5708, 0, 0))
plane = bpy.context.object
lighting = package.lighting_empty(stage["lightingInfo"], scene.collection)


def render():
    """Seconds for the first render, and whether the frame's centre is EEVEE's magenta (the shader didn't compile)."""
    start = time.perf_counter()
    bpy.ops.render.render(write_still=True)
    seconds = time.perf_counter() - start
    image = bpy.data.images.load(scene.render.filepath)
    r, g, b = image.pixels[(8 * 16 + 8) * 4:(8 * 16 + 8) * 4 + 3]
    bpy.data.images.remove(image)
    return seconds, r > 0.95 and g < 0.05 and b > 0.95


plane.data.materials.append(bpy.data.materials.new("warmup"))
render()

keys = sorted(data["programs"])[shard::count]
textures = {name: {"file": str(placeholder), "colorSpace": t["colorSpace"], "width": t["width"], "height": t["height"]}
            for name, t in data["textures"].items()}
with open(sweep_dir / f"blender-{shard}.jsonl", "w", encoding="utf-8") as out:
    for index, key in enumerate(keys):
        program, material = data["programs"][key], data["examples"][key]
        pkg = dict(stage, programs={key: program}, textures=textures)
        role = "sky" if key.startswith("alRenderSky/") else "actor"
        messages = []
        record = {"program": key, "example": f"{material['archive']}/{material['name']}", "uses": program.get("uses", 0)}
        try:
            start = time.perf_counter()
            mat = graph.build_material(f"{key} {material['name']}", pkg, program, material, stage_dir, messages.append, lighting, role)
            record["build"] = round(time.perf_counter() - start, 3)
            group = next(n.node_tree for n in mat.node_tree.nodes if n.type == "GROUP" and n.node_tree.name.startswith("SMO "))
            record["nodes"] = len(group.nodes)
            plane.data.materials[0] = mat
            seconds, failed = render()
            record["render"] = round(seconds, 3)
            if failed:
                record["error"] = "shader failed to compile (magenta)"
            bpy.data.materials.remove(mat)
            bpy.data.node_groups.remove(group)
        except Exception as error:  # noqa: BLE001 - recorded, the sweep goes on
            record["error"] = f"{type(error).__name__}: {error}"
        if messages:
            record["warnings"] = messages
        out.write(json.dumps(record) + "\n")
        out.flush()
        if index % 50 == 0:
            print(f"sweep {shard}: {index}/{len(keys)}", flush=True)
