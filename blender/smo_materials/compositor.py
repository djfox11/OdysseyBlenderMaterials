"""Stage compositing: the game's fog (alRenderFog) and HDR compose (alHdrCompose) once per frame, in the compositor.

The game fogs the opaque G-buffer and then composes the whole light buffer (translucent surfaces blended in first).
Doing both per material, as the materials once did, compiled the same large chain into every shader (about half of
each material's compile time) and composed translucent surfaces before blending. Here materials output the raw light
buffer (with the deferred sun), mark where fog applies in the `smo_fog` AOV, and one compositor group (SMO Stage …)
fogs by the Depth and Position passes and composes. EEVEE's viewport compositor shows it live.

Blender 4.5 builds it from the compositor's own nodes; 5.0+ compositors take the shader Math/XYZ nodes and are node
groups whose output is the composite. Images are read with Map UV at texel centres (exact nearest texels on both),
bilinear filtering done in nodes as in the material samplers.
"""

import math

import bpy

NEW_API = bpy.app.version >= (5, 0, 0)
FOG_AOV = "smo_fog"
UNIT_PROPERTY = "smo_game_unit"  # Blender units per game unit (groups.UNIT_PROPERTY)
CAMERA_LABELS = ("Camera X", "Camera Y", "Camera Z")


class _Builder:
    """Scalar node maths for either compositor API."""

    def __init__(self, tree):
        self.tree, self.nodes, self.links = tree, tree.nodes, tree.links

    def node(self, old, new):
        return self.nodes.new(new if NEW_API else old)

    def feed(self, socket, value):
        if isinstance(value, (int, float)):
            socket.default_value = value
        else:
            self.links.new(value, socket)

    def math(self, op, a, b=None, c=None):
        node = self.node("CompositorNodeMath", "ShaderNodeMath")
        node.operation = op
        for index, value in ((0, a), (1, b), (2, c)):
            if value is not None:
                self.feed(node.inputs[index], value)
        return node.outputs[0]

    def clamp(self, a, low=0.0, high=1.0):
        return self.math("MINIMUM", self.math("MAXIMUM", a, low), high)

    def lerp(self, a, b, t):
        """a + (b − a)·t"""
        return self.math("MULTIPLY_ADD", self.math("SUBTRACT", b, a), t, a)

    def split_xyz(self, vector):
        node = self.node("CompositorNodeSeparateXYZ", "ShaderNodeSeparateXYZ")
        self.links.new(vector, node.inputs[0])
        return list(node.outputs)

    def combine_xyz(self, x, y, z):
        node = self.node("CompositorNodeCombineXYZ", "ShaderNodeCombineXYZ")
        for index, value in enumerate((x, y, z)):
            self.feed(node.inputs[index], value)
        return node.outputs[0]

    def split_rgba(self, colour):
        node = self.nodes.new("CompositorNodeSeparateColor")
        self.links.new(colour, node.inputs[0])
        return [node.outputs[i] for i in range(4)]

    def combine_rgba(self, r, g, b, a):
        node = self.nodes.new("CompositorNodeCombineColor")
        for index, value in enumerate((r, g, b, a)):
            self.feed(node.inputs[index], value)
        return node.outputs[0]

    def value(self, label, value):
        """A labelled parameter (editable on the group's nodes)."""
        node = self.node("CompositorNodeValue", "ShaderNodeValue")
        node.label = node.name = label
        node.outputs[0].default_value = value
        return node.outputs[0]

    def image(self, image):
        node = self.nodes.new("CompositorNodeImage")
        node.image = image
        return node.outputs["Image"]

    def fetch(self, source, size, x, y):
        """The texel (x, y) of an image (integers as sockets or numbers; rows from the bottom): r, g, b, a."""
        width, height = size
        mapuv = self.nodes.new("CompositorNodeMapUV")
        if NEW_API:
            mapuv.inputs["Interpolation"].default_value = "Nearest"
        else:
            mapuv.filter_type = "NEAREST"
        self.links.new(source, mapuv.inputs["Image"])
        u = self.math("DIVIDE", self.math("ADD", x, 0.5), float(width))
        v = self.math("DIVIDE", self.math("ADD", y, 0.5), float(height))
        self.links.new(self.combine_xyz(u, v, 1.0), mapuv.inputs["UV"])
        return self.split_rgba(mapuv.outputs[0])

    def bilinear(self, image, u, v, wrap_u):
        """Bilinear sample of an image at (u, v) from four nearest texels, as the material samplers filter: v clamps
        to the first and last rows, u wraps (or clamps). Returns r, g, b, a."""
        width, height = image.size
        source = self.image(image)
        tx = self.math("MULTIPLY_ADD", u, float(width), -0.5)
        if not wrap_u:
            tx = self.clamp(tx, 0.0, float(width - 1))
        ty = self.clamp(self.math("MULTIPLY_ADD", v, float(height), -0.5), 0.0, float(height - 1))
        x0, y0 = self.math("FLOOR", tx), self.math("FLOOR", ty)
        fx, fy = self.math("SUBTRACT", tx, x0), self.math("SUBTRACT", ty, y0)
        x1 = self.math("ADD", x0, 1.0)
        if wrap_u:
            x0, x1 = self.math("WRAP", x0, float(width), 0.0), self.math("WRAP", x1, float(width), 0.0)
        else:
            x1 = self.math("MINIMUM", x1, float(width - 1))
        y1 = self.math("MINIMUM", self.math("ADD", y0, 1.0), float(height - 1))
        texels = [self.fetch(source, (width, height), x, y) for x, y in ((x0, y0), (x1, y0), (x0, y1), (x1, y1))]
        return [self.lerp(self.lerp(texels[0][c], texels[1][c], fx), self.lerp(texels[2][c], texels[3][c], fx), fy) for c in range(4)]


