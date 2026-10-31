"""Imports a package written by BlenderExport: posed meshes with the attributes the material traces read, materials
rebuilt from their traced programs, and the camera the package was set up for. apply() puts a package's materials on
meshes another importer made instead (standard Blender data: split normals, UV maps, colour attributes)."""

import json
import math
import re
import struct
from pathlib import Path

import bpy
import numpy as np
from mathutils import Matrix, Vector

from . import compositor, graph, groups

# The game is Y-up; Blender is Z-up. Our objects keep game coordinates in their local space and are stood up by this
# rotation; the materials work in game world space from Blender world space (groups.game_space).
GAME_TO_BLENDER = Matrix.Rotation(math.radians(90), 4, "X")

# Package formats this version reads (smo-materials / BlenderExport write the newest).
FORMAT_VERSIONS = (1, 2)
# An object's archive (custom property): apply() matches its slots only against that archive's materials.
ARCHIVE_PROPERTY = "smo_archive"
# The same on the mesh, and the game material's name on the mesh or its material, as the Odyssey Toolkit tags them.
MESH_ARCHIVE_PROPERTY = "smo_source_archive"
SOURCE_MATERIAL_PROPERTY = "smo_source_material_name"
# The Toolkit's JSON of the game material's shader parameters, on its material (kept for material animations).
PARAMETERS_PROPERTY = "smo_shader_parameters"

ATTRIBUTE_TYPES = {1: "FLOAT", 2: "FLOAT2", 3: "FLOAT_VECTOR", 4: "FLOAT_COLOR"}


def read_package(path):
    """package.json, checked: an SMO package in a format this add-on reads."""
    package = json.loads(Path(path).read_text(encoding="utf-8"))
    if package.get("format") != "smo-blender-package":
        raise ValueError(f"{path} is not an SMO Blender package")
    version = package.get("version", 1)
    if version not in FORMAT_VERSIONS:
        newer = version > max(FORMAT_VERSIONS)
        raise ValueError(f"{path} is package format {version}; this add-on reads formats {FORMAT_VERSIONS[0]}–{FORMAT_VERSIONS[-1]}"
                         + (": update the SMO Materials add-on" if newer else ": export it again"))
    return package


ATTRIBUTE_FIELDS = {1: "value", 2: "vector", 3: "vector", 4: "color"}


def load(path, report=print):
    """Imports the package at path (package.json). Returns the created objects and camera."""
    path = Path(path)
    package = read_package(path)
    base_dir = path.parent
    data = (base_dir / package["binary"]).read_bytes()

    collection = bpy.data.collections.new(package["actor"])
    bpy.context.scene.collection.children.link(collection)
    # Our meshes are in game units (the materials' game-space groups and the compositor read this).
    if groups.UNIT_PROPERTY not in bpy.context.scene:
        bpy.context.scene[groups.UNIT_PROPERTY] = 1.0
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

    receivers = [o for o in objects if any(s.material and s.material.get("smo_sun_shadow") for s in o.material_slots)]
    if info and receivers:
        sun_shadow_lamp(info, lighting, collection, receivers)
    if lighting is not None:
        size = max((max(o.dimensions) for o in objects), default=100.0)
        lighting.empty_display_size = size * 0.75
        for child in lighting.children:
            child.empty_display_size = size * 0.75
    if sky:
        place_sky(sky, lighting, camera, collection)
    if info:
        compositor.setup(bpy.context.scene, package, base_dir, lighting, camera, graph.load_image, report)
    elif compositor.remove(bpy.context.scene):
        report("took the stage fog and tone mapping out of the compositor: this package has no stage lighting")
    return objects + sky, camera, package


