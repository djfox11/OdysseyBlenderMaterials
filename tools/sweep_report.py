"""Merges ModelSweep shards: python tools/sweep_report.py <sweep dir>

Writes <sweep dir>/report.md (what failed, what's unusual, most frequent first) and <sweep dir>/programs.json (every
program's graph once, with a material that uses it and the texture table) for tools/blender/sweep.py.
"""

import collections
import glob
import json
import os
import sys

sweep = sys.argv[1]
records = []
for path in sorted(glob.glob(os.path.join(sweep, "archives-*.jsonl"))):
    with open(path, encoding="utf-8") as f:
        records += [json.loads(line) for line in f if line.strip()]
programs, examples, textures = {}, {}, {}
for path in sorted(glob.glob(os.path.join(sweep, "programs-*.json"))):
    with open(path, encoding="utf-8") as f:
        shard = json.load(f)
    for key, program in shard["programs"].items():
        if key in programs:
            programs[key]["uses"] = programs[key].get("uses", 0) + program.get("uses", 0)
        else:
            programs[key] = program
            examples[key] = shard["examples"][key]
    textures.update(shard["textures"])

kinds = collections.Counter(r["kind"] for r in records)
models = [r for r in records if r["kind"] == "model"]
materials = [(r, m) for r in models for m in r.get("materials", [])]
failed_materials = [(r, m) for r, m in materials if "error" in m]
errors = [r for r in records if r["kind"] == "error"]
texture_errors = collections.Counter()
for r in models:
    for name, message in r.get("textureErrors", {}).items():
        texture_errors[(name, message)] += 1
categories = collections.Counter(m.get("category") for _, m in materials)
render_types = collections.Counter(m.get("renderType") for _, m in materials if "error" not in m)
translucent = sum(1 for _, m in materials if m.get("translucent"))
wraps = collections.Counter()
for _, m in materials:
    for sampler in m.get("samplers", {}).values():
        if "wrap" in sampler:
            wraps[tuple(sampler["wrap"])] += 1
engines = collections.Counter(s["engine"] for _, m in materials for s in m.get("samplers", {}).values() if "engine" in s)
notes = collections.Counter()
for key, program in programs.items():
    for note in program.get("notes", []):
        head = note.split(":")[0] if note.startswith("inputs without a value") else note[:110]
        notes[head] += 1
missing_inputs = collections.Counter()
for program in programs.values():
    for note in program.get("notes", []):
        if note.startswith("inputs without a value"):
            for leaf in note.split(":", 1)[1].split(","):
                missing_inputs[leaf.strip()] += 1
warnings = collections.Counter(w for r in models for w in r.get("warnings", []))
slowest = sorted(records, key=lambda r: -r.get("seconds", 0))[:10]

lines = ["# Model sweep", ""]
lines.append(f"- Archives: {len(records)} ({', '.join(f'{k} {v}' for k, v in kinds.most_common())})")
lines.append(f"- Model archives with meshes posed: {sum(1 for r in models if r.get('meshes'))}; meshes {sum(r.get('meshes', 0) for r in models)}")
lines.append(f"- Materials: {len(materials)} ({len(failed_materials)} failed); programs {len(programs)}; translucent {translucent}")
lines.append(f"- Textures decoded: {len(textures)}; failed {len(texture_errors)}")
lines.append(f"- Total sweep time: {sum(r.get('seconds', 0) for r in records) / 60:.1f} CPU-min")
lines += ["", "## Archive errors", ""] + [f"- `{r['archive']}`: {r['error']} ({r.get('stack')})" for r in errors][:40]
by_message = collections.Counter(m["error"].split(":")[0] + ": " + m["error"].split(":", 1)[1][:90] for _, m in failed_materials)
lines += ["", "## Material errors", ""] + [f"- {n}× {msg}" for msg, n in by_message.most_common(30)]
lines += ["", "## Texture decode failures", ""] + [f"- `{name}` ({n} archives): {msg}" for (name, msg), n in texture_errors.most_common(30)]
lines += ["", "## Loader warnings", ""] + [f"- {n}× {w}" for w, n in warnings.most_common(30)]
lines += ["", "## Program notes (programs with each)", ""] + [f"- {n}× {note}" for note, n in notes.most_common(40)]
lines += ["", "## Inputs without a value (programs)", ""] + [f"- {n}× `{leaf}`" for leaf, n in missing_inputs.most_common(30)]
lines += ["", "## Light categories (materials)", ""] + [f"- {c}: {n}" for c, n in categories.most_common()]
lines += ["", "## Render types (cRenderType)", ""] + [f"- {t}: {n}" for t, n in render_types.most_common()]
lines += ["", "## Engine samplers", ""] + [f"- {e}: {n}" for e, n in engines.most_common()]
lines += ["", "## Wrap modes (u, v)", ""] + [f"- {u}/{v}: {n}" for (u, v), n in wraps.most_common()]
lines += ["", "## Slowest archives", ""] + [f"- `{r['archive']}`: {r.get('seconds')} s" for r in slowest]

