"""Shared node groups: engine textures the game samples in ways Blender's nodes can't express directly.

Both samplers take an explicit LOD (as the shader's textureLod) and filter each mip bilinearly in nodes from four
nearest-texel fetches, so the GPU never picks a mip from screen derivatives: the explicit LOD is the only one, and an
equirect seam (where u wraps from 1 to 0) can't drop a row of pixels to the smallest mip. Neighbouring mips blend by
LOD, as trilinear textureLod does. The mips are packed into one atlas image, and only the two mips the LOD falls
between are fetched: one texture binding and 8 fetches per sampler, whatever the chain's length (which keeps EEVEE's
compile time and texture budget down). Image Texture nodes keep alpha, which holds the cube's HDR scale.
"""

import math
from pathlib import Path

import bpy
import numpy as np


class _GroupBuilder:
    def __init__(self, group):
        self.nodes, self.links = group.nodes, group.links

    def math(self, op, a, b=None, c=None, x=0, y=0):
        node = self.nodes.new("ShaderNodeMath")
        node.operation = op
        node.location = (x, y)
        for index, value in ((0, a), (1, b), (2, c)):
            if value is None:
                continue
            if isinstance(value, (int, float)):
                node.inputs[index].default_value = value
            else:
                self.links.new(value, node.inputs[index])
        return node.outputs[0]

    def vector(self, op, a, b, x=0, y=0):
        node = self.nodes.new("ShaderNodeVectorMath")
        node.operation = op
        node.location = (x, y)
        self.links.new(a, node.inputs[0])
        self.links.new(b, node.inputs["Scale"] if op == "SCALE" else node.inputs[1])
        return node.outputs[0]

    def combine(self, u, v, x=0, y=0):
        node = self.nodes.new("ShaderNodeCombineXYZ")
        node.location = (x, y)
        self.links.new(u, node.inputs[0])
        self.links.new(v, node.inputs[1])
        return node.outputs[0]

    def lerp(self, a, b, t, x, y):
        return self.vector("ADD", a, self.vector("SCALE", self.vector("SUBTRACT", b, a, x, y), t, x + 100, y), x + 200, y)

    def lerp_scalar(self, a, b, t, x, y):
        return self.math("ADD", a, self.math("MULTIPLY", self.math("SUBTRACT", b, a, None, x, y), t, None, x + 100, y), None, x + 200, y)

    def bilinear(self, image, u, v, wrap_u, top):
        """Bilinear sample of one image at (u, v) from four nearest-texel fetches. v always stays inside the first and
        last rows; u wraps (REPEAT) when wrap_u, else it is clamped the same way. Returns (color, alpha) sockets."""
        width, height = image.size
        if not wrap_u:
            u = self.math("MINIMUM", self.math("MAXIMUM", u, 0.5 / width, None, 0, top), 1 - 0.5 / width, None, 100, top)
        v = self.math("MINIMUM", self.math("MAXIMUM", v, 0.5 / height, None, 0, top - 60), 1 - 0.5 / height, None, 100, top - 60)
        # Texel space: t = uv * size - 0.5; fetch floor(t) + {0, 1} + 0.5, weighted by fract(t).
        tx = self.math("MULTIPLY_ADD", u, float(width), -0.5, 150, top)
        ty = self.math("MULTIPLY_ADD", v, float(height), -0.5, 150, top - 60)
        x0 = self.math("FLOOR", tx, None, None, 300, top)
        y0 = self.math("FLOOR", ty, None, None, 300, top - 60)
        fx = self.math("SUBTRACT", tx, x0, None, 450, top)
        fy = self.math("SUBTRACT", ty, y0, None, 450, top - 60)
        samples = []
        for k, (dx, dy) in enumerate(((0, 0), (1, 0), (0, 1), (1, 1))):
            sx = self.math("DIVIDE", self.math("ADD", x0, dx + 0.5, None, 450, top - 120 - k * 50), float(width), None, 550, top - 120 - k * 50)
            sy = self.math("DIVIDE", self.math("ADD", y0, dy + 0.5, None, 450, top - 320 - k * 50), float(height), None, 550, top - 320 - k * 50)
            tex = self.nodes.new("ShaderNodeTexImage")
            tex.image = image
            tex.interpolation = "Closest"
            tex.extension = "REPEAT" if wrap_u else "EXTEND"
            tex.location = (850, top - k * 200)
            self.links.new(self.combine(sx, sy, 700, top - k * 200), tex.inputs["Vector"])
            samples.append(tex)
        color = self.lerp(self.lerp(samples[0].outputs["Color"], samples[1].outputs["Color"], fx, 1100, top),
                          self.lerp(samples[2].outputs["Color"], samples[3].outputs["Color"], fx, 1100, top - 150), fy, 1400, top)
        alpha = self.lerp_scalar(self.lerp_scalar(samples[0].outputs["Alpha"], samples[1].outputs["Alpha"], fx, 1100, top - 300),
                                 self.lerp_scalar(samples[2].outputs["Alpha"], samples[3].outputs["Alpha"], fx, 1100, top - 450), fy, 1400, top - 300)
        return color, alpha

    def atlas_bilinear(self, atlas, base_width, base_height, u, v, mip, wrap_u, top):
        """bilinear() on mip `mip` (a socket) of a mip atlas: mip m is (W, H)·2^−m texels, its rows starting at
        H·(2 − 2^(1−m)) from the bottom. u wraps within the mip (or clamps), v clamps; the four fetches are nearest
        texels of the atlas, so its mips never bleed into each other. Returns (color, alpha) sockets."""
        atlas_width, atlas_height = atlas.size
        # Sizes and offset rounded to whole texels: the GPU's pow() is approximate (256.00002 would leave column 256
        # unwrapped, one past the mip).
        scale = self.math("POWER", 0.5, mip, None, -300, top)
        width = self.math("ROUND", self.math("MULTIPLY", scale, float(base_width), None, -150, top), None, None, -50, top)
        height = self.math("ROUND", self.math("MULTIPLY", scale, float(base_height), None, -150, top - 60), None, None, -50, top - 60)
        offset = self.math("ROUND", self.math("MULTIPLY", self.math("SUBTRACT", 2.0, self.math("MULTIPLY", scale, 2.0, None, -150, top - 120), None, 0, top - 120),
                                              float(base_height), None, 150, top - 120), None, None, 250, top - 120)
        last_x = self.math("SUBTRACT", width, 1.0, None, 0, top)
        last_y = self.math("SUBTRACT", height, 1.0, None, 0, top - 60)
        # Texel space, as bilinear(): t = uv · size − 0.5, v (and u when not wrapping) kept to the first and last texels.
        tx = self.math("MULTIPLY_ADD", u, width, -0.5, 150, top)
        if not wrap_u:
            tx = self.math("MINIMUM", self.math("MAXIMUM", tx, 0.0, None, 300, top + 60), last_x, None, 450, top + 60)
        ty = self.math("MINIMUM", self.math("MAXIMUM", self.math("MULTIPLY_ADD", v, height, -0.5, 150, top - 60), 0.0, None, 300, top - 60),
                       last_y, None, 450, top - 60)
        x0 = self.math("FLOOR", tx, None, None, 600, top)
        y0 = self.math("FLOOR", ty, None, None, 600, top - 60)
        fx = self.math("SUBTRACT", tx, x0, None, 750, top)
        fy = self.math("SUBTRACT", ty, y0, None, 750, top - 60)
        x1 = self.math("ADD", x0, 1.0, None, 750, top - 120)
        if wrap_u:
            x0 = self.math("WRAP", x0, width, 0.0, 900, top)
            x1 = self.math("WRAP", x1, width, 0.0, 900, top - 120)
        else:
            x1 = self.math("MINIMUM", x1, last_x, None, 900, top - 120)
        y1 = self.math("MINIMUM", self.math("ADD", y0, 1.0, None, 750, top - 180), last_y, None, 900, top - 180)
        samples = []
        for k, (x, y) in enumerate(((x0, y0), (x1, y0), (x0, y1), (x1, y1))):
            sx = self.math("DIVIDE", self.math("ADD", x, 0.5, None, 1050, top - k * 100), float(atlas_width), None, 1200, top - k * 100)
            sy = self.math("DIVIDE", self.math("ADD", self.math("ADD", y, offset, None, 1050, top - 50 - k * 100), 0.5, None, 1100, top - 50 - k * 100),
                           float(atlas_height), None, 1200, top - 50 - k * 100)
            tex = self.nodes.new("ShaderNodeTexImage")
            tex.image = atlas
            tex.interpolation = "Closest"
            tex.extension = "EXTEND"
            tex.location = (1500, top - k * 200)
            self.links.new(self.combine(sx, sy, 1350, top - k * 200), tex.inputs["Vector"])
            samples.append(tex)
        color = self.lerp(self.lerp(samples[0].outputs["Color"], samples[1].outputs["Color"], fx, 1750, top),
                          self.lerp(samples[2].outputs["Color"], samples[3].outputs["Color"], fx, 1750, top - 150), fy, 2050, top)
        alpha = self.lerp_scalar(self.lerp_scalar(samples[0].outputs["Alpha"], samples[1].outputs["Alpha"], fx, 1750, top - 300),
                                 self.lerp_scalar(samples[2].outputs["Alpha"], samples[3].outputs["Alpha"], fx, 1750, top - 450), fy, 2050, top - 300)
        return color, alpha

    def atlas_chain(self, atlas, base_size, mips, u, v, lod_socket, wrap_u):
        """mip_chain() from a mip atlas: only the two mips the LOD falls between are fetched (the others' weights are
        0): floor(lod) and the next, blended by fract(lod). Returns (color, alpha)."""
        lod = self.math("MINIMUM", self.math("MAXIMUM", lod_socket, 0.0, None, -900, -400), float(mips - 1), None, -750, -400)
        low = self.math("FLOOR", lod, None, None, -600, -400)
        high = self.math("MINIMUM", self.math("ADD", low, 1.0, None, -600, -500), float(mips - 1), None, -450, -500)
        blend = self.math("SUBTRACT", lod, low, None, -450, -400)
        color0, alpha0 = self.atlas_bilinear(atlas, *base_size, u, v, low, wrap_u, 600)
        color1, alpha1 = self.atlas_bilinear(atlas, *base_size, u, v, high, wrap_u, -400)
        return self.lerp(color0, color1, blend, 2400, 300), self.lerp_scalar(alpha0, alpha1, blend, 2400, 0)

    def mip_chain(self, images, u, v, lod_socket, wrap_u):
        """Sum over mips of bilinear(mip) * max(0, 1 - |lod - mip|), LOD clamped to the chain. Returns (color, alpha)."""
        lod = self.math("MINIMUM", self.math("MAXIMUM", lod_socket, 0.0, None, -500, -400), float(len(images) - 1), None, -350, -400)
        color_sum = alpha_sum = None
        for mip, image in enumerate(images):
            top = 600 - mip * 900
            color, alpha = self.bilinear(image, u, v, wrap_u, top)
            distance = self.math("ABSOLUTE", self.math("SUBTRACT", lod, float(mip), None, 1300, top - 600), None, None, 1400, top - 600)
            weight = self.math("MAXIMUM", self.math("SUBTRACT", 1.0, distance, None, 1500, top - 600), 0.0, None, 1600, top - 600)
            scaled = self.vector("SCALE", color, weight, 1750, top)
            alpha = self.math("MULTIPLY", alpha, weight, None, 1750, top - 300)
            if color_sum is None:
                color_sum, alpha_sum = scaled, alpha
            else:
                color_sum = self.vector("ADD", color_sum, scaled, 1950, top)
                alpha_sum = self.math("ADD", alpha_sum, alpha, None, 1950, top - 300)
        return color_sum, alpha_sum


