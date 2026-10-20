"""Shared node groups: engine textures the game samples in ways Blender's nodes can't express directly.

Both samplers take an explicit LOD (as the shader's textureLod) and filter each mip bilinearly in nodes from four
nearest-texel fetches, so the GPU never picks a mip from screen derivatives: the explicit LOD is the only one, and an
equirect seam (where u wraps from 1 to 0) can't drop a row of pixels to the smallest mip. Neighbouring mips blend by
LOD, as trilinear textureLod does. Image Texture nodes keep alpha, which holds the cube's HDR scale.
"""

import math

import bpy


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
    color, alpha = b.mip_chain(images, u, v, inputs.outputs["LOD"], wrap_u=True)
    group.links.new(color, outputs.inputs["Color"])
    group.links.new(alpha, outputs.inputs["Alpha"])
    return group


def lighting_frame(to_lighting, empty):
    """Converts a direction between object space (game axes, as the traces use it) and the lighting frame: the baked
    lighting's world, turned by the rotation of the lighting empty. "SMO To Lighting" takes an object-space direction
    (object → world, undo the empty's rotation, Blender Z-up → game Y-up); "SMO From Lighting" does the reverse. With
    the empty unrotated and the object stood up as imported, both are the identity, so a rotated actor keeps the scene's
    lighting and a rotated empty turns all of it: light cubes, the sun, the fog's sky tint. The empty's world rotation
    drives the Vector Rotate node (no Python expression, so it works without auto-run scripts)."""
    name = "SMO To Lighting" if to_lighting else "SMO From Lighting"
    group = bpy.data.node_groups.get(name)
    if group is None:
        group = bpy.data.node_groups.new(name, "ShaderNodeTree")
        group.interface.new_socket(name="Vector", in_out="INPUT", socket_type="NodeSocketVector")
        group.interface.new_socket(name="Vector", in_out="OUTPUT", socket_type="NodeSocketVector")
        nodes, links = group.nodes, group.links
        inputs = nodes.new("NodeGroupInput")
        inputs.location = (-800, 0)
        outputs = nodes.new("NodeGroupOutput")
        outputs.location = (800, 0)

        def transform(socket, convert_from, convert_to, x):
            node = nodes.new("ShaderNodeVectorTransform")
            node.vector_type, node.convert_from, node.convert_to = "VECTOR", convert_from, convert_to
            node.location = (x, 0)
            links.new(socket, node.inputs[0])
            return node.outputs[0]

        def axes(socket, game_to_blender, x):
            """Game (Y-up) ↔ Blender (Z-up), as the imported objects' +90° X rotation: (x, y, z) → (x, −z, y) and back."""
            split = nodes.new("ShaderNodeSeparateXYZ")
            split.location = (x, 0)
            links.new(socket, split.inputs[0])
            negate = nodes.new("ShaderNodeMath")
            negate.operation = "MULTIPLY"
            negate.inputs[1].default_value = -1.0
            negate.location = (x + 150, -100)
            join = nodes.new("ShaderNodeCombineXYZ")
            join.location = (x + 300, 0)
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

        rotate = nodes.new("ShaderNodeVectorRotate")
        rotate.name = "Lighting rotation"
        rotate.label = "Lighting rotation (driven by the lighting empty)"
        rotate.rotation_type = "EULER_XYZ"
        rotate.invert = to_lighting
        if to_lighting:
            rotate.location = (-200, 0)
            links.new(transform(inputs.outputs[0], "OBJECT", "WORLD", -500), rotate.inputs["Vector"])
            links.new(axes(rotate.outputs[0], False, 50), outputs.inputs[0])
        else:
            rotate.location = (0, 0)
            links.new(axes(inputs.outputs[0], True, -600), rotate.inputs["Vector"])
            links.new(transform(rotate.outputs[0], "WORLD", "OBJECT", 300), outputs.inputs[0])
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


def _value(nodes, label, value, x, y):
    """A labelled Value node: a parameter shared by every material using the group."""
    node = nodes.new("ShaderNodeValue")
    node.label = label
    node.outputs[0].default_value = value
    node.location = (x, y)
    return node.outputs[0]