# The Blender half (tools/blender/sweep.py), when it has run.
blender = []
for path in sorted(glob.glob(os.path.join(sweep, "blender-*.jsonl"))):
    with open(path, encoding="utf-8") as f:
        blender += [json.loads(line) for line in f if line.strip()]
if blender:
    built = [b for b in blender if "error" not in b]
    renders = sorted(b["render"] for b in built)
    nodes = sorted(b["nodes"] for b in built)

    def pct(values, p):
        return values[min(len(values) - 1, int(len(values) * p))] if values else 0

    warning_kinds = collections.Counter()
    for b in blender:
        for w in b.get("warnings", []):
            warning_kinds[w.split(": ", 1)[-1]] += 1
    compile_by_program = {b["program"]: b["render"] for b in built}
    stages = collections.defaultdict(set)
    for r, m in materials:
        if "program" in m:
            prefix = next((p for p in ("WorldHome", "World") if p in r["archive"]), None)
            stage = r["archive"].split(prefix)[0] + prefix if prefix else None
            if stage:
                stages[stage].add(m["program"])
    lines += ["", "## Blender: building and compiling every program", ""]
    lines.append(f"- Programs built: {len(built)} of {len(blender)}; errors {len(blender) - len(built)}")
    lines.append(f"- Nodes per material group: median {pct(nodes, 0.5)}, p95 {pct(nodes, 0.95)}, max {nodes[-1] if nodes else 0}")
    lines.append(f"- First render (EEVEE compile) per program, 8 Blender processes at once: median {pct(renders, 0.5):.2f} s, "
                 f"p95 {pct(renders, 0.95):.2f} s, max {renders[-1] if renders else 0:.2f} s")
    lines += [""] + [f"- error `{b['program']}` ({b['example']}): {b['error']}" for b in blender if "error" in b][:30]
    lines += ["", "### Builder warnings (programs)", ""] + [f"- {n}× {w}" for w, n in warning_kinds.most_common(40)]
    lines += ["", "### Unique programs and summed compile time per world (archives named <World>WorldHome…)", ""]
    for stage, keys in sorted(stages.items(), key=lambda kv: -len(kv[1])):
        total_compile = sum(compile_by_program.get(k, 0) for k in keys)
        lines.append(f"- {stage}: {len(keys)} programs, ~{total_compile / 60:.1f} min of compiles (as measured, in parallel runs)")
    slow = sorted(built, key=lambda b: -b["render"])[:10]
    lines += ["", "### Slowest compiles", ""] + [f"- `{b['program']}` ({b['example']}, {b['nodes']} nodes): {b['render']} s" for b in slow]
with open(os.path.join(sweep, "report.md"), "w", encoding="utf-8") as f:
    f.write("\n".join(lines) + "\n")
with open(os.path.join(sweep, "programs.json"), "w", encoding="utf-8") as f:
    json.dump({"programs": programs, "examples": examples, "textures": textures}, f)
print("\n".join(lines[:8]))
