"""Builds Blender shader nodes from a traced SMO material program (package.json "programs" entries).

Each material becomes a node group ("SMO <material>") computing its program's channels: the program's graph, with the
material's cMat values as group inputs (so they can be edited, and every material of a program gets the same structure,
which EEVEE compiles once) and its textures inside. The material's own tree is that group, an Emission of the light
buffer, the alpha test and AOVs.

Each trace node becomes nodes computing the same value. Values are scalars (Math nodes), 2/3-vectors (Vector Math) or
4-vectors (a vector socket plus a scalar "w" socket); constants fold in Python and end up as socket defaults.

Geometry comes from the mesh attributes the exporter wrote, in object space, which is game world space (the object's
rotation stands the Y-up game model up in Blender). So the game's view matrix is Blender's Object -> Camera transform.
"""

import math

import bpy

from . import compositor, groups

COLUMN = 200
ROW = 110

# Scalar functions with a direct Math node: name -> (operation, extra constant inputs)
SCALAR_FUNCTIONS = {
    "abs": ("ABSOLUTE", ()), "sqrt": ("SQRT", ()), "inversesqrt": ("INVERSE_SQRT", ()), "exp": ("EXPONENT", ()),
    "floor": ("FLOOR", ()), "ceil": ("CEIL", ()), "fract": ("FRACT", ()), "trunc": ("TRUNC", ()), "int": ("TRUNC", ()),
    "uint": ("TRUNC", ()), "sign": ("SIGN", ()), "sin": ("SINE", ()), "cos": ("COSINE", ()), "min": ("MINIMUM", ()),
    "max": ("MAXIMUM", ()), "pow": ("POWER", ()), "log": ("LOGARITHM", (math.e,)),
}
# Component-wise functions Vector Math does directly.
VECTOR_FUNCTIONS = {
    "abs": "ABSOLUTE", "floor": "FLOOR", "ceil": "CEIL", "fract": "FRACTION", "min": "MINIMUM", "max": "MAXIMUM",
    "sin": "SINE", "cos": "COSINE",
}
BINARY_SCALAR = {"+": "ADD", "-": "SUBTRACT", "*": "MULTIPLY", "/": "DIVIDE", "&&": "MULTIPLY", "||": "MAXIMUM"}
BINARY_VECTOR = {"+": "ADD", "-": "SUBTRACT", "*": "MULTIPLY", "/": "DIVIDE"}
GEOMETRY = {"Nw", "Tw", "Bw", "Nw_n", "Tw_n", "Bw_n"}
VIEW_SPACE = {"Nv": "Nw", "Tv": "Tw", "Bv": "Bw", "Nv_n": "Nw_n", "Tv_n": "Tw_n", "Bv_n": "Bw_n"}


class Val:
    """A computed value. width 1: sock is a float socket; 2/3: a vector socket; 4: vector socket plus w (a Val of width
    1). const holds a tuple (one entry per component) when the value is known in Python."""

    __slots__ = ("width", "sock", "w", "const")

    def __init__(self, width, sock=None, w=None, const=None):
        self.width, self.sock, self.w, self.const = width, sock, w, const

    @staticmethod
    def of(*values):
        return Val(len(values), const=tuple(float(v) for v in values))


class MeshInputs:
    """Where a material's geometry inputs come from. attributes (our imports): the exporter's game-space attributes
    (Nw, Tw, Bw…, exact game normals and tangents). standard (any importer's meshes): split normals, MikkTSpace
    tangents from uv_maps[0], UV maps by name (game UV set i = uv_maps[i]) and a colour attribute (empty: the active
    one; None: the mesh has none, read as white as the game does), so armature deformation and edits carry through."""

    def __init__(self, standard=False, uv_maps=("UVMap",), color="", tangent=""):
        self.standard, self.uv_maps, self.color = standard, tuple(uv_maps), color
        # A point attribute with the game's tangents (xyz in object space, w the bitangent sign), when the importer
        # keeps them; empty: MikkTSpace from uv_maps[0].
        self.tangent = tangent


# Channels in the order their nodes are laid out (top to bottom); a node shared by several goes with the first.
CHANNELS = [
    ("baseColor", "Base Color", "NodeSocketColor"),
    ("normal", "Normal", "NodeSocketVector"),
    ("roughness", "Roughness", "NodeSocketFloat"),
    ("metalness", "Metalness", "NodeSocketFloat"),
    ("lightBuf", "Light Buffer", "NodeSocketColor"),
    ("lightAlpha", "Light Alpha", "NodeSocketFloat"),
    ("transmission", "Transmission", "NodeSocketColor"),
]
DISCARD = ("discard", "Discard", "NodeSocketFloat")
BAND_LABELS = {
    "baseColor": "Base colour", "normal": "Normal", "roughness": "Roughness", "metalness": "Metalness",
    "lightBuf": "Light buffer (image-based light, emission, forward light)", "lightAlpha": "Light alpha",
    "transmission": "Transmission (how much of the scene behind shows through)",
    "discard": "Alpha test",
}


def load_image(base_dir, relative, color_space):
    """A package image (loaded once), read raw: alpha channel-packed so colour isn't premultiplied."""
    path = bpy.path.abspath(str(base_dir / relative))
    image = bpy.data.images.load(path, check_existing=True)
    image.colorspace_settings.name = color_space
    image.alpha_mode = "CHANNEL_PACKED"
    return image


def sample_clamped(image, u, v):
    """Bilinear, clamp-to-edge sample of an image at game texture coordinates (v down), as RGBA floats."""
    width, height = image.size
    pixels = image.pixels[:]

    def texel(x, y):
        x, y = min(max(x, 0), width - 1), min(max(y, 0), height - 1)
        i = (y * width + x) * 4
        return pixels[i:i + 4]

    tx, ty = u * width - 0.5, (1 - v) * height - 0.5
    x0, y0 = math.floor(tx), math.floor(ty)
    fx, fy = tx - x0, ty - y0
    rows = [[a + (b - a) * fx for a, b in zip(texel(x0, y), texel(x0 + 1, y))] for y in (y0, y0 + 1)]
    return [a + (b - a) * fy for a, b in zip(*rows)]


def node_inputs(node):
    inputs = [node[k] for k in ("a", "b", "c", "t", "f") if isinstance(node.get(k), int)]
    return inputs + (node["a"] if isinstance(node.get("a"), list) else [])