def apply(path, objects, inputs, unit=1.0, report=print, collection=None, sky_layers=(), sky_scenery=()):
    """Puts the package's materials on objects another importer made (e.g. one written with smo-materials
    --no-meshes): each material slot whose material is named like one of the package's (Blender's .001 suffixes
    ignored) gets that material, rebuilt to read standard data (graph.MeshInputs); an object with an smo_archive custom
    property matches only that archive's materials. The Odyssey Toolkit's tags are read too: the game material's name
    (smo_source_material_name, on a single-material mesh or on the material) and the archive (smo_source_archive on
    the mesh). unit is the meshes' Blender units per game unit. Stage lighting brings the lighting empty, the sky
    (following the scene's camera) and the compositor stage, as an import does, into collection (a new one when None;
    skies already there are replaced); the importer's own objects of the sky's archive are hidden in its favour.
    sky_layers are the importer's other camera-following sky objects (a stage's cloud domes and sun) and sky_scenery
    its distant scenery: the sky is drawn beyond both, as the game draws it (place_sky). Returns the number of slots
    set."""
    path = Path(path)
    package = read_package(path)
    base_dir = path.parent
    scene = bpy.context.scene
    scene[groups.UNIT_PROPERTY] = float(unit)
    info = package.get("lightingInfo")
    if collection is None:
        collection = bpy.data.collections.new(f"{package['actor']} lighting")
        scene.collection.children.link(collection)
    lighting = lighting_empty(info, collection) if info else None
    if info:
        compositor.ensure_passes(scene)
    for index, program in package["programs"].items():
        for note in program.get("notes", []):
            report(f"program {index}: {note}")

    roles = {m["material"]: m.get("role", "actor") for m in package["meshes"]}
    sky_archives = {package["materials"][key]["archive"] for key, role in roles.items() if role == "sky"}
    by_name = {}
    for key, material in package["materials"].items():
        if roles.get(key, "actor") == "actor":
            by_name.setdefault(material["name"], []).append(key)
    built, missing, reported, applied = {}, set(), set(), 0
    receivers = []
    # A mesh without the colour attribute gets a variant reading white (EEVEE would read black), when its program
    # reads vertex colour at all.
    uncoloured = graph.MeshInputs(inputs.standard, inputs.uv_maps, None, inputs.tangent)
    reads_colour = {}
    hidden = 0
    for obj in objects:
        if obj.type != "MESH":
            continue
        archive = obj.get(ARCHIVE_PROPERTY) or obj.data.get(MESH_ARCHIVE_PROPERTY)
        if archive in sky_archives:  # the package's sky (placed below) stands in for it
            obj.hide_viewport = obj.hide_render = True
            obj["smo_hidden_for_sky"] = True
            hidden += 1
            continue
        attributes = obj.data.color_attributes
        coloured = (inputs.color in attributes) if inputs.color else len(attributes) > 0
        mesh_source = obj.data.get(SOURCE_MATERIAL_PROPERTY) if len(obj.material_slots) == 1 else None
        for slot in obj.material_slots:
            if slot.material is None:
                continue
            source = (slot.material.get("smo_source_name") or mesh_source or slot.material.get(SOURCE_MATERIAL_PROPERTY)
                      or re.sub(r"\.\d{3}$", "", slot.material.name))
            keys = by_name.get(source)
            name = f"{archive}/{source}" if archive else source  # as reported
            if keys and archive:  # a stage package has many models' materials: only this object's archive's
                keys = [k for k in keys if package["materials"][k]["archive"] == archive] or None
            if not keys:
                missing.add(name)
                continue
            if len(keys) > 1 and name not in reported:
                reported.add(name)
                report(f"{name}: {len(keys)} variants in the package (archives or skin counts: {', '.join(keys)}); using {keys[0]}")
            key = keys[0]
            material = package["materials"][key]
            program_key = str(material["program"])
            if program_key not in reads_colour:
                reads_colour[program_key] = '"aColor"' in json.dumps(package["programs"][program_key])
            variant = (key, coloured or not inputs.standard or not reads_colour[program_key])
            if variant not in built:
                program = package["programs"][program_key]
                title = f"{material['archive']} {material['name']}" + ("" if variant[1] else " (no vertex colour)")
                built[variant] = graph.build_material(title, package, program, material, base_dir, report, lighting, "actor",
                                                      inputs if variant[1] else uncoloured)
                built[variant]["smo_source_name"] = source
                built[variant][SOURCE_MATERIAL_PROPERTY] = source
                # The game material's parameters, which material animations start from (a texture SRT's mode and
                # values can't be read back from its matrix): the importer's record (the Odyssey Toolkit's), else
                # the package's SRTs.
                if PARAMETERS_PROPERTY in slot.material:
                    built[variant][PARAMETERS_PROPERTY] = slot.material[PARAMETERS_PROPERTY]
                elif material.get("parameters"):
                    built[variant][PARAMETERS_PROPERTY] = json.dumps(material["parameters"], sort_keys=True)
            slot.material = built[variant]
            applied += 1
            if built[variant].get("smo_sun_shadow") and (not receivers or receivers[-1] is not obj):
                receivers.append(obj)
    if missing:
        report(f"no package material for: {', '.join(sorted(missing))}")
    if hidden:
        report(f"hid {hidden} meshes of the sky archive ({', '.join(sorted(sky_archives))}): the package's sky replaces them")

    sky_meshes = [m for m in package["meshes"] if m.get("role") == "sky"]
    for old in [o for o in collection.objects if o.get("smo_role") == "sky"]:
        bpy.data.objects.remove(old)
    sky = []
    if sky_meshes:
        data = (base_dir / package["binary"]).read_bytes()
        for mesh_info in sky_meshes:
            material = package["materials"][mesh_info["material"]]
            program = package["programs"][str(material["program"])]
            mesh = build_mesh(mesh_info, data)
            mesh.materials.append(graph.build_material(f"{material['archive']} {material['name']}", package, program, material,
                                                       base_dir, report, lighting, "sky"))
            obj = bpy.data.objects.new(mesh_info["name"].split("/")[-1], mesh)
            obj["smo_role"] = "sky"
            obj.matrix_world = GAME_TO_BLENDER
            collection.objects.link(obj)
            sky.append(obj)
    layers = [o for o in sky_layers if not o.get("smo_hidden_for_sky")]
    if sky or layers:
        place_sky(sky, lighting, scene.camera, collection, layers, sky_scenery)
    if info and receivers:  # an empty light-linking collection would light everything
        sun_shadow_lamp(info, lighting, collection, receivers)
    if info:
        compositor.setup(scene, package, base_dir, lighting, scene.camera, graph.load_image, report)
    elif compositor.remove(scene):
        report("took the stage fog and tone mapping out of the compositor: this package has no stage lighting")
    return applied