def mip_atlas(images):
    """A mip chain as one image, mip m's rows above mip m − 1's (from the bottom), left-aligned: one texture binding
    instead of one per mip (EEVEE allows about 29 per material). Written next to mip 0 as <name>_atlas.png / .exr and
    loaded from there (rebuilt when older than the mips), so it saves with the .blend like the other package images.
    None when the chain doesn't halve exactly."""
    width, height = images[0].size
    if any(tuple(im.size) != (max(1, width >> m), max(1, height >> m)) for m, im in enumerate(images)) or height >> (len(images) - 1) == 0:
        return None
    source = Path(bpy.path.abspath(images[0].filepath))
    is_float = images[0].is_float
    path = source.with_name(source.stem.rsplit("_mip", 1)[0] + "_atlas" + (".exr" if is_float else ".png"))
    newest = max(Path(bpy.path.abspath(im.filepath)).stat().st_mtime for im in images)
    if not path.exists() or path.stat().st_mtime < newest:
        rows = 2 * height  # the mips take H·(2 − 2^(1−n)); padded to 2H, a power of two when the mips are
        buffer = np.zeros((rows, width, 4), np.float32)
        row = 0
        for im in images:
            w, h = im.size
            pixels = np.empty(w * h * 4, np.float32)
            im.pixels.foreach_get(pixels)
            buffer[row:row + h, :w] = pixels.reshape(h, w, 4)
            row += h
        atlas = bpy.data.images.new(path.stem, width, rows, alpha=True, float_buffer=is_float)
        atlas.colorspace_settings.name = "Non-Color"
        atlas.alpha_mode = "CHANNEL_PACKED"
        atlas.pixels.foreach_set(buffer.ravel())
        atlas.filepath_raw = str(path)
        atlas.file_format = "OPEN_EXR" if is_float else "PNG"
        if is_float:
            atlas.use_half_precision = False
        atlas.save()
        bpy.data.images.remove(atlas)
    atlas = bpy.data.images.load(str(path), check_existing=True)
    atlas.colorspace_settings.name = "Non-Color"
    atlas.alpha_mode = "CHANNEL_PACKED"
    return atlas