class MaterialBuilder:
    def __init__(self, tree, package, program, material, base_dir, report, lighting_empty=None, inputs=None):
        self.tree, self.nodes, self.links = tree, tree.nodes, tree.links
        self.package, self.program, self.material, self.base_dir = package, program, material, base_dir
        self.report = report
        self.lighting_empty = lighting_empty  # turns the stage lighting (None: lighting fixed to the object)
        self.inputs = inputs or MeshInputs()
        self.vals = {}
        self.column = 0
        self.band = "lightBuf"
        self.placed = []          # (node, band, column, row) for the final layout
        self.rows = {}            # (band, column) -> rows used
        self.leaf_cache = {}
        self.split_cache = {}
        self.reads_w = set()
        self.parameters = {}      # cMat leaf -> (input socket name, w socket name or None)
        self.input_nodes = []     # (Group Input node, socket names it shows)
        self.warned = set()

    # ---- node helpers ----

    def warn(self, message):
        if message not in self.warned:
            self.warned.add(message)
            self.report(f"{self.material['name']}: {message}")

    def new(self, kind):
        node = self.nodes.new(kind)
        key = (self.band, self.column)
        row = self.rows.get(key, 0)
        self.rows[key] = row + 1
        self.placed.append((node, self.band, self.column, row))
        return node

    # Approximate drawn heights (node dimensions aren't known until Blender draws the editor).
    HEIGHTS = {
        "TEX_IMAGE": 270, "MIX": 210, "VECT_MATH": 180, "MATH": 150, "SEPXYZ": 130, "COMBXYZ": 130,
        "ATTRIBUTE": 170, "VECT_TRANSFORM": 170, "TEX_COORD": 230, "GROUP": 130, "GROUP_INPUT": 60,
    }

    def layout(self, bands):
        """Places nodes in one framed band per channel, columns by depth, each column stacked by node height.
        Returns the bottom edge and the last column."""
        y = 0.0
        for band in bands:
            members = [(n, c) for n, b, c, _ in self.placed if b == band]
            if not members:
                continue
            frame = self.nodes.new("NodeFrame")
            frame.label = BAND_LABELS.get(band, band)
            frame.label_size = 32
            frame.location = (0, y)
            stacks = {}
            for node, column in members:
                top = stacks.get(column, 60)
                node.parent = frame
                node.location = (column * COLUMN, -top)
                stacks[column] = top + self.HEIGHTS.get(node.type, 150) + 20
            y -= max(stacks.values()) + 160
        return y, max((c for _, _, c, _ in self.placed), default=0)

    def feed(self, socket, val, component=None):
        """Connects a value to an input socket (constants become the socket's default)."""
        if val.const is not None and socket.hide_value:
            # A socket without a usable default (an Image Texture's Vector falls back to the UV map when unlinked):
            # feed the constant through a node.
            c = list(val.const) + [0.0] * 3
            node = self.new("ShaderNodeCombineXYZ")
            for i in range(3):
                node.inputs[i].default_value = val.const[0] if val.width == 1 else c[i]
            self.links.new(node.outputs[0], socket)
            return
        if val.const is not None:
            if socket.type in ("VECTOR", "RGBA"):
                c = list(val.const) + [0.0] * 3
                default = (val.const[0],) * 3 if val.width == 1 else tuple(c[:3])
                socket.default_value = default + (1.0,) if socket.type == "RGBA" else default
            else:
                socket.default_value = val.const[0] if component is None else val.const[component]
            return
        self.links.new(val.sock, socket)

    def scalar(self, val):
        """The scalar part of a value (its x for vectors, as GLSL would complain about anyway)."""
        return val if val.width == 1 else self.component(val, 0)

    def component(self, val, index):
        if val.const is not None:
            return Val.of(val.const[index] if index < len(val.const) else (1.0 if index == 3 else 0.0))
        if val.width == 1:
            return val
        if index == 3:
            return val.w if val.w is not None else Val.of(0.0)
        key = val.sock.node.name + ":" + val.sock.identifier
        split = self.split_cache.get(key)
        if split is None:
            split = self.new("ShaderNodeSeparateXYZ")
            self.links.new(val.sock, split.inputs[0])
            self.split_cache[key] = split
        return Val(1, split.outputs[index])

    def vector_part(self, val):
        """A value as a 3-vector (scalars broadcast through Blender's implicit float -> vector conversion)."""
        if val.const is not None:
            c = val.const
            return Val(3, const=(c[0],) * 3 if len(c) == 1 else tuple((list(c) + [0.0, 0.0])[:3]))
        return Val(3, val.sock)

    def combine(self, parts):
        """A vector of len(parts) components from scalar parts (a 4th becomes w)."""
        parts = [self.scalar(p) for p in parts]
        width = len(parts)
        if all(p.const is not None for p in parts):
            return Val.of(*[p.const[0] for p in parts])
        padded = parts + [Val.of(0.0)] * (3 - len(parts))
        node = self.new("ShaderNodeCombineXYZ")
        for i in range(3):
            self.feed(node.inputs[i], padded[i])
        return Val(width, node.outputs[0], w=parts[3] if width == 4 else None)

    def math(self, op, *args, clamp=False):
        args = [self.scalar(a) for a in args]
        if all(a.const is not None for a in args):
            value = self.fold(op, [a.const[0] for a in args])
            if value is not None:
                return Val.of(min(max(value, 0.0), 1.0) if clamp else value)
        node = self.new("ShaderNodeMath")
        node.operation = op
        node.use_clamp = clamp
        for i, a in enumerate(args):
            self.feed(node.inputs[i], a)
        return Val(1, node.outputs[0])

    @staticmethod
    def fold(op, a):
        try:
            return {
                "ADD": lambda: a[0] + a[1], "SUBTRACT": lambda: a[0] - a[1], "MULTIPLY": lambda: a[0] * a[1],
                "DIVIDE": lambda: a[0] / a[1] if a[1] != 0 else 0.0, "MINIMUM": lambda: min(a[0], a[1]),
                "MAXIMUM": lambda: max(a[0], a[1]), "ABSOLUTE": lambda: abs(a[0]), "SQRT": lambda: math.sqrt(a[0]),
                "POWER": lambda: a[0] ** a[1], "LESS_THAN": lambda: 1.0 if a[0] < a[1] else 0.0,
                "GREATER_THAN": lambda: 1.0 if a[0] > a[1] else 0.0, "TRUNC": lambda: float(math.trunc(a[0])),
                "FLOOR": lambda: float(math.floor(a[0])), "MULTIPLY_ADD": lambda: a[0] * a[1] + a[2],
            }[op]()
        except (KeyError, ValueError, OverflowError, ZeroDivisionError):
            return None

    def vmath(self, op, *args, output=0):
        node = self.new("ShaderNodeVectorMath")
        node.operation = op
        for i, a in enumerate(args):
            if op == "SCALE" and i == 1:
                self.feed(node.inputs["Scale"], self.scalar(a))
            else:
                self.feed(node.inputs[i], self.vector_part(a))
        return Val(1 if output == 1 else 3, node.outputs[output])

    def per_component(self, val, fn):
        """Applies a scalar function to each component (for operations Vector Math lacks)."""
        parts = [fn(self.component(val, i)) for i in range(min(val.width, 3))]
        result = self.combine(parts)
        if val.width == 4:
            result.width, result.w = 4, fn(self.component(val, 3))
        else:
            result.width = val.width
        return result

    def elementwise(self, a, b, scalar_op, vector_op):
        width = max(a.width, b.width)
        if width == 1:
            return self.math(scalar_op, a, b)
        if a.const is not None and b.const is not None:
            ca, cb = self.expand(a, width), self.expand(b, width)
            values = [self.fold(scalar_op, [x, y]) for x, y in zip(ca, cb)]
            if None not in values:
                return Val.of(*values)
        if vector_op is None:
            return self.zip_components(a, b, lambda x, y: self.math(scalar_op, x, y))
        result = self.vmath(vector_op, a, b)
        result.width = min(width, 3) if width < 4 else 4
        if width == 4:
            result.w = self.math(scalar_op, self.component(a, 3) if a.width == 4 else self.scalar(a),
                                 self.component(b, 3) if b.width == 4 else self.scalar(b))
        return result

    @staticmethod
    def expand(val, width):
        c = val.const
        return [c[0]] * width if len(c) == 1 else list(c) + [0.0] * (width - len(c))

    def zip_components(self, a, b, fn):
        width = max(a.width, b.width)
        parts = [fn(self.component(a, i) if a.width > 1 else a, self.component(b, i) if b.width > 1 else b) for i in range(width)]
        return self.combine(parts) if width > 1 else parts[0]

    def select(self, condition, when_true, when_false):
        condition = self.scalar(condition)
        width = max(when_true.width, when_false.width)
        if condition.const is not None:
            return when_true if condition.const[0] != 0 else when_false

        def mix(data_type, a, b):
            node = self.new("ShaderNodeMix")
            node.data_type = data_type
            node.clamp_factor = True
            ids = {s.identifier: s for s in node.inputs}
            self.feed(ids["Factor_Float"], condition)
            suffix = "Float" if data_type == "FLOAT" else "Vector"
            self.feed(ids["A_" + suffix], a)  # factor 0 -> A (the false branch)
            self.feed(ids["B_" + suffix], b)
            return next(s for s in node.outputs if s.identifier == "Result_" + suffix)

        if width == 1:
            return Val(1, mix("FLOAT", when_false, when_true))
        result = Val(min(width, 3) if width < 4 else 4, mix("VECTOR", self.vector_part(when_false), self.vector_part(when_true)))
        if width == 4:
            result.w = Val(1, mix("FLOAT", self.component(when_false, 3), self.component(when_true, 3)))
        return result

    # ---- inputs ----

    ATTRIBUTE_LABELS = {
        "Nw": "World normal", "Nw_n": "World normal (normalised per vertex)", "Tw": "World tangent",
        "Tw_n": "World tangent (normalised per vertex)", "Bw": "World bitangent",
        "Bw_n": "World bitangent (normalised per vertex)", "aTexCoord0": "UV0", "aTexCoord1": "UV1",
        "aColor": "Vertex colour",
    }

    def attribute(self, name):
        node = self.new("ShaderNodeAttribute")
        node.attribute_type = "GEOMETRY"
        node.attribute_name = name
        node.label = self.ATTRIBUTE_LABELS.get(name, name)
        return node

    def space(self, val, to_game, point):
        """Blender world ↔ game world (groups.game_space): the axis swap, and the game unit for points."""
        node = self.new("ShaderNodeGroup")
        node.node_tree = groups.game_space(to_game, point, bpy.context.scene)
        node.label = ("World → game" if to_game else "Game → world") + (" (point)" if point else "")
        self.feed(node.inputs[0], self.vector_part(val))
        return Val(3, node.outputs[0])

    def unit(self):
        """Blender units per game unit (the scene's smo_game_unit): a game point through Game → World, x component."""
        return self.component(self.space(Val.of(1.0, 0.0, 0.0), to_game=False, point=True), 0)

    def transform(self, val, to_camera, point):
        """Game world ↔ the game's view space, through Blender world and camera space. Blender's "Camera" space looks
        down +Z (Cycles' convention, which EEVEE's Vector Transform shares); GL view space looks down −Z, so z is
        negated on the way in and out; view-space points stay in game units."""
        flip = Val.of(1.0, 1.0, -1.0)
        node = self.new("ShaderNodeVectorTransform")
        node.vector_type = "POINT" if point else "VECTOR"
        node.convert_from, node.convert_to = ("WORLD", "CAMERA") if to_camera else ("CAMERA", "WORLD")
        node.label = ("World → view" if to_camera else "View → world") + (" (point)" if point else "")
        if to_camera:
            self.feed(node.inputs[0], self.space(val, to_game=False, point=point))
            result = self.vmath("MULTIPLY", Val(3, node.outputs[0]), flip)
            if point:
                unit = self.unit()
                result = self.vmath("DIVIDE", result, self.combine([unit, unit, unit]))
            return result
        view = self.vmath("MULTIPLY", self.vector_part(val), flip)
        if point:
            unit = self.unit()
            view = self.vmath("MULTIPLY", view, self.combine([unit, unit, unit]))
        self.feed(node.inputs[0], view)
        return self.space(Val(3, node.outputs[0]), to_game=True, point=point)

    def object_to_game(self, val):
        """An object-space direction (our exported attributes) → game world, through Blender world."""
        node = self.new("ShaderNodeVectorTransform")
        node.vector_type = "VECTOR"
        node.convert_from, node.convert_to = "OBJECT", "WORLD"
        self.feed(node.inputs[0], self.vector_part(val))
        return self.space(Val(3, node.outputs[0]), to_game=True, point=False)

    def standard_input(self, name):
        """A geometry input from standard Blender data (any importer's meshes, deformed by armatures), in game world:
        the shading normal; MikkTSpace tangent and bitangent from the first UV map (two Normal Map nodes fed pure
        tangent-space X and Y, which return the world tangent and the signed bitangent)."""
        base = name[:-2] if name.endswith("_n") else name
        if base == "Nw":
            return self.space(Val(3, self.new("ShaderNodeNewGeometry").outputs["Normal"]), to_game=True, point=False)
        if self.inputs.tangent:
            node = self.attribute(self.inputs.tangent)
            node.label = f"Game tangent ({self.inputs.tangent})"
            tangent = self.vmath("NORMALIZE", self.object_to_game(Val(3, node.outputs["Color"])))
            if base == "Tw":
                return tangent
            normal = self.vmath("NORMALIZE", self.standard_input("Nw"))
            return self.vmath("SCALE", self.vmath("CROSS_PRODUCT", normal, tangent), Val(1, node.outputs["Alpha"]))
        node = self.new("ShaderNodeNormalMap")
        node.space = "TANGENT"
        node.uv_map = self.inputs.uv_maps[0]
        node.label = "MikkTSpace " + ("tangent" if base == "Tw" else "bitangent")
        # The bitangent node's colour has a trace of normal (z 0.001, about 0.06°): on faces whose UVs collapse to a
        # line, MikkTSpace can give a tangent along the normal, their cross product is zero, and the node's
        # normalisation of it is NaN on the GPU, which the program's clamp turns into white (FrailBox's top rim).
        node.inputs["Color"].default_value = (1.0, 0.5, 0.5, 1.0) if base == "Tw" else (0.5, 1.0, 0.5005, 1.0)
        # As Blender gives them: measured against the game's own tangents, MikkTSpace on Blender's (v-flipped) UVs
        # matches (Kuribo: mean |Δ| 1.234 vs 1.232 with the game's tangents; with the bitangent negated, 4.6).
        return self.space(Val(3, node.outputs["Normal"]), to_game=True, point=False)

    def lighting_frame(self, val, to_lighting):
        """A direction between object space and the lighting frame (see groups.lighting_frame); unchanged without a
        lighting empty."""
        if self.lighting_empty is None:
            return self.vector_part(val)
        node = self.new("ShaderNodeGroup")
        node.node_tree = groups.lighting_frame(to_lighting, self.lighting_empty)
        node.label = "To lighting frame" if to_lighting else "From lighting frame"
        self.feed(node.inputs[0], self.vector_part(val))
        return Val(3, node.outputs[0])

    def project(self, view, point):
        """A view-space position (point) or direction through the package camera's projection (row vectors, v · P; a
        direction leaves out the translation row): clip space, w included."""
        p = self.package["camera"]["projection"]
        rows = [p[0:4], p[4:8], p[8:12], p[12:16]]
        parts = []
        for column in range(4):
            total = Val.of(rows[3][column] if point else 0.0)
            for i in range(3):
                if rows[i][column] != 0:
                    total = self.math("ADD", total, self.math("MULTIPLY", self.component(view, i), Val.of(rows[i][column])))
            parts.append(total)
        return Val(4, self.combine(parts[:3]).sock, w=parts[3])

    def leaf(self, name, width):
        if name in self.leaf_cache:
            return self.leaf_cache[name]
        value = self.leaf_value(name, width)
        self.leaf_cache[name] = value
        return value

    def leaf_value(self, name, width):
        standard = self.inputs.standard
        if name in GEOMETRY:
            if standard:
                return self.standard_input(name)
            return self.object_to_game(Val(3, self.attribute(name).outputs["Vector"]))
        if name == "Pw":
            return self.space(Val(3, self.new("ShaderNodeNewGeometry").outputs["Position"]), to_game=True, point=True)
        if name in ("Pv", "Pv_n"):
            pv = self.transform(self.leaf("Pw", 3), to_camera=True, point=True)
            return self.vmath("NORMALIZE", pv) if name == "Pv_n" else pv
        if name in VIEW_SPACE:
            return self.transform(self.leaf(VIEW_SPACE[name], 3), to_camera=True, point=False)
        if name == "linearDepth":
            # (Pc.w - near) / (far - near); Pc.w = -Pv.z for a perspective projection.
            depth_row = self.package["uniforms"].get("envView[22]", [0.1, 10000.0, 9999.9, 1 / 9999.9])
            minus_z = self.math("MULTIPLY", self.component(self.leaf("Pv", 3), 2), Val.of(-1.0))
            return self.math("MULTIPLY", self.math("SUBTRACT", minus_z, Val.of(depth_row[0])), Val.of(depth_row[3]))
        if standard and name in ("aTexCoord0", "aTexCoord1", "aTexCoord2"):
            uv_maps = self.inputs.uv_maps
            index = int(name[-1])
            if index >= len(uv_maps):
                self.warn(f"{name}: no UV map {index}; using 0")
                return Val.of(0.0, 0.0, 0.0, 1.0)
            node = self.attribute(uv_maps[index])
            node.label = f"{name} ({uv_maps[index]})"
            uv = Val(3, node.outputs["Vector"])
            # Blender's v is the game's flipped.
            flipped = self.combine([self.component(uv, 0), self.math("SUBTRACT", Val.of(1.0), self.component(uv, 1))])
            return Val(4, flipped.sock, w=Val.of(1.0))
        if standard and name == "aColor":
            if self.inputs.color is None:  # EEVEE reads a missing attribute as black
                return Val.of(1.0, 1.0, 1.0, 1.0)
            node = self.new("ShaderNodeVertexColor")
            node.layer_name = self.inputs.color
            node.label = f"Vertex colour ({self.inputs.color or 'active'})"
            return Val(4, node.outputs["Color"], w=Val(1, node.outputs["Alpha"]))
        if standard and name == "aPosition":
            # Model-space position: the object-space offset, in game axes and units (deformed, unlike the game's).
            node = self.new("ShaderNodeVectorTransform")
            node.vector_type = "VECTOR"
            node.convert_from, node.convert_to = "OBJECT", "WORLD"
            self.feed(node.inputs[0], Val(3, self.new("ShaderNodeTexCoord").outputs["Object"]))
            return Val(4, self.space(Val(3, node.outputs[0]), to_game=True, point=True).sock, w=Val.of(1.0))
        if standard and name == "aTangent1":
            self.warn("aTangent1 (a second tangent) has no standard source; using 0")
            return Val.of(0.0, 0.0, 0.0, 0.0)
        if name in ("aTexCoord0", "aTexCoord1", "aTexCoord2", "aPosition"):
            return Val(4, self.attribute(name).outputs["Vector"], w=Val.of(1.0))
        if name == "aTangent1":
            node = self.attribute(name)
            return Val(4, node.outputs["Color"], w=Val(1, node.outputs["Alpha"]))
        if name == "gl_FrontFacing":
            geometry = self.new("ShaderNodeNewGeometry")
            return self.math("SUBTRACT", Val.of(1.0), Val(1, geometry.outputs["Backfacing"]))
        if name == "Pc":
            return self.project(self.leaf("Pv", 3), point=True)
        if name == "aColor":
            node = self.attribute(name)
            return Val(4, node.outputs["Color"], w=Val(1, node.outputs["Alpha"]))
        if name in ("view", "invView", "projView") or f"{name}[0]" in self.package["uniforms"]:
            return Val.of(0.0)  # matrix names: mulDir/mulPoint read them from the node, not as values
        if name.startswith("cMat."):
            return self.parameter(name, width)
        if name == "dirLightViewDir" and self.package.get("lightingInfo"):
            # The direction towards the area's light, in view space for the current camera (as the studio computes it
            # each frame); w is the U at which to read the light colour map.
            toward = self.lighting_frame(Val.of(*self.package["lightingInfo"]["lightToward"]), to_lighting=False)
            view = self.vmath("NORMALIZE", self.transform(toward, to_camera=True, point=False))
            view.sock.node.label = "Light direction (view)"
            return Val(4, view.sock, w=Val.of(1.0))
        values = self.package["uniforms"].get(name)
        if values is not None:
            values = list(values)
            if width == 1:
                return Val.of(values[0])
            return Val(4, const=tuple((values + [0.0] * 4)[:4]))
        self.warn(f"no value for input {name}; using 0")
        return Val.of(*([0.0] * max(width, 1)))

    # ---- material parameters ----

    def parameter(self, name, width):
        """A cMat value as a group input (colour, vector or float; a vector's w is a separate input when read)."""
        label = name[len("cMat."):]
        values = list(self.material["uniforms"].get(name) or [0.0])
        interface = self.tree.interface
        if width == 1:
            item = interface.new_socket(name=label, in_out="INPUT", socket_type="NodeSocketFloat")
            item.default_value = values[0]
            self.parameters[name] = (label, None)
            return Val(1, self.group_input(label).outputs[label])
        colour = "color" in label or "colour" in label
        item = interface.new_socket(name=label, in_out="INPUT", socket_type="NodeSocketColor" if colour else "NodeSocketVector")
        xyz = tuple((values + [0.0] * 4)[:3])
        item.default_value = xyz + (1.0,) if colour else xyz
        w_label = None
        if name in self.reads_w:
            w_label = label + " W"
            w_item = interface.new_socket(name=w_label, in_out="INPUT", socket_type="NodeSocketFloat")
            w_item.default_value = (values + [0.0] * 4)[3]
        self.parameters[name] = (label, w_label)
        node = self.group_input(label, *([w_label] if w_label else []))
        return Val(4, node.outputs[label], w=Val(1, node.outputs[w_label]) if w_label else Val.of(0.0))

    def group_input(self, *names):
        """A Group Input node next to where its value is used, showing only these sockets."""
        node = self.new("NodeGroupInput")
        self.input_nodes.append((node, names))
        return node

    def hide_unused_inputs(self):
        for node, names in self.input_nodes:
            for socket in node.outputs:
                socket.hide = socket.name not in names

    # ---- textures ----

    def image(self, relative, color_space):
        return load_image(self.base_dir, relative, color_space)

    def blender_uv(self, coords):
        """Game UVs have v pointing down the image; Blender's point up."""
        u, v = self.component(coords, 0), self.component(coords, 1)
        return self.combine([u, self.math("SUBTRACT", Val.of(1.0), v)])

    def sample(self, symbol, args, lod):
        sampler = self.material["samplers"].get(symbol, {"engine": "white"})
        engine = sampler.get("engine")
        if engine in ("materialCube", "materialSphere"):
            files, source = self.category_light(engine)
            if files is None:
                return Val.of(0.0, 0.0, 0.0, 0.0)  # no sphere map: the studio binds black
            images = [self.image(f, "Non-Color") for f in files]
            node = self.new("ShaderNodeGroup")
            if engine == "materialCube":
                node.node_tree = groups.cube_sampler(f"SMO Cube ({source})", images)
                node.label = f"{symbol}: material light cube ({source})"
                direction = self.vector_part(args[0])
                if self.lighting_empty is not None:
                    # Cube coordinates are the world direction with z negated (SMO's cube convention): turn the direction.
                    flip = Val.of(1.0, 1.0, -1.0)
                    direction = self.vmath("MULTIPLY", self.lighting_frame(self.vmath("MULTIPLY", direction, flip), to_lighting=True), flip)
                self.feed(node.inputs["Vector"], direction)
            else:
                node.node_tree = groups.sphere_sampler(f"SMO Sphere ({source})", images)
                node.label = f"{symbol}: material light sphere ({source})"
                self.feed(node.inputs["Vector"], self.blender_uv(args[0]))
            self.feed(node.inputs["LOD"], self.scalar(lod) if lod is not None else Val.of(0.0))
            return Val(4, node.outputs["Color"], w=Val(1, node.outputs["Alpha"]))
        if engine == "directionalLightColor":
            image = self.image(self.package["environment"]["directionalLightColor"], "Non-Color")
            if args[0].const is not None:
                # The game reads it at a fixed texel: evaluate here, as Blender 5.2 samples constant coordinates wrongly.
                return Val.of(*sample_clamped(image, args[0].const[0], args[0].const[1] if len(args[0].const) > 1 else 0.5))
            return self.texture(image, args[0], "EXTEND", f"{symbol}: directional light colour")
        if engine == "black":
            return Val.of(0.0, 0.0, 0.0, 0.0)
        if engine == "noise":
            return self.noise(symbol, args[0])
        if engine == "white" or engine is not None:
            if engine != "white":
                self.warn(f"engine sampler {symbol} ({engine}) not supported; white")
            return Val.of(1.0, 1.0, 1.0, 1.0)
        texture = self.package["textures"].get(sampler["texture"])
        if texture is None:  # not exported (a format the exporter can't decode): the studio's fallback is white
            self.warn(f"{symbol}: texture {sampler['texture']} not in the package; white")
            return Val.of(1.0, 1.0, 1.0, 1.0)
        wrap = sampler.get("wrap", ["repeat", "repeat"])
        return self.texture(self.image(texture["file"], texture["colorSpace"]), args[0], wrap, f"{symbol}: {sampler['texture']}")

    # Blender's noise frequency for the engine's procedural textures (the game's own isn't in the data).
    NOISE_SCALE = 4.0

    def noise(self, symbol, coords):
        """The engine's procedural noise texture (PerlinFbm and the like, generated at run time): Blender's fBm noise
        at the same coordinates stands in."""
        node = self.new("ShaderNodeTexNoise")
        node.label = f"{symbol}: procedural noise (Blender's stands in)"
        if coords.width >= 3:
            node.noise_dimensions = "3D"
            self.feed(node.inputs["Vector"], self.vector_part(coords))
        else:
            node.noise_dimensions = "2D"
            self.feed(node.inputs["Vector"], self.combine([self.component(coords, 0), self.component(coords, 1), Val.of(0.0)]))
        node.inputs["Scale"].default_value = self.NOISE_SCALE
        fac = Val(1, node.outputs["Fac"])
        return Val(4, self.combine([fac, fac, fac]).sock, w=fac)

    def category_light(self, kind):
        """The image files of the material's category light (cube or sphere) and a name for them. Stage lighting has
        them per category; a category without a cube falls back to Cafe Shader Studio's (as the studio does), one
        without a sphere map has none."""
        environment = self.package["environment"]
        category = self.material.get("category", "")
        entry = environment.get("categories", {}).get(category) or {}
        if entry.get(kind):
            info = self.package.get("lightingInfo") or {}
            return entry[kind], f"{info.get('stage', 'stage')} {info.get('areaIndex', 0)} {category}"
        if kind == "materialCube":
            return environment["materialCube"], "Cafe Shader Studio"
        return None, None

    # Sampler wrap modes → Image Texture extensions. Mirror-once is approximated by clamping.
    EXTENSIONS = {"repeat": "REPEAT", "mirror": "MIRROR", "clamp": "EXTEND", "mirrorOnce": "EXTEND"}

    def texture(self, image, coords, wrap, label):
        """A bilinear sample with the sampler's wrap per axis (u, v), or one extension for both. An Image Texture has
        one extension, so it takes the first axis that doesn't clamp, and the other axis is wrapped in the coordinates:
        clamped to half a texel inside the edges (exactly clamp-to-edge), or fract / ping-pong for repeat / mirror (a
        one-texel seam where it wraps)."""
        kinds = [self.EXTENSIONS.get(w, "REPEAT") for w in wrap] if isinstance(wrap, (list, tuple)) else [wrap, wrap]
        extension = next((k for k in kinds if k != "EXTEND"), "EXTEND")
        node = self.new("ShaderNodeTexImage")
        node.image = image
        node.label = label
        node.interpolation = "Linear"
        node.extension = extension
        uv = self.blender_uv(coords)
        if kinds[0] != extension or kinds[1] != extension:
            parts = []
            for axis, (kind, size) in enumerate(zip(kinds, image.size)):
                c = self.component(uv, axis)
                if kind != extension:
                    if kind == "EXTEND":
                        half = 0.5 / max(size, 1)
                        c = self.math("MINIMUM", self.math("MAXIMUM", c, Val.of(half)), Val.of(1 - half))
                    elif kind == "REPEAT":
                        c = self.math("FRACT", c)
                    else:
                        c = self.math("PINGPONG", c, Val.of(1.0))
                parts.append(c)
            uv = self.combine(parts)
        self.feed(node.inputs["Vector"], uv)
        return Val(4, node.outputs["Color"], w=Val(1, node.outputs["Alpha"]))

    # ---- trace nodes ----

    def build(self):
        nodes = self.program["nodes"]
        depth = [0] * len(nodes)
        for index, node in enumerate(nodes):
            depth[index] = 1 + max((depth[i] for i in node_inputs(node)), default=0)
        # Which channel's band each node goes in: the first channel (in CHANNELS order) that reads it.
        owner = {}
        roots = [(key, self.program["channels"][key]) for key, _, _ in CHANNELS if key in self.program["channels"]]
        roots += [("discard", i) for i in self.program.get("discard", [])]
        for band, root in roots:
            stack = [root]
            while stack:
                i = stack.pop()
                if i in owner:
                    continue
                owner[i] = band
                stack.extend(node_inputs(nodes[i]))
        # cMat vectors whose w the program reads get a separate W input.
        self.reads_w = {nodes[n["a"]]["n"] for n in nodes
                        if n["k"] == "swz" and "w" in n["m"] and nodes[n["a"]]["k"] == "leaf"
                        and nodes[n["a"]]["n"].startswith("cMat.")}
        for index, node in enumerate(nodes):
            self.column = depth[index]
            self.band = owner.get(index, "lightBuf")
            self.vals[index] = self.evaluate(node)
        return self.vals

    def evaluate(self, node):
        kind, width = node["k"], node["w"]
        v = self.vals
        if kind == "const":
            return Val.of(node["v"])
        if kind == "leaf":
            return self.leaf(node["n"], width)
        if kind == "sampler":
            return Val(0, const=(node["n"],))
        if kind == "swz":
            return self.swizzle(v[node["a"]], node["m"])
        if kind == "un":
            a = v[node["a"]]
            if node["op"] == "-":
                if a.width == 1:
                    return self.math("MULTIPLY", a, Val.of(-1.0))
                return self.elementwise(a, Val.of(-1.0), "MULTIPLY", "MULTIPLY")
            if node["op"] == "!":
                return self.math("SUBTRACT", Val.of(1.0), a)
            self.warn(f"unary {node['op']} not supported")
            return Val.of(0.0)
        if kind == "bin":
            return self.binary(node["op"], v[node["a"]], v[node["b"]])
        if kind == "sel":
            return self.select(v[node["c"]], v[node["t"]], v[node["f"]])
        if kind == "call":
            return self.call(node["f"], [v[i] for i in node["a"]], node, width)
        raise ValueError(kind)

    def swizzle(self, val, mask):
        if len(mask) == 1:
            return self.component(val, "xyzw".index(mask))
        if val.const is not None:
            return Val.of(*[self.component(val, "xyzw".index(c)).const[0] for c in mask])
        if mask == "xyzw"[:len(mask)] and val.width >= len(mask):
            # Leading components in order: the same socket (a 2-vector just ignores z).
            return val if len(mask) == 4 else Val(len(mask), val.sock)
        return self.combine([self.component(val, "xyzw".index(c)) for c in mask])

    def binary(self, op, a, b):
        if op in BINARY_SCALAR and op not in ("&&", "||"):
            return self.elementwise(a, b, BINARY_SCALAR[op], BINARY_VECTOR.get(op))
        if op in ("&&", "||"):
            return self.math(BINARY_SCALAR[op], a, b)
        if op in ("<", ">", "<=", ">=", "==", "!="):
            def compare(x, y):
                if op == "<":
                    return self.math("LESS_THAN", x, y)
                if op == ">":
                    return self.math("GREATER_THAN", x, y)
                if op == "<=":
                    return self.math("SUBTRACT", Val.of(1.0), self.math("GREATER_THAN", x, y))
                if op == ">=":
                    return self.math("SUBTRACT", Val.of(1.0), self.math("LESS_THAN", x, y))
                equal = self.math("COMPARE", x, y, Val.of(0.0))
                return equal if op == "==" else self.math("SUBTRACT", Val.of(1.0), equal)
            return compare(a, b) if max(a.width, b.width) == 1 else self.zip_components(a, b, compare)
        if op == "<<" and b.const is not None:
            return self.math("MULTIPLY", a, Val.of(2.0 ** b.const[0]))
        if op == ">>" and b.const is not None:
            return self.math("FLOOR", self.math("DIVIDE", a, Val.of(2.0 ** b.const[0])))
        self.warn(f"operator {op} not supported")
        return Val.of(0.0)

    def call(self, f, args, node, width):
        if f.startswith("texture") or f.startswith("texel"):
            symbol = args[0].const[0]
            lod = args[2] if f == "textureLod" and len(args) > 2 else None
            return self.sample(symbol, args[1:], lod)
        if f in ("vec2", "vec3", "vec4"):
            parts = []
            for a in args:
                parts += [a] if a.width == 1 else [self.component(a, i) for i in range(a.width)]
            parts = parts * int(f[-1]) if len(parts) == 1 else parts
            result = self.combine(parts)
            result.width = int(f[-1])
            return result
        if f == "saturate":
            if args[0].width == 1:
                return self.math("ADD", args[0], Val.of(0.0), clamp=True)
            return self.clamp_vector(args[0], Val.of(0.0), Val.of(1.0))
        if f == "clamp":
            if width == 1:
                return self.math("MINIMUM", self.math("MAXIMUM", args[0], args[1]), args[2])
            return self.clamp_vector(*args)
        if f == "normalize":
            return self.vmath("NORMALIZE", args[0])
        if f == "dot":
            return self.vmath("DOT_PRODUCT", args[0], args[1], output=1)
        if f == "length":
            return self.vmath("LENGTH", args[0], output=1)
        if f == "cross":
            return self.vmath("CROSS_PRODUCT", args[0], args[1])
        if f in ("mulDir", "mulPoint"):
            matrix = self.program["nodes"][node["a"][0]]["n"]
            if matrix in ("view", "invView"):
                return self.transform(args[1], to_camera=matrix == "view", point=f == "mulPoint")
            if matrix == "projView":
                view = self.transform(args[1], to_camera=True, point=f == "mulPoint")
                return self.project(view, point=f == "mulPoint")
            rows = [self.package["uniforms"].get(f"{matrix}[{r}]") for r in range(3)]
            if all(rows):
                # An engine matrix with known values (addInfo, shape): row r · v (+ w for a point).
                vector = self.vector_part(args[1])
                parts = []
                for row in rows:
                    value = self.vmath("DOT_PRODUCT", vector, Val.of(*row[:3]), output=1)
                    parts.append(self.math("ADD", value, Val.of(row[3])) if f == "mulPoint" else value)
                return self.combine(parts)
            self.warn(f"{f}({matrix}) not supported")
            return Val.of(0.0, 0.0, 0.0)
        if f == "mix":
            return self.select_mix(*args)
        if f in ("float", "double", "precise"):
            return args[0]
        if f == "exp2":
            return self.map_scalar(args[0], lambda x: self.math("POWER", Val.of(2.0), x))
        if f == "log2":
            return self.map_scalar(args[0], lambda x: self.math("LOGARITHM", x, Val.of(2.0)))
        if f == "step":
            return self.zip_components(args[1], args[0], lambda x, e: self.math("SUBTRACT", Val.of(1.0), self.math("LESS_THAN", x, e))) \
                if max(args[0].width, args[1].width) > 1 else self.math("SUBTRACT", Val.of(1.0), self.math("LESS_THAN", args[1], args[0]))
        if f in SCALAR_FUNCTIONS:
            op, extra = SCALAR_FUNCTIONS[f]
            if width == 1:
                return self.math(op, *args, *[Val.of(e) for e in extra])
            if f in VECTOR_FUNCTIONS and width <= 3:
                result = self.vmath(VECTOR_FUNCTIONS[f], *args)
                result.width = width
                return result
            if len(args) == 1:
                return self.per_component(args[0], lambda x: self.math(op, x, *[Val.of(e) for e in extra]))
            return self.zip_components(args[0], args[1], lambda x, y: self.math(op, x, y))
        self.warn(f"function {f} not supported")
        return Val.of(*([0.0] * max(width, 1)))

    def map_scalar(self, val, fn):
        return fn(val) if val.width == 1 else self.per_component(val, fn)

    def clamp_vector(self, val, low, high):
        result = self.vmath("MINIMUM", self.vmath("MAXIMUM", val, low), high)
        result.width = min(val.width, 3)
        if val.width == 4:
            result.width = 4
            result.w = self.math("MINIMUM", self.math("MAXIMUM", self.component(val, 3), self.scalar(low)), self.scalar(high))
        return result

    def select_mix(self, a, b, t):
        """GLSL mix(a, b, t) = a + (b - a) * t."""
        return self.elementwise(a, self.elementwise(self.elementwise(b, a, "SUBTRACT", "SUBTRACT"), t, "MULTIPLY", "MULTIPLY"), "ADD", "ADD")


