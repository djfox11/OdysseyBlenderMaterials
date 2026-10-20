"""Imports a package written by BlenderExport: posed meshes with the attributes the material traces read, materials
rebuilt from their traced programs, and the camera the package was set up for."""

import json
import math
import struct
from pathlib import Path

import bpy
from mathutils import Matrix, Vector

from . import compositor, graph

# The game is Y-up; Blender is Z-up. Objects keep game coordinates in their local space and are stood up by this
# rotation, so object space stays game world space for the materials.
GAME_TO_BLENDER = Matrix.Rotation(math.radians(90), 4, "X")

ATTRIBUTE_TYPES = {1: "FLOAT", 2: "FLOAT2", 3: "FLOAT_VECTOR", 4: "FLOAT_COLOR"}
ATTRIBUTE_FIELDS = {1: "value", 2: "vector", 3: "vector", 4: "color"}


def load(path, report=print):
    """Imports the package at path (package.json). Returns the created objects and camera."""
    path = Path(path)
    package = json.loads(path.read_text(encoding="utf-8"))
    if package.get("format") != "smo-blender-package":
        raise ValueError(f"{path} is not an SMO Blender package")
    base_dir = path.parent
    data = (base_dir / package["binary"]).read_bytes()

    collection = bpy.data.collections.new(package["actor"])
    bpy.context.scene.collection.children.link(collection)
    camera = build_camera(package["camera"], package["actor"], collection)
    info = package.get("lightingInfo")
    lighting = lighting_empty(info, collection) if info else None
    if info:
        compositor.ensure_passes(bpy.context.scene)

    for index, program in package["programs"].items():
        for note in program.get("notes", []):
            report(f"program {index}: {note}")
    roles = {m["material"]: m.get("role", "actor") for m in package["meshes"]}
    materials = {}
    for key, material in package["materials"].items():
        program = package["programs"][str(material["program"])]
        materials[key] = graph.build_material(f"{material['archive']} {material['name']}", package, program, material, base_dir,
                                              report, lighting, roles.get(key, "actor"))

    objects = []
    sky = []
    for mesh_info in package["meshes"]:
        mesh = build_mesh(mesh_info, data)
        mesh.materials.append(materials[mesh_info["material"]])
        obj = bpy.data.objects.new(mesh_info["name"].split("/")[-1], mesh)
        obj["smo_role"] = mesh_info.get("role", "actor")
        obj.matrix_world = GAME_TO_BLENDER
        collection.objects.link(obj)
        (sky if obj["smo_role"] == "sky" else objects).append(obj)

    if lighting is not None:
        size = max((max(o.dimensions) for o in objects), default=100.0)
        lighting.empty_display_size = size * 0.75
        for child in lighting.children:
            child.empty_display_size = size * 0.75
    if sky:
        place_sky(sky, lighting, camera)
    if info:
        compositor.setup(bpy.context.scene, package, base_dir, lighting, camera, graph.load_image, report)
    return objects + sky, camera, package


def lighting_empty(info, collection):
    """The stage lighting's rotation control: an empty whose world rotation turns the light cubes, the sun and the sky
    (Z only by default, as the game's areas turn their lights; unlock X and Y to tilt). The scene's existing one is
    shared, so actors imported into one scene light together. A child arrow shows the sun's direction."""
    scene = bpy.context.scene
    empty = next((o for o in scene.objects if o.get("smo_lighting")), None)
    if empty is not None:
        return empty
    empty = bpy.data.objects.new("SMO Lighting", None)
    empty["smo_lighting"] = True
    empty.empty_display_type = "CIRCLE"
    empty.lock_rotation = (True, True, False)
    collection.objects.link(empty)

    toward = info["lightToward"]
    blender_toward = Vector((toward[0], -toward[2], toward[1]))
    arrow = bpy.data.objects.new("SMO Sun direction", None)
    arrow.empty_display_type = "SINGLE_ARROW"
    arrow.rotation_euler = Vector((0, 0, 1)).rotation_difference(blender_toward).to_euler()
    arrow.parent = empty
    arrow.hide_select = True  # shows the sun; rotate SMO Lighting to turn it
    collection.objects.link(arrow)
    return empty