def _drive(socket, target, transform_type, expression=None, variables=()):
    """Drives a socket's default value from an object's world transform channel (or a simple expression of several)."""
    curve = socket.driver_add("default_value")
    driver = curve.driver
    if expression is None:
        driver.type = "AVERAGE"
        variables = (("value", transform_type),)
    else:
        driver.type = "SCRIPTED"
        driver.expression = expression  # a simple expression: evaluated without Python, no auto-run needed
    for name, channel in variables:
        variable = driver.variables.new()
        variable.name = name
        variable.type = "TRANSFORMS"
        variable.targets[0].id = target
        variable.targets[0].transform_type = channel
        variable.targets[0].transform_space = "WORLD_SPACE"


def _drive_scene_property(socket, scene, prop):
    """Drives a socket from a scene custom property (the game unit, shared with the materials)."""
    curve = socket.driver_add("default_value")
    curve.driver.type = "AVERAGE"
    variable = curve.driver.variables.new()
    variable.type = "SINGLE_PROP"
    variable.targets[0].id_type = "SCENE"
    variable.targets[0].id = scene
    variable.targets[0].data_path = f'["{prop}"]'


def _lighting_rotation(b, empty):
    """The empty's world rotation R as nine driven values R[row][column] (Blender XYZ Euler: Rz·Ry·Rx)."""
    angles = (("x", "ROT_X"), ("y", "ROT_Y"), ("z", "ROT_Z"))
    expressions = [
        ["cos(y)*cos(z)", "sin(x)*sin(y)*cos(z) - cos(x)*sin(z)", "cos(x)*sin(y)*cos(z) + sin(x)*sin(z)"],
        ["cos(y)*sin(z)", "sin(x)*sin(y)*sin(z) + cos(x)*cos(z)", "cos(x)*sin(y)*sin(z) - sin(x)*cos(z)"],
        ["-sin(y)", "sin(x)*cos(y)", "cos(x)*cos(y)"],
    ]
    rows = []
    for r in range(3):
        row = []
        for c in range(3):
            socket = b.value(f"Lighting rotation {r}{c}", float(r == c))
            if empty is not None:
                _drive(socket.node.outputs[0], empty, None, expressions[r][c], angles)
            row.append(socket)
        rows.append(row)
    return rows


def _intensity(b, distance, slope, maximum):
    """clamp01(clamp01(1 − 2^(−slope · 0.001 · distance)) · max), as alRenderFog."""
    power = b.math("MULTIPLY", distance, b.math("MULTIPLY", slope, -0.001))
    return b.clamp(b.math("MULTIPLY", b.clamp(b.math("SUBTRACT", 1.0, b.math("POWER", 2.0, power))), maximum))