CHANNEL_AOVS = {
    "lightBuf": ("smo_lightBuf", "COLOR"),
    "baseColor": ("smo_baseColor", "COLOR"),
    "normal": ("smo_normal", "COLOR"),
    "roughness": ("smo_roughness", "VALUE"),
    "metalness": ("smo_metalness", "VALUE"),
}


def build_group(name, package, program, material, base_dir, report, lighting_empty=None, inputs=None):
    """The node group computing one material's channels from its program, with its cMat values as inputs."""
    group = bpy.data.node_groups.new(name, "ShaderNodeTree")
    builder = MaterialBuilder(group, package, program, material, base_dir, report, lighting_empty, inputs)
    values = builder.build()

    outputs = [(key, label, kind) for key, label, kind in CHANNELS if key in program["channels"]]
    discards = [values[i] for i in program.get("discard", [])]
    if discards:
        outputs.append(DISCARD)
    for _, label, kind in outputs:
        group.interface.new_socket(name=label, in_out="OUTPUT", socket_type=kind)

    builder.band = "discard"
    hit = None
    for d in discards:
        hit = d if hit is None else builder.math("MAXIMUM", hit, d)

    bottom, last_column = builder.layout([key for key, _, _ in CHANNELS] + ["discard"])
    out = group.nodes.new("NodeGroupOutput")
    out.location = ((last_column + 2) * COLUMN, 0)
    for key, label, kind in outputs:
        val = hit if key == "discard" else values[program["channels"][key]]
        socket = out.inputs[label]
        if kind == "NodeSocketFloat":
            builder.feed(socket, builder.scalar(val))
        else:
            builder.feed(socket, builder.vector_part(val))
    builder.hide_unused_inputs()
    return group, builder.parameters