def lighting_empty(info, collection):
    """The stage lighting's rotation control: an empty whose world rotation turns the light cubes, the sun and the sky
    (Z only by default, as the game's areas turn their lights; unlock X and Y to tilt). The scene's existing one is
    shared, so actors imported into one scene light together. A child arrow shows the sun's direction."""
    scene = bpy.context.scene
    toward = info["lightToward"]
    blender_toward = Vector((toward[0], -toward[2], toward[1]))
    sun_rotation = Vector((0, 0, 1)).rotation_difference(blender_toward).to_euler()
    empty = next((o for o in scene.objects if o.get("smo_lighting")), None)
    if empty is not None:
        for arrow in empty.children:  # the newest lighting's sun
            if arrow.get("smo_sun_direction"):
                arrow.rotation_euler = sun_rotation
        return empty
    empty = bpy.data.objects.new("SMO Lighting", None)
    empty["smo_lighting"] = True
    empty.empty_display_type = "CIRCLE"
    empty.lock_rotation = (True, True, False)
    collection.objects.link(empty)

    arrow = bpy.data.objects.new("SMO Sun direction", None)
    arrow["smo_sun_direction"] = True
    arrow.empty_display_type = "SINGLE_ARROW"
    arrow.rotation_euler = sun_rotation
    arrow.parent = empty
    arrow.hide_select = True  # shows the sun; rotate SMO Lighting to turn it
    collection.objects.link(arrow)
    return empty


SHADOW_LAMP = "smo_sun_shadow"
SHADOW_RECEIVERS = "SMO Sun Shadow Receivers"
# Sun shadow texels, in game units: about 1/2000 of what receives the shadow, so a single character gets fine shadows
# and a whole stage coarse ones (finer than 10 cm overflows EEVEE's shadow pool on a stage).
SHADOW_TEXEL_RANGE = (0.05, 10.0)
SHADOW_TEXELS_ACROSS = 2000.0
SHADOW_STRENGTH_PROPERTY = "smo_sun_shadow_strength"