def _sample_mips(builder, images, u, v, lod, wrap_u):
    """The mip chain's sample at an explicit LOD: from its atlas (8 fetches, one image), or mip by mip when it has no
    atlas (4 fetches and one image per mip)."""
    atlas = mip_atlas(images)
    if atlas is None:
        return builder.mip_chain(images, u, v, lod, wrap_u)
    return builder.atlas_chain(atlas, images[0].size[:], len(images), u, v, lod, wrap_u)


def _new_group(name, input_kind):
    group = bpy.data.node_groups.new(name, "ShaderNodeTree")
    group.interface.new_socket(name="Vector", in_out="INPUT", socket_type=input_kind)
    group.interface.new_socket(name="LOD", in_out="INPUT", socket_type="NodeSocketFloat")
    group.interface.new_socket(name="Color", in_out="OUTPUT", socket_type="NodeSocketColor")
    group.interface.new_socket(name="Alpha", in_out="OUTPUT", socket_type="NodeSocketFloat")
    inputs = group.nodes.new("NodeGroupInput")
    inputs.location = (-1200, 0)
    outputs = group.nodes.new("NodeGroupOutput")
    outputs.location = (2200, 0)
    return group, inputs, outputs


def cube_sampler(name, images):
    """A cube texture exported as equirect mips: inputs Vector (GL-convention direction) and LOD, outputs Color and
    Alpha."""
    group = bpy.data.node_groups.get(name)
    if group is not None:
        return group
    group, inputs, outputs = _new_group(name, "NodeSocketVector")
    b = _GroupBuilder(group)
    # Blender's equirect layout: u = atan2(y, -x) / 2pi + 0.5, v = atan2(z, |xy|) / pi + 0.5.
    split = group.nodes.new("ShaderNodeSeparateXYZ")
    split.location = (-1000, 0)
    group.links.new(inputs.outputs["Vector"], split.inputs[0])
    x, y, z = split.outputs
    u = b.math("MULTIPLY_ADD", b.math("ARCTAN2", y, b.math("MULTIPLY", x, -1.0, None, -800, 150), None, -650, 150),
               1 / (2 * math.pi), 0.5, -500, 150)
    xy = b.math("SQRT", b.math("ADD", b.math("MULTIPLY", x, x, None, -800, -50), b.math("MULTIPLY", y, y, None, -800, -150), None, -650, -100), None, None, -500, -100)
    v = b.math("MULTIPLY_ADD", b.math("ARCTAN2", z, xy, None, -350, -100), 1 / math.pi, 0.5, -200, -100)
    color, alpha = _sample_mips(b, images, u, v, inputs.outputs["LOD"], wrap_u=True)
    group.links.new(color, outputs.inputs["Color"])
    group.links.new(alpha, outputs.inputs["Alpha"])
    return group