# The material's node running its program. Its inputs are named after the cMat values they hold (tex_mtx0[4],
# const_color0 and, when the program reads its alpha, "const_color0 W"), so material animations can key them.
GROUP_NODE = "SMO Game Shader"

# Whether lit materials take the sun's shadow from EEVEE (groups.sun_shadow); False builds them without it.
SUN_SHADOWS = True

_dither_noted = [None]


def blended_transmission_breaks():
    """Whether EEVEE drops blended water and glass: Blender 4.x on the Vulkan backend draws nothing for some of
    their large blended shaders (5.0 and later, and OpenGL, draw them), so they are dithered there instead."""
    if bpy.app.version >= (5, 0, 0):
        return False
    try:
        import gpu

        return gpu.platform.backend_type_get() == "VULKAN"
    except (ImportError, SystemError):  # no GPU context (background): the preference picks the backend
        return getattr(bpy.context.preferences.system, "gpu_backend", "OPENGL") == "VULKAN"


# Forward translucent blend modes (forward_xlu) as the builder draws them.
FORWARD_BLEND = {"Opa": "opaque", "Blend": "blend", "Add": "add", "Mul": "multiply"}


def blend_mode(material):
    """How a material's light buffer reaches the scene, from its render infos: "opaque", "blend" (by its alpha), "add"
    (scaled by its alpha), "multiply", or "brighten"/"brighten2"; and whether the deferred sun lights it. cRenderType
    0 is drawn deferred (lit); 3, and cloud layers, forward with forward_xlu (unlit, after the deferred pass); 1 is a
    decal blended into the G-buffer and light buffer with deferred_xlu (lit when it blends the base colour: Bc...).
    LbufAdd adds light (god rays are light on black). LbufMul and LbufMul2 scale the light already there by
    1 + light (2 × light for Mul2), so a stage's light pools brighten the floor in its own colour: half of a pool
    texture is black, which a plain product would turn the floor to (inferred from the game's look; the engine's blend
    state isn't in the shaders). BcMul and FootPrint darken. Packages without render infos blend every translucent
    material by alpha, as the studio draws them."""
    render = material.get("render", {})
    render_type = material.get("options", {}).get("cRenderType", "0")
    if material.get("shaderArchive") == "alRenderCloudLayer" or render_type == "3":
        if render.get("enable_color_blend_custom") == "true":
            return ("add" if render.get("color_blend_rgb_dst_func") == "one" else "blend"), False
        return FORWARD_BLEND.get(render.get("forward_xlu", "Blend"), "blend"), False
    if render_type == "1":
        mode = render.get("deferred_xlu", "BcNrmLbuf")
        if mode.startswith("LbufMul"):
            return ("brighten2" if mode == "LbufMul2" else "brighten"), False
        if "Add" in mode:
            return "add", mode.startswith("Bc")
        if mode in ("BcMul", "FootPrint"):
            return "multiply", False
        return "blend", mode.startswith("Bc")
    return "opaque", True


