"""Sanity-check a built claymore bundle: every object parses, the MON-50 assets decode,
the root prefab carries the bundle's name, and the tripwire visual stands the mine up.

Usage: python verify_bundle.py <bundle> [export dir]
"""
import os
import sys

import numpy as np
import UnityPy

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from build_claymore_bundle import BUNDLE_NAME, R_STAND, q_from_dict, q_to_m, trs, v_from_dict  # noqa: E402

path = sys.argv[1]
export = sys.argv[2] if len(sys.argv) > 2 else None
if export:
    os.makedirs(export, exist_ok=True)
env = UnityPy.load(path)
sf = [x for x in env.file.files.values() if hasattr(x, "objects")][0]
print("bundle nodes:", list(env.file.files.keys()))
print("serialized file:", sf.name)

errors = 0
counts = {}
for pid, o in sf.objects.items():
    counts[o.type.name] = counts.get(o.type.name, 0) + 1
    try:
        o.read_typetree()
    except Exception as e:
        errors += 1
        print("PARSE FAIL", pid, o.type.name, e)
print("objects:", counts, "parse errors:", errors)

gos = {}
tfs = {}
for pid, o in sf.objects.items():
    if o.type.name == "GameObject":
        gos[pid] = o.read_typetree()
    elif o.type.name == "Transform":
        tfs[pid] = o.read_typetree()
names = {t["m_Name"] for t in gos.values()}
assert BUNDLE_NAME in names, "root prefab not renamed"

for pid, o in sf.objects.items():
    if o.type.name == "Mesh":
        m = o.read()
        if m.m_Name.startswith("claymore"):
            print("mesh", m.m_Name, "vertex count", m.m_VertexData.m_VertexCount)
            if export:
                os.makedirs(export, exist_ok=True)
                open(os.path.join(export, m.m_Name + ".obj"), "w").write(m.export())
    if o.type.name == "Texture2D":
        t = o.read()
        img = t.image
        print("texture", t.m_Name, img.size)
        if export:
            img.save(os.path.join(export, t.m_Name + ".png"))
    if o.type.name == "Material":
        tt = o.read_typetree()
        print("material", tt["m_Name"], "shader", tt["m_Shader"], [(k, v["m_Texture"]) for k, v in tt["m_SavedProperties"]["m_TexEnvs"]])

tf_of_go = {t["m_GameObject"]["m_PathID"]: pid for pid, t in tfs.items()}


def world(tf_pid):
    chain = []
    while tf_pid:
        chain.append(tf_pid)
        tf_pid = tfs[tf_pid]["m_Father"]["m_PathID"]
    m = np.eye(4)
    for p in reversed(chain):
        t = tfs[p]
        m = m @ trs(v_from_dict(t["m_LocalPosition"]), q_to_m(q_from_dict(t["m_LocalRotation"])), v_from_dict(t["m_LocalScale"]))
    return m


for gpid, g in gos.items():
    if g["m_Name"] == "weapon_grenade_f1_LOD0":
        w = world(tf_of_go[gpid])
        print("tripwire mesh world pos", np.round(w[:3, 3], 4))
        print("tripwire mesh world rot matches R_STAND:", np.allclose(w[:3, :3], R_STAND, atol=1e-4))
        front = w[:3, :3] @ np.array([-1.0, 0, 0])
        up = w[:3, :3] @ np.array([0, 0, 1.0])
        print("front ->", np.round(front, 3), "up ->", np.round(up, 3))
print("OK" if errors == 0 else "FAILED")