def _axes(nodes, links, socket, game_to_blender, x, y=0):
    """Game (Y-up) ↔ Blender (Z-up), as our imported objects' +90° X rotation: (x, y, z) → (x, −z, y) and back."""
    split = nodes.new("ShaderNodeSeparateXYZ")
    split.location = (x, y)
    links.new(socket, split.inputs[0])
    negate = nodes.new("ShaderNodeMath")
    negate.operation = "MULTIPLY"
    negate.inputs[1].default_value = -1.0
    negate.location = (x + 150, y - 100)
    join = nodes.new("ShaderNodeCombineXYZ")
    join.location = (x + 300, y)
    join.label = "Game → Blender axes" if game_to_blender else "Blender → game axes"
    links.new(split.outputs[0], join.inputs[0])
    if game_to_blender:
        links.new(split.outputs[2], negate.inputs[0])
        links.new(negate.outputs[0], join.inputs[1])
        links.new(split.outputs[1], join.inputs[2])
    else:
        links.new(split.outputs[2], join.inputs[1])
        links.new(split.outputs[1], negate.inputs[0])
        links.new(negate.outputs[0], join.inputs[2])
    return join.outputs[0]


def _vector_group(name):
    group = bpy.data.node_groups.new(name, "ShaderNodeTree")
    group.interface.new_socket(name="Vector", in_out="INPUT", socket_type="NodeSocketVector")
    group.interface.new_socket(name="Vector", in_out="OUTPUT", socket_type="NodeSocketVector")
    inputs = group.nodes.new("NodeGroupInput")
    inputs.location = (-800, 0)
    outputs = group.nodes.new("NodeGroupOutput")
    outputs.location = (800, 0)
    return group, inputs, outputs