def sun_shadow_lamp(info, lighting, collection, receivers):
    """The lamp whose shadow game-shader materials take as the sun's (groups.sun_shadow): a strong sun along the
    game's, turning with the lighting empty, light-linked to receivers only (meshes whose materials take the sun's
    shadow), so other meshes don't see it and EEVEE spends no shadow pages on them. The scene's one lamp is shared
    and gains the new receivers. Its Angle sets how soft the shadows are; its shadow texels follow the size of all
    its receivers (shadow_texel)."""
    scene = bpy.context.scene
    toward = info["lightToward"]
    rotation = Vector((0, 0, 1)).rotation_difference(Vector((toward[0], -toward[2], toward[1]))).to_euler()
    lamp = next((o for o in scene.objects if o.get(SHADOW_LAMP)), None)
    if lamp is None:
        data = bpy.data.lights.new("SMO Sun Shadow", "SUN")
        data.energy = groups.SHADOW_SUN_STRENGTH
        data.angle = math.radians(1.0)
        lamp = bpy.data.objects.new("SMO Sun Shadow", data)
        lamp[SHADOW_LAMP] = True
        lamp.hide_select = True  # turn it with the lighting empty
        collection.objects.link(lamp)
    lamp.parent = lighting
    lamp.matrix_parent_inverse = Matrix.Identity(4)
    lamp.rotation_euler = rotation
    receiving = lamp.light_linking.receiver_collection
    if receiving is None:
        receiving = bpy.data.collections.get(SHADOW_RECEIVERS) or bpy.data.collections.new(SHADOW_RECEIVERS)
        lamp.light_linking.receiver_collection = receiving
    for obj in receivers:
        if receiving.objects.get(obj.name) is None:
            receiving.objects.link(obj)
    unit = float(scene.get(groups.UNIT_PROPERTY, 1.0))
    lamp.data.shadow_maximum_resolution = shadow_texel(receiving.all_objects, unit)
    if groups.SHADOWS_PROPERTY not in scene:
        scene[groups.SHADOWS_PROPERTY] = 1.0
    set_sun_shadows(scene, bool(scene[groups.SHADOWS_PROPERTY]))
    return lamp


def shadow_texel(objects, unit):
    """The sun shadow's texel size (Blender units) for receivers spanning objects' world bounds."""
    corners = [o.matrix_world @ Vector(c) for o in objects if o.type == "MESH" for c in o.bound_box]
    if not corners:
        return SHADOW_TEXEL_RANGE[1] * unit
    extent = (Vector(tuple(max(c[i] for c in corners) for i in range(3)))
              - Vector(tuple(min(c[i] for c in corners) for i in range(3)))).length / unit
    low, high = SHADOW_TEXEL_RANGE
    return min(high, max(low, extent / SHADOW_TEXELS_ACROSS)) * unit


def set_sun_shadows(scene, enabled, strength=None):
    """Turns the game-shader materials' sun shadows on or off (the scene property their shadow groups read, and the
    lamp they measure). While on, the property is the shadows' strength: 1 is as dark as EEVEE measures them, lower
    lifts them toward lit (a driven value, so no shader recompiles). strength, when given, is kept on the scene."""
    if strength is not None:
        scene[SHADOW_STRENGTH_PROPERTY] = min(1.0, max(0.0, float(strength)))
    scene[groups.SHADOWS_PROPERTY] = float(scene.get(SHADOW_STRENGTH_PROPERTY, 1.0)) if enabled else 0.0
    for obj in scene.objects:
        if obj.get(SHADOW_LAMP):
            obj.hide_render = obj.hide_viewport = not enabled
    scene.update_tag()
    if bpy.context.view_layer is not None:
        bpy.context.view_layer.update()  # the shadow groups' drivers, before a script renders


SKY_FOLLOW = "SMO follow camera"
SKY_LAYER = "SMO sky layer"  # an importer's sky object's Child Of constraint, onto the rig
SKY_RIG = "smo_sky_rig"


# How far beyond the distant scenery the sky's layers go, and the sky beyond them.
SKY_LAYER_MARGIN = 1.1
SKY_DOME_MARGIN = 1.05