SKY_FOLLOW = "SMO follow camera"


def place_sky(objects, lighting, camera):
    """The sky as the studio draws it, behind everything: centred on the camera (it stands for infinitely far away),
    scaled to half the camera's far clip, turned with the lighting empty, and casting no shadows. The add-on keeps it
    on the scene's active camera (follow_active_camera)."""
    radius = max(max(o.dimensions) for o in objects) * 0.5
    for obj in objects:
        if lighting is not None:
            obj.parent = lighting
        obj.matrix_parent_inverse = Matrix.Identity(4)
        obj.matrix_basis = GAME_TO_BLENDER
        obj["smo_sky_radius"] = radius
        follow = obj.constraints.new("COPY_LOCATION")
        follow.name = SKY_FOLLOW
        if hasattr(obj, "visible_shadow"):
            obj.visible_shadow = False
    follow_active_camera(bpy.context.scene, camera)


def follow_active_camera(scene, camera=None):
    """Moves the scene's skies onto its active camera (or camera): the follow constraint's target, and the scale that
    puts the sky at half that camera's far clip. Changes nothing when they already match, so it can run on every
    depsgraph update."""
    camera = camera or scene.camera
    if camera is None or camera.type != "CAMERA":
        return
    compositor.retarget_camera(camera)
    for obj in scene.objects:
        if obj.get("smo_role") != "sky" or (follow := obj.constraints.get(SKY_FOLLOW)) is None:
            continue
        if follow.target is not camera:
            follow.target = camera
        scale = 0.5 * camera.data.clip_end / max(obj.get("smo_sky_radius", 1.0), 1e-6)
        if abs(obj.scale[0] - scale) > 1e-6 * scale:
            obj.scale = (scale, scale, scale)


def floats(data, offset, count):
    return struct.unpack_from(f"<{count}f", data, offset)


def build_mesh(info, data):
    n = info["vertexCount"]
    attributes = info["attributes"]
    mesh = bpy.data.meshes.new(info["name"].split("/")[-1])
    mesh.vertices.add(n)
    mesh.vertices.foreach_set("co", floats(data, attributes["Pw"]["offset"], n * 3))
    indices = struct.unpack_from(f"<{info['indexCount']}I", data, info["indices"])
    mesh.loops.add(len(indices))
    mesh.loops.foreach_set("vertex_index", indices)
    triangles = len(indices) // 3
    mesh.polygons.add(triangles)
    mesh.polygons.foreach_set("loop_start", range(0, triangles * 3, 3))
    mesh.update()
    mesh.shade_smooth()

    # Every input the traces read, under the trace's names (point domain, so they interpolate as varyings do).
    for name, attribute in attributes.items():
        if name == "Pw":
            continue
        components = attribute["components"]
        layer = mesh.attributes.new(name, ATTRIBUTE_TYPES[components], "POINT")
        values = floats(data, attribute["offset"], n * components)
        if components == 3 or components == 2:
            layer.data.foreach_set("vector", values)
        else:
            layer.data.foreach_set(ATTRIBUTE_FIELDS[components], values)
    return mesh


def build_camera(info, name, collection):
    """The package camera. Its view matrix is System.Numerics (row vectors): transpose for column vectors."""
    m = info["view"]
    view = Matrix([m[0:4], m[4:8], m[8:12], m[12:16]]).transposed()
    p = info["projection"]
    fov_y = 2 * math.atan(1 / p[5])

    data = bpy.data.cameras.new(name + " camera")
    data.sensor_fit = "VERTICAL"
    data.angle_y = fov_y
    data.clip_start = info["near"]
    data.clip_end = info["far"]
    camera = bpy.data.objects.new(name + " camera", data)
    camera.matrix_world = GAME_TO_BLENDER @ view.inverted()
    collection.objects.link(camera)

    scene = bpy.context.scene
    scene.camera = camera
    scene.render.resolution_x = info["width"]
    scene.render.resolution_y = info["height"]
    scene.render.resolution_percentage = 100
    scene.render.pixel_aspect_x = scene.render.pixel_aspect_y = 1
    return camera