UNIT_PROPERTY = "smo_game_unit"
# Sun shadows: the scene property that turns them on (1) or off (0), and the strength of the light-linked sun whose
# shadow the materials measure (strong, so the world and other lights barely register next to it).
SHADOWS_PROPERTY = "smo_sun_shadows"
SHADOW_SUN_STRENGTH = 10000.0


def game_space(to_game, point, scene):
    """Blender world ↔ game world, the space every generated graph works in: the axis swap, and for points the game
    unit (Blender units per game unit, the scene's smo_game_unit property, 1 for our own imports; another importer may
    scale the game's centimetres down). Shared by every material, so the scene's one value sets them all."""
    name = f"SMO {'World → Game' if to_game else 'Game → World'}{' (point)' if point else ''}"
    group = bpy.data.node_groups.get(name)
    if group is not None:
        return group
    group, inputs, outputs = _vector_group(name)
    nodes, links = group.nodes, group.links
    socket = inputs.outputs[0]
    if point:
        unit = nodes.new("ShaderNodeValue")
        unit.name = unit.label = "Game unit (Blender units per game unit)"
        unit.location = (-600, -250)
        unit.outputs[0].default_value = float(scene.get(UNIT_PROPERTY, 1.0)) if scene is not None else 1.0
        if scene is not None:
            curve = unit.outputs[0].driver_add("default_value")
            curve.driver.type = "AVERAGE"
            variable = curve.driver.variables.new()
            variable.type = "SINGLE_PROP"
            variable.targets[0].id_type = "SCENE"
            variable.targets[0].id = scene
            variable.targets[0].data_path = f'["{UNIT_PROPERTY}"]'
        scale = nodes.new("ShaderNodeVectorMath")
        scale.operation = "DIVIDE" if to_game else "MULTIPLY"
        scale.location = (-400, 0) if to_game else (400, 0)
        combine = nodes.new("ShaderNodeCombineXYZ")
        combine.location = (-400, -250)
        for i in range(3):
            links.new(unit.outputs[0], combine.inputs[i])
    if to_game:
        if point:
            links.new(socket, scale.inputs[0])
            links.new(combine.outputs[0], scale.inputs[1])
            socket = scale.outputs[0]
        socket = _axes(nodes, links, socket, False, -100)
    else:
        socket = _axes(nodes, links, socket, True, -500)
        if point:
            links.new(socket, scale.inputs[0])
            links.new(combine.outputs[0], scale.inputs[1])
            socket = scale.outputs[0]
    links.new(socket, outputs.inputs[0])
    return group