def _rgb(nodes, label, colour, x, y):
    node = nodes.new("ShaderNodeRGB")
    node.label = label
    node.outputs[0].default_value = tuple(colour[:3]) + (1.0,)
    node.location = (x, y)
    return node.outputs[0]


def fog(name, fog_param, y_fog_param, height_fog, elevation, sky_images, empty=None):
    """The game's fog (alRenderFog, or the same maths inside alDeferredShading), applied to a colour: distance fog
    from the view depth, height fog from the world height (off unless enabled, as in the studio), mixed (blend type 0)
    and tinted by the stage cube in the view direction when the preset applies the sky (turned with the lighting
    empty, when given). Out = fog · (1 − T) + colour · T. The fog parameters are labelled Value/RGB nodes inside (shared
    by every material of the package)."""
    group = bpy.data.node_groups.get(name)
    if group is not None:
        return group
    group = bpy.data.node_groups.new(name, "ShaderNodeTree")
    group.interface.new_socket(name="Color", in_out="INPUT", socket_type="NodeSocketColor")
    group.interface.new_socket(name="Color", in_out="OUTPUT", socket_type="NodeSocketColor")
    b = _GroupBuilder(group)
    nodes, links = group.nodes, group.links
    inputs = nodes.new("NodeGroupInput")
    inputs.location = (-1400, 400)
    outputs = nodes.new("NodeGroupOutput")
    outputs.location = (1800, 0)

    def vec(op, a, c=None, x=0, y=0):
        node = nodes.new("ShaderNodeVectorMath")
        node.operation = op
        node.location = (x, y)
        links.new(a, node.inputs[0])
        if isinstance(c, tuple):
            node.inputs[1].default_value = c
        elif c is not None:
            links.new(c, node.inputs[1])
        return node.outputs[0]

    def transform(socket, convert_from, convert_to, kind, x, y):
        node = nodes.new("ShaderNodeVectorTransform")
        node.vector_type, node.convert_from, node.convert_to = kind, convert_from, convert_to
        node.location = (x, y)
        links.new(socket, node.inputs[0])
        return node.outputs[0]

    def split(socket, x, y):
        node = nodes.new("ShaderNodeSeparateXYZ")
        node.location = (x, y)
        links.new(socket, node.inputs[0])
        return node.outputs

    def saturate(socket, x, y):
        out = b.math("ADD", socket, 0.0, None, x, y)
        out.node.use_clamp = True
        return out

    def intensity(distance, slope, maximum, x, y):
        """clamp01(clamp01(1 − 2^(−slope · 0.001 · distance)) · max)"""
        power = b.math("MULTIPLY", distance, b.math("MULTIPLY", slope, -0.001, None, x, y - 60), None, x + 150, y)
        return saturate(b.math("MULTIPLY", saturate(b.math("SUBTRACT", 1.0, b.math("POWER", 2.0, power, None, x + 300, y), None, x + 450, y), x + 600, y), maximum, None, x + 750, y), x + 900, y)

    # Positions: world (object space = game world), Blender camera space (+Z forward), the game's view depth.
    world = nodes.new("ShaderNodeTexCoord")
    world.location = (-1400, 0)
    camera_pos = transform(world.outputs["Object"], "OBJECT", "CAMERA", "POINT", -1200, 0)
    depth = split(camera_pos, -1000, 0)[2]  # = −(GL view z)
    height = split(world.outputs["Object"], -1000, -200)[1]

    z_slope = _value(nodes, "Fog slope", fog_param["Slope"], -1000, 300)
    z_start = _value(nodes, "Fog start", fog_param["Start"], -1000, 220)
    z_max = _value(nodes, "Fog max", fog_param["Max"], -1000, 140)
    z_on = _value(nodes, "Fog on (0/1)", 1.0 if fog_param["Enabled"] else 0.0, -1000, 460)
    z_fog = b.math("MULTIPLY", intensity(b.math("SUBTRACT", depth, z_start, None, -800, 250), z_slope, z_max, -650, 250), z_on, None, 400, 250)

    y_slope = _value(nodes, "Height fog slope", y_fog_param["Slope"], -1000, -350)
    y_start = _value(nodes, "Height fog start", y_fog_param["Start"] - elevation, -1000, -430)
    y_max = _value(nodes, "Height fog max", y_fog_param["Max"], -1000, -510)
    y_on = _value(nodes, "Height fog on (0/1)", 1.0 if (y_fog_param["Enabled"] and height_fog) else 0.0, -1000, -590)
    # −dot_y + (cYFogStart − 1) = (start − elevation − 1) − world height
    y_distance = b.math("SUBTRACT", b.math("SUBTRACT", y_start, 1.0, None, -800, -400), height, None, -650, -400)
    y_fog = b.math("MULTIPLY", intensity(y_distance, y_slope, y_max, -500, -400), y_on, None, 400, -400)

    z_colour = _rgb(nodes, "Fog colour", [fog_param["Color"]["X"], fog_param["Color"]["Y"], fog_param["Color"]["Z"]], 400, 500)
    y_colour = _rgb(nodes, "Height fog colour", [y_fog_param["Color"]["X"], y_fog_param["Color"]["Y"], y_fog_param["Color"]["Z"]], 400, 650)
    # Blend type 0 (mix): colour by the share of each fog, transmittance (1 − Iz)(1 − Iy).
    rate = b.math("DIVIDE", z_fog, b.math("ADD", b.math("ADD", z_fog, y_fog, None, 550, 300), 0.00001, None, 700, 300), None, 850, 300)
    fog_colour = vec("ADD", y_colour, vec("MULTIPLY", vec("SUBTRACT", z_colour, y_colour, 700, 550), rate, 850, 550), 1000, 550)
    transmittance = saturate(b.math("MULTIPLY", b.math("SUBTRACT", 1.0, z_fog, None, 550, 100), b.math("SUBTRACT", 1.0, y_fog, None, 550, -50), None, 700, 50), 850, 50)

    if fog_param.get("ApplySky") and sky_images:
        # The stage cube in the view direction (world), at the preset's sky mip, HDR-decoded (a⁴ · 1024).
        direction = transform(vec("NORMALIZE", camera_pos, None, -1000, 800), "CAMERA", "OBJECT", "VECTOR", -800, 800)
        if empty is not None:
            frame = nodes.new("ShaderNodeGroup")
            frame.node_tree = lighting_frame(True, empty)
            frame.location = (-700, 950)
            links.new(direction, frame.inputs[0])
            direction = frame.outputs[0]
        sky_node = nodes.new("ShaderNodeGroup")
        sky_node.node_tree = cube_sampler(f"{name} sky", sky_images)
        sky_node.label = "Stage cube (sky)"
        sky_node.location = (-400, 800)
        links.new(vec("MULTIPLY", direction, (1.0, 1.0, -1.0), -600, 800), sky_node.inputs["Vector"])
        links.new(_value(nodes, "Sky mip", fog_param["SkyMip"], -600, 650), sky_node.inputs["LOD"])
        scale = b.math("MULTIPLY", b.math("POWER", sky_node.outputs["Alpha"], 4.0, None, -200, 700), 1024.0, None, -50, 700)
        sky = nodes.new("ShaderNodeVectorMath")
        sky.operation = "SCALE"
        sky.location = (100, 800)
        links.new(sky_node.outputs["Color"], sky.inputs[0])
        links.new(scale, sky.inputs["Scale"])
        fog_colour = vec("MULTIPLY", fog_colour, sky.outputs[0], 1150, 650)

    # fog · (1 − T) + colour · T
    blend = nodes.new("ShaderNodeMix")
    blend.data_type = "RGBA"
    blend.location = (1400, 0)
    links.new(transmittance, blend.inputs["Factor"])
    sockets = {s.identifier: s for s in blend.inputs}
    links.new(fog_colour, sockets["A_Color"])
    links.new(inputs.outputs["Color"], sockets["B_Color"])
    links.new(next(s for s in blend.outputs if s.identifier == "Result_Color"), outputs.inputs["Color"])
    return group


