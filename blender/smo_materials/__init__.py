"""SMO Materials: imports Super Mario Odyssey actors exported by BlenderExport, with materials rebuilt as node graphs
from the game's own shader programs."""

import bpy
from bpy.app.handlers import persistent
from bpy.props import StringProperty
from bpy_extras.io_utils import ImportHelper

from . import package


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
        if data.get("lightingInfo") and context.screen is not None:
            # Stage fog and tone mapping run in the compositor: show it in Rendered viewports too.
            for area in context.screen.areas:
                for space in area.spaces:
                    if space.type == "VIEW_3D" and hasattr(space.shading, "use_compositor"):
                        space.shading.use_compositor = "ALWAYS"
        for message in messages:
            self.report({"WARNING"}, message)
        self.report({"INFO"}, f"Imported {len(objects)} meshes")
        return {"FINISHED"}


def menu_import(self, context):
    self.layout.operator(SMO_OT_import_package.bl_idname, text="SMO Package (.json)")


@persistent
def follow_active_camera(scene, *_):
    """Keeps imported skies on the active camera when it changes (switched, camera markers, a new far clip)."""
    package.follow_active_camera(scene)


HANDLERS = (bpy.app.handlers.depsgraph_update_post, bpy.app.handlers.frame_change_pre)


def register():
    bpy.utils.register_class(SMO_OT_import_package)
    bpy.types.TOPBAR_MT_file_import.append(menu_import)
    for handlers in HANDLERS:
        handlers.append(follow_active_camera)


def unregister():
    for handlers in HANDLERS:
        if follow_active_camera in handlers:
            handlers.remove(follow_active_camera)
    bpy.types.TOPBAR_MT_file_import.remove(menu_import)
    bpy.utils.unregister_class(SMO_OT_import_package)