def _sky_tint(b, info, sky_images, position, empty, camera):
    """The stage cube in the view direction at the preset's sky mip, HDR-decoded: what fog tints its colour by."""
    fog = info["fog"]
    camera_position = [b.value(label, 0.0) for label in CAMERA_LABELS]
    for socket, channel in zip(camera_position, ("LOC_X", "LOC_Y", "LOC_Z")):
        _drive(socket.node.outputs[0], camera, channel)  # with no camera yet, retarget_camera sets it later
    px, py, pz = b.split_xyz(position)
    d = [b.math("SUBTRACT", p, c) for p, c in zip((px, py, pz), camera_position)]
    length = b.math("SQRT", b.math("ADD", b.math("ADD", b.math("MULTIPLY", d[0], d[0]), b.math("MULTIPLY", d[1], d[1])), b.math("MULTIPLY", d[2], d[2])))
    d = [b.math("DIVIDE", c, length) for c in d]
    # Into the lighting frame (Rᵀ·d, R the empty's rotation), Blender Z-up → game Y-up, then SMO's cube convention
    # (z negated): (bx, bz, by) after the axis swap's −y and the cube's −z cancel.
    rotation = _lighting_rotation(b, empty)
    local = [b.math("ADD", b.math("ADD", b.math("MULTIPLY", rotation[0][i], d[0]), b.math("MULTIPLY", rotation[1][i], d[1])),
                    b.math("MULTIPLY", rotation[2][i], d[2])) for i in range(3)]
    x, y, z = local[0], local[2], local[1]
    # Blender's equirect layout, as the material cube sampler: u = atan2(y, −x)/2π + 0.5, v = atan2(z, |xy|)/π + 0.5.
    u = b.math("MULTIPLY_ADD", b.math("ARCTAN2", y, b.math("MULTIPLY", x, -1.0)), 1 / (2 * math.pi), 0.5)
    xy = b.math("SQRT", b.math("ADD", b.math("MULTIPLY", x, x), b.math("MULTIPLY", y, y)))
    v = b.math("MULTIPLY_ADD", b.math("ARCTAN2", z, xy), 1 / math.pi, 0.5)
    mip = min(max(float(fog["SkyMip"]), 0.0), float(len(sky_images) - 1))
    low, high = int(math.floor(mip)), min(int(math.floor(mip)) + 1, len(sky_images) - 1)
    sample = b.bilinear(sky_images[low], u, v, wrap_u=True)
    if mip > low:
        upper = b.bilinear(sky_images[high], u, v, wrap_u=True)
        sample = [b.lerp(a, c, mip - low) for a, c in zip(sample, upper)]
    scale = b.math("MULTIPLY", b.math("POWER", sample[3], 4.0), 1024.0)
    return [b.math("MULTIPLY", c, scale) for c in sample[:3]]


def _fog(b, rgb, info, depth, position, mask, sky_images, empty, camera, unit):
    """alRenderFog over the pixels the materials marked (smo_fog = 1): distance fog by depth, height fog by world height
    (when enabled), mixed (blend type 0) and tinted by the sky. Out = fog · (1 − T) + colour · T."""
    fog, y_fog = info["fog"], info["yFog"]
    z_on = b.value("Fog on (0/1)", 1.0 if fog["Enabled"] else 0.0)
    z_start, z_slope, z_max = b.value("Fog start", fog["Start"]), b.value("Fog slope", fog["Slope"]), b.value("Fog max", fog["Max"])
    depth = b.math("DIVIDE", depth, unit)  # passes are in Blender units, fog in game units
    z_fog = b.math("MULTIPLY", _intensity(b, b.math("SUBTRACT", depth, z_start), z_slope, z_max), z_on)

    y_on = b.value("Height fog on (0/1)", 1.0 if (y_fog["Enabled"] and info.get("heightFog", False)) else 0.0)
    y_start = b.value("Height fog start", y_fog["Start"] - info.get("elevation", 0.0))
    y_slope, y_max = b.value("Height fog slope", y_fog["Slope"]), b.value("Height fog max", y_fog["Max"])
    height = b.math("DIVIDE", b.split_xyz(position)[2], unit)  # Blender Z = game Y
    y_fog_amount = b.math("MULTIPLY", _intensity(b, b.math("SUBTRACT", b.math("SUBTRACT", y_start, 1.0), height), y_slope, y_max), y_on)

    rate = b.math("DIVIDE", z_fog, b.math("ADD", b.math("ADD", z_fog, y_fog_amount), 0.00001))
    z_colour = [b.value(f"Fog colour {c}", fog["Color"][c.upper()]) for c in "xyz"]
    y_colour = [b.value(f"Height fog colour {c}", y_fog["Color"][c.upper()]) for c in "xyz"]
    colour = [b.lerp(yc, zc, rate) for zc, yc in zip(z_colour, y_colour)]
    if fog.get("ApplySky") and sky_images:
        tint = _sky_tint(b, info, sky_images, position, empty, camera)
        colour = [b.math("MULTIPLY", c, t) for c, t in zip(colour, tint)]
    transmittance = b.clamp(b.math("MULTIPLY", b.math("SUBTRACT", 1.0, z_fog), b.math("SUBTRACT", 1.0, y_fog_amount)))
    # Only marked pixels: T' = 1 − mask · (1 − T).
    transmittance = b.math("SUBTRACT", 1.0, b.math("MULTIPLY", mask, b.math("SUBTRACT", 1.0, transmittance)))
    return [b.lerp(c, x, transmittance) for c, x in zip(colour, rgb)]