def display(name, tone_map, lut_image):
    """alHdrCompose for an area preset: exposure, the tone curve (1: 1 − e^−x, 6: 1 − base^−x, 8: S-curve with the
    preset's toe/shoulder coefficients), the colour-correction LUT (8×8×8 strip, trilinear from nearest fetches,
    clamped as GL's sampler), and the cartoon step when the preset uses it. Outputs display-linear colour: render
    with the Standard view transform, which clamps and sRGB-encodes as the studio does."""
    group = bpy.data.node_groups.get(name)
    if group is not None:
        return group
    group = bpy.data.node_groups.new(name, "ShaderNodeTree")
    group.interface.new_socket(name="Color", in_out="INPUT", socket_type="NodeSocketColor")
    group.interface.new_socket(name="Color", in_out="OUTPUT", socket_type="NodeSocketColor")
    b = _GroupBuilder(group)
    nodes, links = group.nodes, group.links
    inputs = nodes.new("NodeGroupInput")
    inputs.location = (-1600, 0)
    outputs = nodes.new("NodeGroupOutput")
    outputs.location = (2600, 0)

    exposure = _value(nodes, "Exposure", tone_map["exposure"], -1600, 200)
    split = nodes.new("ShaderNodeSeparateXYZ")
    split.location = (-1400, 0)
    links.new(inputs.outputs["Color"], split.inputs[0])
    channels = [b.math("MULTIPLY", split.outputs[i], exposure, None, -1200, 100 - i * 150) for i in range(3)]

    kind = tone_map["type"]
    toe, shoulder = tone_map["toe"], tone_map["shoulder"]
    mapped = []
    for i, x in enumerate(channels):
        y = 300 - i * 400
        if kind == 1:
            out = b.math("SUBTRACT", 1.0, b.math("EXPONENT", b.math("MULTIPLY", x, -1.0, None, -1000, y), None, None, -850, y), None, -700, y)
        elif kind == 6:
            base = tone_map["powerBase"][i]
            out = b.math("SUBTRACT", 1.0, b.math("POWER", base, b.math("MULTIPLY", x, -1.0, None, -1000, y), None, -850, y), None, -700, y)
        else:
            # S-curve: (a·x + b) / (c·x + d) with the toe below the crossover, the shoulder above.
            def rational(coeff, yy):
                return b.math("DIVIDE", b.math("MULTIPLY_ADD", x, coeff[0], coeff[2], -900, yy),
                              b.math("MULTIPLY_ADD", x, coeff[1], coeff[3], -900, yy - 60), None, -750, yy)
            below = b.math("LESS_THAN", x, tone_map["crossOver"], None, -900, y + 120)
            choose = nodes.new("ShaderNodeMix")
            choose.data_type = "FLOAT"
            choose.location = (-550, y)
            ids = {s.identifier: s for s in choose.inputs}
            links.new(below, ids["Factor_Float"])
            links.new(rational(shoulder, y - 150), ids["A_Float"])
            links.new(rational(toe, y), ids["B_Float"])
            out = next(s for s in choose.outputs if s.identifier == "Result_Float")
        mapped.append(out)
    combine = nodes.new("ShaderNodeCombineXYZ")
    combine.location = (-300, 0)
    for i in range(3):
        links.new(mapped[i], combine.inputs[i])
    colour = combine.outputs[0]

    if lut_image is not None:
        colour = _lut(b, lut_image, mapped, -100)

    if tone_map["toonShadeRate"] > 0:
        colour = _cartoon(b, colour, tone_map, 1800)
    links.new(colour, outputs.inputs["Color"])
    return group