def lighting_frame(to_lighting, empty):
    """Converts a game-space direction to or from the lighting frame: the baked lighting's world, turned by the
    rotation of the lighting empty. "SMO To Lighting" undoes the empty's rotation (game → Blender axes, rotate back,
    → game axes); "SMO From Lighting" applies it. With the empty unrotated both are the identity; a rotated empty turns
    all of the lighting: light cubes, the sun, the fog's sky tint. The empty's world rotation drives the Vector Rotate
    node (no Python expression, so it works without auto-run scripts)."""
    name = "SMO To Lighting" if to_lighting else "SMO From Lighting"
    group = bpy.data.node_groups.get(name)
    if group is None:
        group, inputs, outputs = _vector_group(name)
        nodes, links = group.nodes, group.links
        rotate = nodes.new("ShaderNodeVectorRotate")
        rotate.name = "Lighting rotation"
        rotate.label = "Lighting rotation (driven by the lighting empty)"
        rotate.rotation_type = "EULER_XYZ"
        rotate.invert = to_lighting
        rotate.location = (0, 0)
        links.new(_axes(nodes, links, inputs.outputs[0], True, -600), rotate.inputs["Vector"])
        links.new(_axes(nodes, links, rotate.outputs[0], False, 250), outputs.inputs[0])
    _drive_rotation(group.nodes["Lighting rotation"].inputs["Rotation"], empty)
    return group


def _drive_rotation(socket, empty):
    """Drives each component of socket from the empty's world-space Euler rotation."""
    for index, channel in enumerate(("ROT_X", "ROT_Y", "ROT_Z")):
        curve = socket.driver_add("default_value", index)
        driver = curve.driver
        driver.type = "AVERAGE"
        variable = driver.variables[0] if driver.variables else driver.variables.new()
        variable.name = "rotation"
        variable.type = "TRANSFORMS"
        target = variable.targets[0]
        target.id = empty
        target.transform_type = channel
        target.rotation_mode = "XYZ"
        target.transform_space = "WORLD_SPACE"


