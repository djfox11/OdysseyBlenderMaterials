"""Copies the material builder into the Odyssey Toolkit (odyssey_toolkit/game_shaders), which vendors it.

    python tools/sync_toolkit.py <toolkit repo>

The Toolkit's copy is not edited by hand: change blender/smo_materials here and sync. Only the builder modules go
(no operators or registration: the Toolkit has its own).
"""

import argparse
import sys
from pathlib import Path

SOURCE = Path(__file__).resolve().parents[1] / "blender" / "smo_materials"
MODULES = ("compositor.py", "graph.py", "groups.py", "package.py")
INIT = '''"""Odyssey's own shaders as Blender node materials (game_shader_apply).

Vendored from OdysseyBlenderMaterials (blender/smo_materials): change it there
and copy it with that repository's tools/sync_toolkit.py, not by hand here.
The materials are built from packages that smo-materials.exe writes.
"""
'''


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("toolkit", type=Path, help="the Odyssey Toolkit repository")
    args = parser.parse_args()
    target = args.toolkit / "odyssey_toolkit" / "game_shaders"
    if not (args.toolkit / "odyssey_toolkit" / "blender_manifest.toml").is_file():
        sys.exit(f"{args.toolkit} is not the Odyssey Toolkit repository")
    target.mkdir(exist_ok=True)
    changed = []
    files = {name: (SOURCE / name).read_text(encoding="utf-8") for name in MODULES}
    files["__init__.py"] = INIT
    for name, text in files.items():
        path = target / name
        if not path.is_file() or path.read_text(encoding="utf-8") != text:
            path.write_text(text, encoding="utf-8", newline="\n")
            changed.append(name)
    print(f"{target}: {', '.join(changed) if changed else 'up to date'}")


if __name__ == "__main__":
    main()