def _lut(b, image, channels, x0):
    """GL's trilinear sample of the 8×8×8 LUT at x · 7/8 + 1/16 (clamp to edge), from the 64×8 strip: slice b at
    x = 8b, red along x, green along y (Blender v counts rows from the bottom)."""
    n = 8
    texel = []
    for i, c in enumerate(channels):
        y = 400 - i * 300
        coord = b.math("MULTIPLY_ADD", c, (n - 1) / n, 0.5 / n, x0, y)
        t = b.math("MINIMUM", b.math("MAXIMUM", b.math("MULTIPLY_ADD", coord, float(n), -0.5, x0 + 150, y), 0.0, None, x0 + 300, y), float(n - 1), None, x0 + 450, y)
        i0 = b.math("FLOOR", t, None, None, x0 + 600, y)
        i1 = b.math("MINIMUM", b.math("ADD", i0, 1.0, None, x0 + 750, y), float(n - 1), None, x0 + 900, y)
        texel.append((i0, i1, b.math("SUBTRACT", t, i0, None, x0 + 750, y - 80)))
    (r0, r1, fr), (g0, g1, fg), (b0, b1, fb) = texel
    corners = {}
    k = 0
    for rb, rr in ((0, r0), (1, r1)):
        for gb, gg in ((0, g0), (1, g1)):
            for bb, bl in ((0, b0), (1, b1)):
                y = 600 - k * 200
                u = b.math("DIVIDE", b.math("ADD", b.math("MULTIPLY_ADD", bl, float(n), rr, x0 + 1050, y), 0.5, None, x0 + 1200, y), float(n * n), None, x0 + 1350, y)
                v = b.math("SUBTRACT", 1.0, b.math("DIVIDE", b.math("ADD", gg, 0.5, None, x0 + 1050, y - 60), float(n), None, x0 + 1200, y - 60), None, x0 + 1350, y - 60)
                tex = b.nodes.new("ShaderNodeTexImage")
                tex.image = image
                tex.interpolation = "Closest"
                tex.extension = "EXTEND"
                tex.location = (x0 + 1500, y)
                b.links.new(b.combine(u, v, x0 + 1450, y), tex.inputs["Vector"])
                corners[(rb, gb, bb)] = tex.outputs["Color"]
                k += 1
    # Lerp along red, then green, then blue.
    rg = {}
    for gb in (0, 1):
        for bb in (0, 1):
            rg[(gb, bb)] = b.lerp(corners[(0, gb, bb)], corners[(1, gb, bb)], fr, x0 + 1750, 500 - (gb * 2 + bb) * 150)
    gs = {bb: b.lerp(rg[(0, bb)], rg[(1, bb)], fg, x0 + 2050, 300 - bb * 150) for bb in (0, 1)}
    return b.lerp(gs[0], gs[1], fb, x0 + 2350, 200)