def _display(b, rgb, tone_map, lut_image):
    """alHdrCompose: exposure, the tone curve (1: 1 − e^−x, 6: 1 − base^−x, 8: S-curve), the colour-correction LUT
    (8×8×8 strip, trilinear from nearest texels) and the cartoon step. Display-linear out (Standard view encodes)."""
    exposure = b.value("Exposure", tone_map["exposure"])
    channels = [b.math("MULTIPLY", c, exposure) for c in rgb]
    kind, toe, shoulder = tone_map["type"], tone_map["toe"], tone_map["shoulder"]
    mapped = []
    for i, x in enumerate(channels):
        if kind == 1:
            out = b.math("SUBTRACT", 1.0, b.math("EXPONENT", b.math("MULTIPLY", x, -1.0)))
        elif kind == 6:
            out = b.math("SUBTRACT", 1.0, b.math("POWER", tone_map["powerBase"][i], b.math("MULTIPLY", x, -1.0)))
        else:
            def rational(coeff):
                return b.math("DIVIDE", b.math("MULTIPLY_ADD", x, coeff[0], coeff[2]), b.math("MULTIPLY_ADD", x, coeff[1], coeff[3]))
            below = b.math("LESS_THAN", x, tone_map["crossOver"])
            out = b.lerp(rational(shoulder), rational(toe), below)
        mapped.append(out)
    if lut_image is not None:
        mapped = _lut(b, lut_image, mapped)
    if tone_map["toonShadeRate"] > 0:
        mapped = _cartoon(b, mapped, tone_map)
    return mapped


def _lut(b, image, channels):
    """GL's trilinear sample of the 8×8×8 LUT at x · 7/8 + 1/16 (clamp to edge), from the 64×8 strip: slice b at
    x = 8b, red along x, green down the rows (g = 0 at the top, as the exporter writes it)."""
    n = 8
    source = b.image(image)
    axes = []
    for c in channels:
        coord = b.math("MULTIPLY_ADD", c, (n - 1) / n, 0.5 / n)
        t = b.clamp(b.math("MULTIPLY_ADD", coord, float(n), -0.5), 0.0, float(n - 1))
        i0 = b.math("FLOOR", t)
        axes.append((i0, b.math("MINIMUM", b.math("ADD", i0, 1.0), float(n - 1)), b.math("SUBTRACT", t, i0)))
    (r0, r1, fr), (g0, g1, fg), (b0, b1, fb) = axes
    corners = {}
    for rb, rr in ((0, r0), (1, r1)):
        for gb, gg in ((0, g0), (1, g1)):
            for bb, bl in ((0, b0), (1, b1)):
                row = b.math("SUBTRACT", float(n - 1), gg)  # g = 0 is the strip's top row
                corners[(rb, gb, bb)] = b.fetch(source, (n * n, n), b.math("MULTIPLY_ADD", bl, float(n), rr), row)[:3]
    result = []
    for c in range(3):
        rg = {(gb, bb): b.lerp(corners[(0, gb, bb)][c], corners[(1, gb, bb)][c], fr) for gb in (0, 1) for bb in (0, 1)}
        gs = {bb: b.lerp(rg[(0, bb)], rg[(1, bb)], fg) for bb in (0, 1)}
        result.append(b.lerp(gs[0], gs[1], fb))
    return result