def deferred_sun(name="SMO Deferred Sun"):
    """The game's deferred directional light (alDeferredShading, as Odyssey Particle Studio runs it: no GGX specular,
    no SSAO, fog in its own pass): from the G-buffer channels, Color = clamp(light colour × albedo × saturate(N·L) / π
    × shadow, 0, 2048), added to the light buffer. Albedo is base × (1 − metal) × (1 − F0), F0 = mix(0.04, base, metal),
    with base rounded to 8 bits as the G-buffer stores it. N·L is taken in world space (the same as in view space).
    Inputs: Base Color, Metalness, Normal (world), Light Toward (world), Light Color, Shadow (1 = lit)."""
    group = bpy.data.node_groups.get(name)
    if group is not None:
        return group
    group = bpy.data.node_groups.new(name, "ShaderNodeTree")
    for socket_name, kind, default in (("Base Color", "NodeSocketColor", (1, 1, 1, 1)), ("Metalness", "NodeSocketFloat", 0.0),
                                       ("Normal", "NodeSocketVector", (0, 0, 1)), ("Light Toward", "NodeSocketVector", (0, 1, 0)),
                                       ("Light Color", "NodeSocketColor", (1, 1, 1, 1)), ("Shadow", "NodeSocketFloat", 1.0)):
        item = group.interface.new_socket(name=socket_name, in_out="INPUT", socket_type=kind)
        item.default_value = default
    group.interface.new_socket(name="Color", in_out="OUTPUT", socket_type="NodeSocketColor")
    b = _GroupBuilder(group)
    nodes, links = group.nodes, group.links
    inputs = nodes.new("NodeGroupInput")
    inputs.location = (-900, 0)
    outputs = nodes.new("NodeGroupOutput")
    outputs.location = (1300, 0)
    i = inputs.outputs

    def vec(op, a, b_=None, x=0, y=0, scale=None):
        node = nodes.new("ShaderNodeVectorMath")
        node.operation = op
        node.location = (x, y)
        for index, value in ((0, a), (1, b_)):
            if value is None:
                continue
            if isinstance(value, tuple):
                node.inputs[index].default_value = value
            else:
                links.new(value, node.inputs[index])
        if isinstance(scale, float):
            node.inputs["Scale"].default_value = scale
        elif scale is not None:
            links.new(scale, node.inputs["Scale"])
        return node.outputs[1] if op in ("DOT_PRODUCT", "LENGTH") else node.outputs[0]

    # base rounded to 8 bits: floor(saturate(base) · 255 + 0.5) / 255
    base = vec("MINIMUM", vec("MAXIMUM", i["Base Color"], (0, 0, 0), -700, 200), (1, 1, 1), -550, 200)
    base = vec("DIVIDE", vec("FLOOR", vec("ADD", vec("SCALE", base, None, -400, 200, scale=255.0), (0.5, 0.5, 0.5), -250, 200), None, -100, 200), (255, 255, 255), 50, 200)
    base.node.label = "Base colour as the G-buffer stores it (8 bits)"
    # F0 = 0.04 + (base − 0.04) · metal; albedo = base · (1 − metal) · (1 − F0)
    f0 = vec("ADD", vec("SCALE", vec("SUBTRACT", base, (0.04, 0.04, 0.04), 200, 100), None, 350, 100, scale=i["Metalness"]), (0.04, 0.04, 0.04), 500, 100)
    one_minus_metal = b.math("SUBTRACT", 1.0, i["Metalness"], None, 200, 300)
    albedo = vec("MULTIPLY", vec("SCALE", base, None, 350, 300, scale=one_minus_metal), vec("SUBTRACT", (1, 1, 1), f0, 650, 100), 800, 200)
    albedo.node.label = "Albedo"
    # saturate(N·L) / π
    n_l = vec("DOT_PRODUCT", vec("NORMALIZE", i["Normal"], None, -700, -200), vec("NORMALIZE", i["Light Toward"], None, -700, -350), -500, -250)
    saturated = b.math("ADD", n_l, 0.0, None, -350, -250)
    saturated.node.use_clamp = True
    diffuse = b.math("MULTIPLY", saturated, 1 / math.pi, None, -200, -250)
    diffuse.node.label = "saturate(N·L) / π"
    intensity = b.math("MULTIPLY", diffuse, i["Shadow"], None, 0, -250)
    colour = vec("SCALE", vec("MULTIPLY", i["Light Color"], albedo, 950, 0), None, 1100, 0, scale=intensity)
    colour = vec("MINIMUM", vec("MAXIMUM", colour, (0, 0, 0), 1150, -150), (2048, 2048, 2048), 1150, -300)
    links.new(colour, outputs.inputs["Color"])
    return group


def sphere_sampler(name, images):
    """A 2D light map with explicit LOD (the material sphere map): inputs Vector (Blender UV, already flipped from the
    game's) and LOD, outputs Color and Alpha. Edges clamp, as the studio's sampler does."""
    group = bpy.data.node_groups.get(name)
    if group is not None:
        return group
    group, inputs, outputs = _new_group(name, "NodeSocketVector")
    b = _GroupBuilder(group)
    split = group.nodes.new("ShaderNodeSeparateXYZ")
    split.location = (-1000, 0)
    group.links.new(inputs.outputs["Vector"], split.inputs[0])
    color, alpha = _sample_mips(b, images, split.outputs[0], split.outputs[1], inputs.outputs["LOD"], wrap_u=False)
    group.links.new(color, outputs.inputs["Color"])
    group.links.new(alpha, outputs.inputs["Alpha"])
    return group