def place_sky(objects, lighting, camera, collection, layers=(), scenery=()):
    """The sky as the game draws it: behind everything, centred on the camera (it stands for infinitely far away).
    objects are the package's sky meshes; layers an importer's other camera-following sky objects (a stage's cloud
    domes and sun), placed around the origin; scenery its distant scenery, which stays put. The game draws the sky
    pass first, whatever the models' sizes (Mushroom Kingdom's sky dome is smaller than its clouds), so here each
    layer's model is scaled about the camera to start just beyond the scenery, and the sky dome to enclose them all:
    scaled about its centre, a camera-centred model looks the same, only farther. They hang from one rig empty that
    follows the scene's active camera (follow_active_camera) and turns with the lighting empty; the rig shrinks the sky
    to fit within half the camera's far clip when it would reach past it, and with no camera stays at the origin. Sky
    objects cast no shadows."""
    scene = bpy.context.scene
    unit = float(scene.get(groups.UNIT_PROPERTY, 1.0))
    rig = next((o for o in collection.objects if o.get(SKY_RIG)), None)
    if rig is None:
        rig = bpy.data.objects.new("SMO Sky", None)
        rig[SKY_RIG] = True
        rig.empty_display_type = "PLAIN_AXES"
        collection.objects.link(rig)
        rig.constraints.new("COPY_LOCATION").name = SKY_FOLLOW
    rig.parent = lighting
    rig.matrix_parent_inverse = Matrix.Identity(4)
    rig.matrix_basis = Matrix.Identity(4)

    reach = max((_distances(o, _placement(o))[1] for o in scenery), default=0.0)
    groups_by_model = {}
    for obj in layers:
        groups_by_model.setdefault(obj.data.get(MESH_ARCHIVE_PROPERTY) or obj.name, []).append(obj)
    outermost = reach
    for members in groups_by_model.values():
        spans = [_distances(o, _placement(o)) for o in members]
        nearest, farthest = min(n for n, _ in spans), max(f for _, f in spans)
        factor = max(1.0, SKY_LAYER_MARGIN * reach / nearest) if nearest > 0 else 1.0
        outermost = max(outermost, farthest * factor)
        for obj in members:
            child = obj.constraints.get(SKY_LAYER) or obj.constraints.new("CHILD_OF")
            child.name = SKY_LAYER
            child.target = rig
            child.inverse_matrix = Matrix.Scale(factor, 4)  # about the rig: the camera
            obj["smo_sky_layer"] = True

    base = Matrix.Scale(unit, 4) @ GAME_TO_BLENDER
    dome = max((_distances(o, base)[1] for o in objects), default=0.0)
    dome_scale = max(1.0, SKY_DOME_MARGIN * outermost / dome) if dome > 0 else 1.0
    for obj in objects:
        obj.parent = rig
        obj.matrix_parent_inverse = Matrix.Identity(4)
        obj.matrix_basis = Matrix.Scale(dome_scale, 4) @ base
    for obj in (*objects, *layers):
        if hasattr(obj, "visible_shadow"):
            obj.visible_shadow = False
    rig["smo_sky_radius"] = max(dome * dome_scale, outermost, 1e-6)  # the farthest sky vertex from the rig, at scale 1
    follow_active_camera(scene, camera, force=True)


def _placement(obj):
    """obj's world matrix from its parents' transforms, leaving out constraints (the sky layer's own)."""
    matrix = obj.matrix_basis
    while obj.parent is not None:
        matrix = obj.parent.matrix_basis @ obj.matrix_parent_inverse @ matrix
        obj = obj.parent
    return matrix


def _distances(obj, matrix):
    """The nearest and farthest of obj's vertices from the origin under matrix."""
    mesh = obj.data
    count = len(mesh.vertices)
    if count == 0:
        return 0.0, 0.0
    points = np.empty(count * 3, dtype=np.float32)
    mesh.vertices.foreach_get("co", points)
    points = points.reshape(-1, 3) @ np.array(matrix.to_3x3()).T + np.array(matrix.translation)
    lengths = np.sqrt((points * points).sum(axis=1))
    return float(lengths.min()), float(lengths.max())


# The camera (name, far clip) each scene's skies last followed: depsgraph updates with no camera change return at once.
_followed = {}


def follow_active_camera(scene, camera=None, force=False):
    """Moves the scene's sky rigs onto its active camera (or camera): the follow constraint's target, and the scale
    that keeps the sky within half that camera's far clip (game size when it fits). Returns at once when that camera
    hasn't changed since (unless force), so it can run on every depsgraph update of a large scene."""
    camera = camera or scene.camera
    if camera is None or camera.type != "CAMERA":
        return
    state = (camera.name, camera.data.clip_end)
    if not force and _followed.get(scene.name) == state:
        return
    _followed[scene.name] = state
    compositor.retarget_camera(camera)
    for obj in scene.objects:
        if obj.get(SKY_RIG):
            radius = obj.get("smo_sky_radius", 1.0)
            scale = min(1.0, 0.5 * camera.data.clip_end / radius)
        elif obj.get("smo_role") == "sky" and obj.constraints.get(SKY_FOLLOW) is not None:
            # A sky placed before the rig (version 0.6 and earlier): each mesh follows by itself.
            scale = 0.5 * camera.data.clip_end / max(obj.get("smo_sky_radius", 1.0), 1e-6)
        else:
            continue
        follow = obj.constraints.get(SKY_FOLLOW)
        if follow is not None and follow.target is not camera:
            follow.target = camera
        if abs(obj.scale[0] - scale) > 1e-6 * scale:
            obj.scale = (scale, scale, scale)


def sky_radius(collection):
    """The game-size radius of the sky placed in collection (the farthest sky vertex), or None."""
    rig = next((o for o in collection.objects if o.get(SKY_RIG)), None)
    return float(rig["smo_sky_radius"]) if rig is not None else None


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