def build_material(name, package, program, material, base_dir, report, lighting_empty=None, role="actor", inputs=None):
    """A Blender material showing the light buffer as the studio's Cafe Shader Studio view does: the material's group
    (its parameters editable on the group node), an Emission of its light buffer, the alpha test, and one AOV per
    channel (smo_lightBuf, smo_baseColor, ...). Under stage lighting, actors' opaque materials add the deferred sun
    (lighting_empty turns it) and mark the smo_fog AOV; fog and the HDR compose follow in the compositor
    (compositor.py). A sky (role "sky") gets neither, as the studio draws it outside the G-buffer."""
    group, _ = build_group(f"SMO {name}", package, program, material, base_dir, report, lighting_empty, inputs)
    mat = bpy.data.materials.new(name)
    if bpy.app.version < (5, 0, 0):
        mat.use_nodes = True  # always on (and deprecated) from 5.0
    tree = mat.node_tree
    tree.nodes.clear()
    nodes, links = tree.nodes, tree.links

    node = nodes.new("ShaderNodeGroup")
    node.node_tree = group
    node.name = GROUP_NODE  # its inputs are the material's cMat values: what material animations key
    node.location = (0, 0)
    node.width = 260
    mat["smo_game_shader"] = True
    mat["smo_source_archive"] = material.get("archive", "")
    out = nodes.new("ShaderNodeOutputMaterial")
    out.location = (800, 0)
    emission = nodes.new("ShaderNodeEmission")
    emission.location = (400, 100)
    emission.inputs["Strength"].default_value = 1.0
    shader = emission.outputs[0]
    light = node.outputs["Light Buffer"] if "Light Buffer" in node.outputs else None
    # Stage lighting: opaque materials (cRenderType 0) also get the deferred directional light, added to the light
    # buffer as the game's deferred pass does. Translucent ones are drawn after it.
    info = package.get("lightingInfo")
    # Sky shaders (skies, and cloud layers placed as objects) draw outside the G-buffer: no sun, no fog.
    archive = material.get("shaderArchive")
    sky_shader = role == "sky" or archive in ("alRenderSky", "alRenderCloudLayer")
    mode, lit = blend_mode(material)
    lit = lit and not sky_shader
    deferred_opaque = lit and mode == "opaque"
    if info and lit and light is not None and {"Base Color", "Normal"} <= set(node.outputs.keys()):
        sun = nodes.new("ShaderNodeGroup")
        sun.node_tree = groups.deferred_sun()
        sun.label = "Deferred sun"
        sun.location = (350, 350)
        # A program without a metalness channel packs 0 (the compiler folds a constant-0 source out of the packing).
        for socket in ("Base Color", "Normal", "Metalness"):
            if socket in node.outputs:
                links.new(node.outputs[socket], sun.inputs[socket])
        sun.inputs["Light Toward"].default_value = info["lightToward"]
        if lighting_empty is not None:
            frame = nodes.new("ShaderNodeGroup")
            frame.node_tree = groups.lighting_frame(False, lighting_empty)
            frame.label = "Sun direction from the lighting frame"
            frame.location = (100, 450)
            frame.inputs[0].default_value = info["lightToward"]
            links.new(frame.outputs[0], sun.inputs["Light Toward"])
        if SUN_SHADOWS:
            # The sun's shadow, from EEVEE (the SMO Sun Shadow lamp: package.sun_shadow_lamp).
            shadow = nodes.new("ShaderNodeGroup")
            shadow.node_tree = groups.sun_shadow(bpy.context.scene)
            shadow.label = "Sun shadow"
            shadow.location = (100, 650)
            if lighting_empty is not None:
                links.new(frame.outputs[0], shadow.inputs["Light Toward"])
            else:
                shadow.inputs["Light Toward"].default_value = info["lightToward"]
            links.new(shadow.outputs["Shadow"], sun.inputs["Shadow"])
            mat["smo_sun_shadow"] = True  # its meshes receive the SMO Sun Shadow lamp (package.sun_shadow_lamp)
        sun.inputs["Light Color"].default_value = tuple(info["lightColor"]) + (1.0,)
        add = nodes.new("ShaderNodeVectorMath")
        add.operation = "ADD"
        add.label = "Light buffer + deferred sun"
        add.location = (550, 250)
        links.new(light, add.inputs[0])
        links.new(sun.outputs["Color"], add.inputs[1])
        light = add.outputs[0]
        emission.location = (750, 100)
        out.location = (1150, 0)
    if info and deferred_opaque:
        # Fog (over opaque pixels, as the game's fog pass) and the HDR compose (over everything, after translucent
        # surfaces blend in) run once per frame in the compositor (compositor.py); this marks where fog applies.
        mask = nodes.new("ShaderNodeOutputAOV")
        mask.aov_name = compositor.FOG_AOV
        mask.location = (out.location.x, -100)
        # White into a colour AOV, linked: Blender 5 writes no AOV from an unlinked default, and drops a value AOV once
        # a colour AOV is added after the materials exist (compositor.ensure_passes).
        one = nodes.new("ShaderNodeValue")
        one.outputs[0].default_value = 1.0
        one.label = "Fog applies here"
        one.location = (out.location.x - 200, -100)
        links.new(one.outputs[0], mask.inputs["Color"])
    if light is not None:
        links.new(light, emission.inputs["Color"])

    if "Transmission" in node.outputs:
        # Water and glass: the scene behind shows through, scaled by the transmission (the game reads it from the frame
        # buffer; without its refraction offset here).
        through = nodes.new("ShaderNodeBsdfTransparent")
        through.label = "Scene behind (transmission)"
        through.location = (400, -800)
        links.new(node.outputs["Transmission"], through.inputs["Color"])
        both = nodes.new("ShaderNodeAddShader")
        both.label = "Own light + scene behind"
        both.location = (600, -700)
        links.new(through.outputs[0], both.inputs[0])
        links.new(shader, both.inputs[1])
        shader = both.outputs[0]
        if hasattr(mat, "surface_render_method"):
            mat.surface_render_method = "BLENDED"
        else:
            mat.blend_method = "BLEND"
    if mode != "opaque" and light is not None:
        shader = _blend(mat, nodes, links, mode, shader, light, emission, node.outputs.get("Light Alpha"))
        # Translucent surfaces show the faces the game draws: back faces culled where display_face says "front"
        # (cloud layers have no display_face, and are drawn from both sides).
        mat.use_backface_culling = material.get("render", {}).get("display_face") == "front"

    if "Discard" in node.outputs:
        alpha = nodes.new("ShaderNodeMath")
        alpha.operation = "SUBTRACT"
        alpha.inputs[0].default_value = 1.0
        alpha.location = (400, -100)
        links.new(node.outputs["Discard"], alpha.inputs[1])
        mix = nodes.new("ShaderNodeMixShader")
        mix.location = (600, 0)
        transparent = nodes.new("ShaderNodeBsdfTransparent")
        transparent.location = (400, -250)
        links.new(alpha.outputs[0], mix.inputs[0])
        links.new(transparent.outputs[0], mix.inputs[1])
        links.new(shader, mix.inputs[2])
        shader = mix.outputs[0]
        if hasattr(mat, "surface_render_method") and mode == "opaque" and "Transmission" not in node.outputs:
            mat.surface_render_method = "DITHERED"
    links.new(shader, out.inputs["Surface"])

    labels = {key: label for key, label, _ in CHANNELS}
    for row, (channel, (aov_name, aov_type)) in enumerate(CHANNEL_AOVS.items()):
        if labels[channel] not in node.outputs:
            continue
        aov = nodes.new("ShaderNodeOutputAOV")
        aov.aov_name = aov_name
        aov.location = (800, -200 - row * 120)
        links.new(node.outputs[labels[channel]], aov.inputs["Color" if aov_type == "COLOR" else "Value"])
    if "Transmission" in node.outputs and hasattr(mat, "surface_render_method") and blended_transmission_breaks():
        # Dithered keeps the scene behind showing through, but greys its tint.
        mat.surface_render_method = "DITHERED"
        if _dither_noted[0] != report:  # once per import (report is the import's own)
            _dither_noted[0] = report
            report(f"water and glass dithered, as Blender {bpy.app.version_string} on Vulkan draws nothing for some "
                   "blended ones (Preferences > System > Backend: OpenGL, or Blender 5, for the game's tint)")
    return mat