def _cartoon(b, rgb, tone_map):
    """mix(c⁴, c, max(clamp01(mean of smoothstep(step, step + width, luma)), 1 − rate))."""
    weights = (0.298912, 0.586611, 0.114477)
    luma = b.clamp(b.math("ADD", b.math("ADD", b.math("MULTIPLY", rgb[0], weights[0]), b.math("MULTIPLY", rgb[1], weights[1])),
                          b.math("MULTIPLY", rgb[2], weights[2])))
    total = None
    for i in range(3):
        edge0, width = tone_map["toonStep"][i], tone_map["toonWidth"][i]
        t = b.clamp(b.math("DIVIDE", b.math("SUBTRACT", luma, edge0), width))
        step = b.math("MULTIPLY", b.math("MULTIPLY", t, t), b.math("SUBTRACT", 3.0, b.math("MULTIPLY", t, 2.0)))
        total = step if total is None else b.math("ADD", total, step)
    rate = b.clamp(b.math("MAXIMUM", b.math("MULTIPLY", total, 0.33333), 1 - tone_map["toonShadeRate"]))
    result = []
    for c in rgb:
        square = b.math("MULTIPLY", c, c)
        result.append(b.lerp(b.math("MULTIPLY", square, square), c, rate))
    return result


def stage_group(name, info, sky_images, lut_image, empty, camera, scene):
    """The compositor group: Image, Depth, Position, Fog (mask) in; fogged and composed Image out (alpha kept)."""
    group = bpy.data.node_groups.get(name)
    if group is not None:
        return group
    group = bpy.data.node_groups.new(name, "CompositorNodeTree")
    for socket_name, kind in (("Image", "NodeSocketColor"), ("Depth", "NodeSocketFloat"), ("Position", "NodeSocketVector"), ("Fog", "NodeSocketFloat")):
        group.interface.new_socket(name=socket_name, in_out="INPUT", socket_type=kind)
    group.interface.new_socket(name="Image", in_out="OUTPUT", socket_type="NodeSocketColor")
    b = _Builder(group)
    inputs = group.nodes.new("NodeGroupInput")
    outputs = group.nodes.new("NodeGroupOutput")
    r, g, bl, a = b.split_rgba(inputs.outputs["Image"])
    rgb = [r, g, bl]
    if info["fog"]["Enabled"] or (info["yFog"]["Enabled"] and info.get("heightFog", False)):
        unit = b.value("Game unit (Blender units per game unit)", float(scene.get(UNIT_PROPERTY, 1.0)))
        _drive_scene_property(unit.node.outputs[0], scene, UNIT_PROPERTY)
        rgb = _fog(b, rgb, info, inputs.outputs["Depth"], inputs.outputs["Position"], inputs.outputs["Fog"], sky_images, empty, camera,
                   unit)
    rgb = _display(b, rgb, info["toneMap"], lut_image)
    group.links.new(b.combine_rgba(*rgb, a), outputs.inputs["Image"])
    _arrange(group)
    return group


def _arrange(group):
    """Spreads the generated nodes in columns by depth from the inputs, so the group opens readably."""
    depth = {}
    nodes = list(group.nodes)
    for _ in range(len(nodes)):
        changed = False
        for link in group.links:
            d = depth.get(link.from_node, 0) + 1
            if depth.get(link.to_node, 0) < d:
                depth[link.to_node] = d
                changed = True
        if not changed:
            break
    rows = {}
    for node in nodes:
        column = depth.get(node, 0)
        row = rows.get(column, 0)
        rows[column] = row + 1
        node.location = (column * 220, -row * 160)


