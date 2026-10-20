"""SMO Materials: imports Super Mario Odyssey actors exported by BlenderExport, with materials rebuilt as node graphs
from the game's own shader programs, or applies a package's materials to meshes another importer made."""

import bpy
from bpy.app.handlers import persistent
from bpy.props import FloatProperty, StringProperty
from bpy_extras.io_utils import ImportHelper

from . import graph, package


def _show_compositor(context):
    """Stage fog and tone mapping run in the compositor: show it in Rendered viewports too."""
    if context.screen is None:
        return
    for area in context.screen.areas:
        for space in area.spaces:
            if space.type == "VIEW_3D" and hasattr(space.shading, "use_compositor"):
                space.shading.use_compositor = "ALWAYS"


class SMO_OT_import_package(bpy.types.Operator, ImportHelper):
    """Import an SMO actor package (package.json written by BlenderExport)"""

    bl_idname = "smo.import_package"
    bl_label = "Import SMO Package"
    bl_options = {"REGISTER", "UNDO"}

    filename_ext = ".json"
    filter_glob: StringProperty(default="package.json;*.json", options={"HIDDEN"})

    def execute(self, context):
        messages = []
        try:
            objects, _, data = package.load(self.filepath, report=messages.append)
        except (OSError, ValueError, KeyError) as error:
            self.report({"ERROR"}, str(error))
            return {"CANCELLED"}
        if data.get("lightingInfo"):
            _show_compositor(context)
        for message in messages:
            self.report({"WARNING"}, message)
        self.report({"INFO"}, f"Imported {len(objects)} meshes")
        return {"FINISHED"}


class SMO_OT_apply_materials(bpy.types.Operator, ImportHelper):
    """Put an SMO package's materials on the selected meshes (made by another importer): material slots named like
    the package's materials get them, reading the meshes' normals, UV maps and colour attribute"""

    bl_idname = "smo.apply_materials"
    bl_label = "Apply SMO Materials"
    bl_options = {"REGISTER", "UNDO"}

    filename_ext = ".json"
    filter_glob: StringProperty(default="package.json;*.json", options={"HIDDEN"})
    unit: FloatProperty(name="Game Unit", description="Blender units per game unit (the game measures in centimetres)",
                        default=1.0, min=1e-6, soft_max=10.0)
    uv_maps: StringProperty(name="UV Maps", description="The meshes' UV maps for the game's UV sets 0, 1, 2, comma separated",
                            default="UVMap")
    color: StringProperty(name="Colour Attribute", description="The vertex colour attribute (empty: the active one)",
                          default="")

    @classmethod
    def poll(cls, context):
        return any(o.type == "MESH" for o in context.selected_objects)

    def execute(self, context):
        messages = []
        inputs = graph.MeshInputs(standard=True, uv_maps=[n.strip() for n in self.uv_maps.split(",") if n.strip()] or ["UVMap"],
                                  color=self.color)
        try:
            count = package.apply(self.filepath, context.selected_objects, inputs, self.unit, report=messages.append)
        except (OSError, ValueError, KeyError) as error:
            self.report({"ERROR"}, str(error))
            return {"CANCELLED"}
        _show_compositor(context)
        for message in messages:
            self.report({"WARNING"}, message)
        self.report({"INFO"}, f"Applied SMO materials to {count} material slots")
        return {"FINISHED"}


def menu_import(self, context):
    self.layout.operator(SMO_OT_import_package.bl_idname, text="SMO Package (.json)")


def menu_object(self, context):
    self.layout.operator(SMO_OT_apply_materials.bl_idname)


@persistent
def follow_active_camera(scene, *_):
    """Keeps imported skies on the active camera when it changes (switched, camera markers, a new far clip)."""
    package.follow_active_camera(scene)


HANDLERS = (bpy.app.handlers.depsgraph_update_post, bpy.app.handlers.frame_change_pre)
CLASSES = (SMO_OT_import_package, SMO_OT_apply_materials)


def register():
    for cls in CLASSES:
        bpy.utils.register_class(cls)
    bpy.types.TOPBAR_MT_file_import.append(menu_import)
    bpy.types.VIEW3D_MT_object.append(menu_object)
    for handlers in HANDLERS:
        handlers.append(follow_active_camera)


def unregister():
    for handlers in HANDLERS:
        if follow_active_camera in handlers:
            handlers.remove(follow_active_camera)
    bpy.types.VIEW3D_MT_object.remove(menu_object)
    bpy.types.TOPBAR_MT_file_import.remove(menu_import)
    for cls in reversed(CLASSES):
        bpy.utils.unregister_class(cls)