def _blend(mat, nodes, links, mode, shader, light, emission, alpha):
    """The shader for a blended material (blend_mode): over the scene by alpha, added to it scaled by alpha,
    multiplying it (by the light buffer, faded to white by alpha), or brightening it (by 1 + light × alpha, twice the
    light for brighten2). Blender's blended transparency gives the game's blend equations: a transparent BSDF passes
    what is behind, times its colour (above 1 too)."""
    if alpha is not None:
        clamp = nodes.new("ShaderNodeClamp")
        clamp.label = "Light alpha"
        clamp.location = (400, -400)
        links.new(alpha, clamp.inputs["Value"])
        alpha = clamp.outputs[0]
    clear = nodes.new("ShaderNodeBsdfTransparent")
    clear.location = (400, -550)
    if mode == "blend":
        if alpha is None:
            return shader
        mix = nodes.new("ShaderNodeMixShader")
        mix.label = "Blend by light alpha"
        mix.location = (600, -300)
        links.new(alpha, mix.inputs[0])
        links.new(clear.outputs[0], mix.inputs[1])
        links.new(shader, mix.inputs[2])
        shader = mix.outputs[0]
    elif mode == "add":
        if alpha is not None:
            links.new(alpha, emission.inputs["Strength"])
        add = nodes.new("ShaderNodeAddShader")
        add.label = "Add light (scaled by light alpha)"
        add.location = (600, -300)
        links.new(clear.outputs[0], add.inputs[0])
        links.new(shader, add.inputs[1])
        shader = add.outputs[0]
    elif mode in ("brighten", "brighten2"):  # what is behind times 1 + k · light · alpha
        weight = nodes.new("ShaderNodeMath")
        weight.operation = "MULTIPLY"
        weight.label = "Light alpha × 2 (LbufMul2)" if mode == "brighten2" else "Light alpha"
        weight.location = (200, -650)
        weight.inputs[1].default_value = 2.0 if mode == "brighten2" else 1.0
        if alpha is not None:
            links.new(alpha, weight.inputs[0])
        else:
            weight.inputs[0].default_value = 1.0
        tint = nodes.new("ShaderNodeVectorMath")
        tint.operation = "MULTIPLY_ADD"
        tint.label = "Brighten by light"
        tint.location = (400, -650)
        links.new(light, tint.inputs[0])
        links.new(weight.outputs[0], tint.inputs[1])
        tint.inputs[2].default_value = (1.0, 1.0, 1.0)
        links.new(tint.outputs[0], clear.inputs["Color"])
        shader = clear.outputs[0]
    else:  # multiply: what is behind times mix(1, light, alpha)
        offset = nodes.new("ShaderNodeVectorMath")
        offset.operation = "SUBTRACT"
        offset.location = (200, -650)
        links.new(light, offset.inputs[0])
        offset.inputs[1].default_value = (1.0, 1.0, 1.0)
        tint = nodes.new("ShaderNodeVectorMath")
        tint.operation = "MULTIPLY_ADD"
        tint.label = "Multiply by light (faded by alpha)"
        tint.location = (400, -650)
        links.new(offset.outputs[0], tint.inputs[0])
        if alpha is not None:
            links.new(alpha, tint.inputs[1])
        else:
            tint.inputs[1].default_value = (1.0, 1.0, 1.0)
        tint.inputs[2].default_value = (1.0, 1.0, 1.0)
        links.new(tint.outputs[0], clear.inputs["Color"])
        shader = clear.outputs[0]
    if hasattr(mat, "surface_render_method"):
        mat.surface_render_method = "BLENDED"
    else:
        mat.blend_method = "BLEND"
    return shader
