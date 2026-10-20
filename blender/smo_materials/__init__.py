"""SMO Materials: imports Super Mario Odyssey actors exported by BlenderExport, with materials rebuilt as node graphs
from the game's own shader programs."""

import bpy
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
            objects, _, _ = package.load(self.filepath, report=messages.append)
        except (OSError, ValueError, KeyError) as error:
            self.report({"ERROR"}, str(error))
            return {"CANCELLED"}
        for message in messages:
            self.report({"WARNING"}, message)
        self.report({"INFO"}, f"Imported {len(objects)} meshes")
        return {"FINISHED"}


def menu_import(self, context):
    self.layout.operator(SMO_OT_import_package.bl_idname, text="SMO Package (.json)")


def register():
    bpy.utils.register_class(SMO_OT_import_package)
    bpy.types.TOPBAR_MT_file_import.append(menu_import)


def unregister():
    bpy.types.TOPBAR_MT_file_import.remove(menu_import)
    bpy.utils.unregister_class(SMO_OT_import_package)