def sun_shadow(scene, name="SMO Sun Shadow"):
    """The game's sun shadow, from EEVEE's: a white diffuse surface lit only by the SMO Sun Shadow lamp (strong and
    light-linked to the game-shader objects, shining along the game's sun), through Shader to RGB, divided by what it
    would be unshadowed (strength · N·L / π) and clamped to 0..1. Emission materials receive no shadows, so this is
    how they get one. Input: Light Toward (game space, the deferred sun's). Output: Shadow (1 = lit), 1 everywhere
    while the scene's smo_sun_shadows property is 0 (a driven value: switching needs no shader recompile). EEVEE only."""
    group = bpy.data.node_groups.get(name)
    if group is not None:
        return group
    group = bpy.data.node_groups.new(name, "ShaderNodeTree")
    item = group.interface.new_socket(name="Light Toward", in_out="INPUT", socket_type="NodeSocketVector")
    item.default_value = (0, 1, 0)
    group.interface.new_socket(name="Shadow", in_out="OUTPUT", socket_type="NodeSocketFloat")
    b = _GroupBuilder(group)
    nodes, links = group.nodes, group.links
    inputs = nodes.new("NodeGroupInput")
    inputs.location = (-900, 0)
    outputs = nodes.new("NodeGroupOutput")
    outputs.location = (900, 0)

    diffuse = nodes.new("ShaderNodeBsdfDiffuse")
    diffuse.location = (-600, 300)
    diffuse.inputs["Color"].default_value = (1, 1, 1, 1)
    measured = nodes.new("ShaderNodeShaderToRGB")
    measured.location = (-400, 300)
    measured.label = "EEVEE's lit diffuse (the shadow sun)"
    links.new(diffuse.outputs[0], measured.inputs[0])
    grey = nodes.new("ShaderNodeRGBToBW")
    grey.location = (-200, 300)
    links.new(measured.outputs["Color"], grey.inputs[0])

    to_world = nodes.new("ShaderNodeGroup")
    to_world.node_tree = game_space(False, False, scene)
    to_world.location = (-700, -100)
    links.new(inputs.outputs["Light Toward"], to_world.inputs[0])
    toward = nodes.new("ShaderNodeVectorMath")
    toward.operation = "NORMALIZE"
    toward.location = (-500, -100)
    links.new(to_world.outputs[0], toward.inputs[0])
    geometry = nodes.new("ShaderNodeNewGeometry")
    geometry.location = (-500, -300)
    dot = nodes.new("ShaderNodeVectorMath")
    dot.operation = "DOT_PRODUCT"
    dot.location = (-300, -150)
    links.new(geometry.outputs["Normal"], dot.inputs[0])
    links.new(toward.outputs[0], dot.inputs[1])
    expected = b.math("MULTIPLY", dot.outputs["Value"], SHADOW_SUN_STRENGTH / math.pi, None, -100, -150)
    expected.node.label = "Unshadowed: strength · N·L / π"
    expected = b.math("MAXIMUM", expected, 1e-6, None, 100, -150)
    ratio = b.math("DIVIDE", grey.outputs[0], expected, None, 300, 100)
    ratio.node.use_clamp = True
    ratio.node.label = "Shadow (1 = lit)"

    enabled = nodes.new("ShaderNodeValue")
    enabled.name = enabled.label = "Sun shadows on (scene smo_sun_shadows)"
    enabled.location = (300, -200)
    enabled.outputs[0].default_value = float(scene.get(SHADOWS_PROPERTY, 1.0)) if scene is not None else 1.0
    if scene is not None:
        curve = enabled.outputs[0].driver_add("default_value")
        curve.driver.type = "AVERAGE"
        variable = curve.driver.variables.new()
        variable.type = "SINGLE_PROP"
        variable.targets[0].id_type = "SCENE"
        variable.targets[0].id = scene
        variable.targets[0].data_path = f'["{SHADOWS_PROPERTY}"]'
    # 1 − on · (1 − ratio)
    shadow = b.math("SUBTRACT", 1.0, b.math("MULTIPLY", enabled.outputs[0], b.math("SUBTRACT", 1.0, ratio, None, 500, 0), None, 650, 0),
                    None, 800, 0)
    links.new(shadow, outputs.inputs["Shadow"])
    return group