def setup(scene, package, base_dir, empty, camera, load_image, report):
    """Adds the stage group to the scene's compositor between Render Layers and the output (alpha kept), with the
    passes it reads (Depth, Position, the smo_fog AOV). In a compositor the user built, the group goes straight after
    Render Layers and feeds whatever the render's Image fed, so their nodes grade the tone-mapped image; when nothing
    takes the Image, the group is added unconnected and reported."""
    info = package["lightingInfo"]
    environment = package["environment"]
    ensure_passes(scene)
    sky = [load_image(base_dir, f, "Non-Color") for f in environment.get("stageCube", [])]
    lut = load_image(base_dir, environment["colorCorrection"], "Non-Color") if environment.get("colorCorrection") else None
    group = stage_group(f"SMO Stage ({info['stage']} {info['areaIndex']})", info, sky, lut, empty, camera, scene)

    tree = _scene_tree(scene)
    nodes, links = tree.nodes, tree.links
    existing = next((n for n in nodes if n.type == "GROUP" and n.node_tree and n.node_tree.name.startswith("SMO Stage")), None)
    if existing is not None and existing.outputs["Image"].is_linked:  # a later import: the newest stage wins
        existing.node_tree = group
        return
    if existing is not None:  # left unconnected by an older version: placed again below
        nodes.remove(existing)
    layers = next((n for n in nodes if n.type == "R_LAYERS"), None) or nodes.new("CompositorNodeRLayers")
    output = _output_socket(tree)
    user_built = any(n.type not in ("R_LAYERS", "COMPOSITE", "GROUP_OUTPUT", "VIEWER", "REROUTE") for n in nodes)
    image_targets = [link.to_socket for link in layers.outputs["Image"].links]
    stage = nodes.new("CompositorNodeGroup")
    stage.node_tree = group
    stage.label = "SMO stage fog and display"
    stage.location = (layers.location.x + 300, layers.location.y)
    for name in ("Depth", "Position"):
        links.new(layers.outputs[name], stage.inputs[name])
    links.new(layers.outputs[FOG_AOV], stage.inputs["Fog"])
    links.new(layers.outputs["Image"], stage.inputs["Image"])
    if user_built:
        if not image_targets:
            report("The scene's compositor doesn't use the render's Image: added 'SMO stage fog and display' "
                   "unconnected; connect its output to your composite to see the stage's fog and tone mapping")
            return
        for target in image_targets:
            links.new(stage.outputs["Image"], target)
        report("The scene's compositor already has nodes: put 'SMO stage fog and display' ahead of them")
        return
    links.new(stage.outputs["Image"], output)
    for viewer in (n for n in nodes if n.type == "VIEWER"):
        links.new(stage.outputs["Image"], viewer.inputs[0])


def remove(scene):
    """Takes the stage group out of the scene's compositor (for a package without stage lighting: the newest lighting
    wins), reconnecting what fed it to what it fed. Returns whether there was one."""
    tree = scene.compositing_node_group if NEW_API else (scene.node_tree if scene.use_nodes else None)
    if tree is None:
        return False
    stage = next((n for n in tree.nodes if n.type == "GROUP" and n.node_tree and n.node_tree.name.startswith("SMO Stage")), None)
    if stage is None:
        return False
    image = stage.inputs["Image"]
    source = image.links[0].from_socket if image.is_linked else None
    targets = [link.to_socket for link in stage.outputs["Image"].links]
    tree.nodes.remove(stage)
    if source is not None:
        for target in targets:
            tree.links.new(source, target)
    return True


def ensure_passes(scene):
    """The passes the stage group reads: Depth, Position and the smo_fog AOV. smo_fog is a colour AOV (white where
    fog applies): Blender 5 stops filling a value AOV once a colour AOV is added after the materials exist."""
    view_layer = scene.view_layers[0]
    view_layer.use_pass_z = True
    view_layer.use_pass_position = True
    if FOG_AOV not in [aov.name for aov in view_layer.aovs]:
        aov = view_layer.aovs.add()
        aov.name, aov.type = FOG_AOV, "COLOR"


def _scene_tree(scene):
    if NEW_API:
        tree = scene.compositing_node_group
        if tree is None:
            tree = bpy.data.node_groups.new("Compositor", "CompositorNodeTree")
            tree.interface.new_socket(name="Image", in_out="OUTPUT", socket_type="NodeSocketColor")
            scene.compositing_node_group = tree
        return tree
    scene.use_nodes = True
    return scene.node_tree


def _output_socket(tree):
    """The composite input: 4.5's Composite node, 5.0+'s group output."""
    if NEW_API:
        output = next((n for n in tree.nodes if n.type == "GROUP_OUTPUT"), None) or tree.nodes.new("NodeGroupOutput")
        return output.inputs[0]
    output = next((n for n in tree.nodes if n.type == "COMPOSITE"), None) or tree.nodes.new("CompositorNodeComposite")
    return output.inputs["Image"]


def retarget_camera(camera):
    """Points the stage groups' camera-position drivers at camera (the sky tint's view direction needs it)."""
    for group in bpy.data.node_groups:
        if not group.name.startswith("SMO Stage") or group.animation_data is None:
            continue
        for curve in group.animation_data.drivers:
            if any(label in curve.data_path for label in CAMERA_LABELS):
                target = curve.driver.variables[0].targets[0]
                if target.id is not camera:
                    target.id = camera