def _cartoon(b, colour, tone_map, x0):
    """alHdrCompose's cartoon step: mix(c⁴, c, max(clamp01(mean of smoothstep(step, step + width, luma)), 1 − rate))."""
    nodes, links = b.nodes, b.links
    luma = nodes.new("ShaderNodeVectorMath")
    luma.operation = "DOT_PRODUCT"
    luma.location = (x0, -300)
    links.new(colour, luma.inputs[0])
    luma.inputs[1].default_value = (0.298912, 0.586611, 0.114477)
    lumi = b.math("ADD", luma.outputs[1], 0.0, None, x0 + 150, -300)
    lumi.node.use_clamp = True
    total = None
    for i in range(3):
        step = nodes.new("ShaderNodeMapRange")
        step.interpolation_type = "SMOOTHSTEP"
        step.clamp = True
        step.location = (x0 + 300, -200 - i * 200)
        links.new(lumi, step.inputs["Value"])
        step.inputs["From Min"].default_value = tone_map["toonStep"][i]
        step.inputs["From Max"].default_value = tone_map["toonStep"][i] + tone_map["toonWidth"][i]
        total = step.outputs["Result"] if total is None else b.math("ADD", total, step.outputs["Result"], None, x0 + 450, -200 - i * 200)
    rate = b.math("MAXIMUM", b.math("MULTIPLY", total, 0.33333, None, x0 + 600, -300), 1 - tone_map["toonShadeRate"], None, x0 + 750, -300)
    rate.node.use_clamp = True
    square = b.vector("MULTIPLY", colour, colour, x0 + 300, 100)
    dark = b.vector("MULTIPLY", square, square, x0 + 450, 100)
    return b.lerp(dark, colour, rate, x0 + 900, 0)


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
    color, alpha = b.mip_chain(images, split.outputs[0], split.outputs[1], inputs.outputs["LOD"], wrap_u=False)
    group.links.new(color, outputs.inputs["Color"])
    group.links.new(alpha, outputs.inputs["Alpha"])
    return group
