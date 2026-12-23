"""Build the MON-50 claymore item bundle from a local EFT install.

The claymore reuses EFT's grenade item pipeline (hands animations, planting
animation, tripwire visual, thrown/planted grenade object), so its prefab is a
copy of the vanilla F-1 container with the F-1 meshes swapped for the MON-50
directional mine that ships with the game's Lighthouse/Ground Zero scenes.

What this script does:
  * copies the MON-50 LOD0 mesh, its material values and its diffuse, gloss and
    normal textures out of sharedassets396.assets (+ .resS) and stores them
    inline in the new bundle;
  * clones the F-1 body material (same shader, identical property set) and
    points it at the MON-50 textures;
  * in every prefab variant, swaps the F-1 body mesh for the MON-50, disables
    the pin/ring/lever renderers, poses the MON-50 for that variant and resizes
    its collider;
  * in the tripwire visual, stands the MON-50 on its legs facing the trip line
    and moves the wire attach point to its fuse well;
  * renames the serialized file (CAB), the AssetBundle and the root prefab so
    the bundle can be loaded next to the vanilla F-1.

Usage:
  python build_claymore_bundle.py <EFT install root> <output .bundle path>

Requires UnityPy (pip install UnityPy) and numpy.
"""
import hashlib
import os
import struct
import sys

import numpy as np
import UnityPy
from UnityPy.enums import ClassIDType
from UnityPy.files.ObjectReader import ObjectReader

BUNDLE_NAME = "claymore_mon50_container"
CONTAINER_PREFIX_OLD = "assets/content/weapons/f1/weapon_grenade_f1"
CONTAINER_PREFIX_NEW = "assets/content/weapons/claymores/claymore_mon50"
ROOT_GO_OLD = "weapon_grenade_f1_container"

# Path IDs of the MON-50 assets in sharedassets396.assets, and of the F-1 body material in
# assets/content/weapons/f1/client_assets.bundle (same shader as the MON-50), per game build.
SRC_FILE = "sharedassets396.assets"
GAME_BUILDS = {
    # EFT 0.16.9 (SPT 4.1), Unity 2022.3.43f1
    "2022.3": dict(mesh=74, material=2, tex_d=34, tex_g=38, tex_n=54, f1_body=6094142852698048228),
    # EFT 1.3.5 (SPT 5.0), Unity 6000.5.7f1
    "6000.5": dict(mesh=22, material=3, tex_d=7, tex_g=8, tex_n=11, f1_body=-6225899280272670471),
}


def game_build(unity_version):
    for prefix, ids in GAME_BUILDS.items():
        if unity_version.startswith(prefix + "."):
            return ids
    raise SystemExit(f"Unknown game build (Unity {unity_version}): add its path IDs to GAME_BUILDS")

BODY_NAMES = {"weapon_greande_f1_LOD0", "weapon_grenade_f1_LOD0", "weapon_grenade_f1_world(Clone)"}
F1_PART_NAMES = {
    "f1_pin_LOD0", "f1_pin_l_LOD0", "f1_pin_r_LOD0", "f1_ring_LOD0", "f1_skoba_LOD0",
    "pin", "pin_l", "pin_r", "ring", "skoba", "weapon_f1",
}
TRIPWIRE_PEG_NAMES = {"item_spec_mining_kit_peg_LOD0", "item_spec_mining_kit_wire_LOD0", "Item_spec_mining_kit_wire_LOD0"}

HANDS_ROOTS = {"weapon_grenade_f1_model.generated", "weapon_grenade_f1_model_simple.generated"}
TRIPWIRE_ROOT = "weapon_f1_world_tripwire"
WORLD_ROOT = "weapon_grenade_f1_world"

# --- MON-50 geometry (Unity mesh space) -------------------------------------------
# The mesh is Z-up with its pivot on the ground between the legs; the convex front
# ("K PROTIVNIKU") faces -X and the width runs along Y.
MESH_CENTER = np.array([0.0, 0.0, 0.1344])
MESH_SIZE = np.array([0.0605, 0.2236, 0.2689])
FUSE_MESH = np.array([-0.0045, -0.031, 0.27])

# Rotation that stands the mine up (mesh +Z -> +Y) and points its front (-X) along +Z.
R_STAND = np.array([[0.0, -1.0, 0.0],
                    [0.0, 0.0, 1.0],
                    [-1.0, 0.0, 0.0]])

# Default pose in the hands, relative to the animated weapon_f1 bone (the F-1's centre,
# fuse along +Z). The client plugin can offset this live from its config.
HANDS_POS = np.array([0.0, 0.0, -0.12])
HANDS_ROT = np.eye(3)


# --- small math helpers -----------------------------------------------------------
def q_from_dict(d):
    return np.array([d["x"], d["y"], d["z"], d["w"]], dtype=float)


def q_to_dict(q):
    q = q / np.linalg.norm(q)
    return {"x": float(q[0]), "y": float(q[1]), "z": float(q[2]), "w": float(q[3])}


def v_from_dict(d):
    return np.array([d["x"], d["y"], d["z"]], dtype=float)


def v_to_dict(v):
    return {"x": float(v[0]), "y": float(v[1]), "z": float(v[2])}


def q_to_m(q):
    x, y, z, w = q / np.linalg.norm(q)
    return np.array([
        [1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w)],
        [2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w)],
        [2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y)],
    ])


def m_to_q(m):
    t = np.trace(m)
    if t > 0:
        s = np.sqrt(t + 1.0) * 2
        w = 0.25 * s
        x = (m[2, 1] - m[1, 2]) / s
        y = (m[0, 2] - m[2, 0]) / s
        z = (m[1, 0] - m[0, 1]) / s
    elif m[0, 0] > m[1, 1] and m[0, 0] > m[2, 2]:
        s = np.sqrt(1.0 + m[0, 0] - m[1, 1] - m[2, 2]) * 2
        w = (m[2, 1] - m[1, 2]) / s
        x = 0.25 * s
        y = (m[0, 1] + m[1, 0]) / s
        z = (m[0, 2] + m[2, 0]) / s
    elif m[1, 1] > m[2, 2]:
        s = np.sqrt(1.0 + m[1, 1] - m[0, 0] - m[2, 2]) * 2
        w = (m[0, 2] - m[2, 0]) / s
        x = (m[0, 1] + m[1, 0]) / s
        y = 0.25 * s
        z = (m[1, 2] + m[2, 1]) / s
    else:
        s = np.sqrt(1.0 + m[2, 2] - m[0, 0] - m[1, 1]) * 2
        w = (m[1, 0] - m[0, 1]) / s
        x = (m[0, 2] + m[2, 0]) / s
        y = (m[1, 2] + m[2, 1]) / s
        z = 0.25 * s
    q = np.array([x, y, z, w])
    return q / np.linalg.norm(q)


def trs(pos, rotm, scale):
    m = np.eye(4)
    m[:3, :3] = rotm @ np.diag(scale)
    m[:3, 3] = pos
    return m


def stable_pid(label):
    """Deterministic, non-zero signed 64-bit path ID for a new object."""
    h = hashlib.sha1(("claymores:" + label).encode()).digest()
    v = struct.unpack("<q", h[:8])[0]
    return v if v != 0 else 1


def cab_name(label):
    return "CAB-" + hashlib.md5(("claymores:" + label).encode()).hexdigest()


# --- loading ------------------------------------------------------------------------
def load_sf(path):
    env = UnityPy.load(path)
    f = env.file
    if hasattr(f, "objects"):
        return env, f
    for x in f.files.values():
        if hasattr(x, "objects"):
            return env, x
    raise RuntimeError("no serialized file in " + path)


def read_res(data_dir, stream):
    """Read a .resS slice referenced by m_StreamData."""
    path = stream["path"]
    if not path:
        return None
    full = os.path.join(data_dir, os.path.basename(path))
    with open(full, "rb") as fh:
        fh.seek(stream["offset"])
        return fh.read(stream["size"])


def main():
    game = sys.argv[1]
    out_path = sys.argv[2]
    data_dir = os.path.join(game, "EscapeFromTarkov_Data")
    sa = os.path.join(data_dir, "StreamingAssets", "Windows")

    # Source MON-50 assets (no typetrees in built-in assets; UnityPy uses its TPK database).
    _, src = load_sf(os.path.join(data_dir, SRC_FILE))
    ids = game_build(src.unity_version)
    print(f"Game build: Unity {src.unity_version}")
    mesh_tt = src.objects[ids["mesh"]].read_typetree()
    mat_src = src.objects[ids["material"]].read_typetree()
    tex_tts = {}
    for key, pid in (("D", ids["tex_d"]), ("G", ids["tex_g"]), ("N", ids["tex_n"])):
        tex_tts[key] = src.objects[pid].read_typetree()

    raw = read_res(data_dir, mesh_tt["m_StreamData"])
    assert raw is not None and len(raw) == mesh_tt["m_StreamData"]["size"], "mesh stream read failed"
    mesh_tt["m_VertexData"]["m_DataSize"] = raw
    mesh_tt["m_StreamData"] = {"offset": 0, "size": 0, "path": ""}
    mesh_tt["m_Name"] = "claymore_mon50_LOD0"
    for key, tt in tex_tts.items():
        data = read_res(data_dir, tt["m_StreamData"])
        assert data is not None and len(data) == tt["m_StreamData"]["size"], "texture stream read failed"
        tt["image data"] = data
        tt["m_StreamData"] = {"offset": 0, "size": 0, "path": ""}
        tt["m_Name"] = "claymore_mon50_" + key

    # Types for Material/Texture2D come from the F-1 client_assets bundle (same Unity build).
    _, f1a = load_sf(os.path.join(sa, "assets/content/weapons/f1/client_assets.bundle"))
    f1_body_mat = f1a.objects[ids["f1_body"]].read_typetree()
    f1a_ext = [e.path for e in f1a.externals]

    env, sf = load_sf(os.path.join(sa, "assets/content/weapons/f1/weapon_grenade_f1_container.bundle"))
    bundle = env.file
    ext_paths = [e.path for e in sf.externals]

    def ext_index(path):
        return ext_paths.index(path) + 1

    def remap_from_f1a(pptr):
        if pptr["m_FileID"] == 0:
            raise ValueError("unexpected local pptr")
        target = f1a_ext[pptr["m_FileID"] - 1]
        return {"m_FileID": ext_index(target), "m_PathID": pptr["m_PathID"]}

    def type_index(class_id, donor):
        for i, t in enumerate(sf.types):
            if t.class_id == class_id:
                return i
        for t in donor.types:
            if t.class_id == class_id:
                sf.types.append(t)
                return len(sf.types) - 1
        raise RuntimeError(f"type {class_id} not found")

    template_reader = next(iter(sf.objects.values())).reader

    def add_object(class_id, pid, tree, donor):
        ti = type_index(class_id, donor)
        st = sf.types[ti]
        if pid in sf.objects:
            raise RuntimeError(f"path id collision {pid}")
        obj = ObjectReader(
            assets_file=sf, reader=template_reader, path_id=pid, type_id=ti,
            serialized_type=st, class_id=class_id, type=ClassIDType(class_id),
            byte_start=0, byte_size=0, is_destroyed=None, is_stripped=None,
        )
        obj.save_typetree(tree)
        sf.objects[pid] = obj
        return obj

    # --- new objects: mesh, textures, material ---
    pid_mesh = stable_pid("mesh_lod0")
    pid_tex = {k: stable_pid("tex_" + k) for k in tex_tts}
    pid_mat = stable_pid("material")

    add_object(43, pid_mesh, mesh_tt, f1a)
    for key, tt in tex_tts.items():
        add_object(28, pid_tex[key], tt, f1a)

    mat = f1_body_mat
    mat["m_Name"] = "claymore_mon50"
    mat["m_Shader"] = remap_from_f1a(mat["m_Shader"])
    mat["m_ValidKeywords"] = []
    mat["m_InvalidKeywords"] = []
    src_floats = dict(mat_src["m_SavedProperties"]["m_Floats"])
    src_colors = dict(mat_src["m_SavedProperties"]["m_Colors"])
    props = mat["m_SavedProperties"]
    props["m_Floats"] = [(k, float(src_floats.get(k, v))) for k, v in props["m_Floats"]]
    props["m_Colors"] = [(k, src_colors.get(k, v)) for k, v in props["m_Colors"]]
    new_tex = []
    for k, v in props["m_TexEnvs"]:
        v = dict(v)
        if k == "_MainTex":
            v["m_Texture"] = {"m_FileID": 0, "m_PathID": pid_tex["D"]}
        elif k == "_SpecMap":
            v["m_Texture"] = {"m_FileID": 0, "m_PathID": pid_tex["G"]}
        elif k == "_BumpMap":
            v["m_Texture"] = {"m_FileID": 0, "m_PathID": pid_tex["N"]}
        elif v["m_Texture"]["m_FileID"] != 0:
            v["m_Texture"] = remap_from_f1a(v["m_Texture"])
        new_tex.append((k, v))
    props["m_TexEnvs"] = new_tex
    add_object(21, pid_mat, mat, f1a)

    # --- hierarchy index ---
    gos, tfs, comps = {}, {}, {}
    for pid, o in sf.objects.items():
        t = o.type.name
        if t == "GameObject":
            gos[pid] = o
        elif t in ("Transform", "RectTransform"):
            tfs[pid] = o
    go_tt = {pid: o.read_typetree() for pid, o in gos.items()}
    tf_tt = {pid: o.read_typetree() for pid, o in tfs.items()}
    tf_of_go = {t["m_GameObject"]["m_PathID"]: pid for pid, t in tf_tt.items()}

    def root_name(tf_pid):
        while True:
            father = tf_tt[tf_pid]["m_Father"]["m_PathID"]
            if father == 0:
                return go_tt[tf_tt[tf_pid]["m_GameObject"]["m_PathID"]]["m_Name"]
            tf_pid = father

    def local_matrix(tf_pid):
        t = tf_tt[tf_pid]
        return trs(v_from_dict(t["m_LocalPosition"]), q_to_m(q_from_dict(t["m_LocalRotation"])), v_from_dict(t["m_LocalScale"]))

    def world_matrix(tf_pid):
        m = np.eye(4)
        chain = []
        while tf_pid != 0:
            chain.append(tf_pid)
            tf_pid = tf_tt[tf_pid]["m_Father"]["m_PathID"]
        for p in reversed(chain):
            m = m @ local_matrix(p)
        return m

    def component(go_pid, type_name):
        for c in go_tt[go_pid]["m_Component"]:
            cpid = c["component"]["m_PathID"]
            o = sf.objects.get(cpid)
            if o is not None and o.type.name == type_name:
                return o
        return None

    def set_local(tf_pid, pos, rotm):
        t = tf_tt[tf_pid]
        t["m_LocalPosition"] = v_to_dict(pos)
        t["m_LocalRotation"] = q_to_dict(m_to_q(rotm))
        t["m_LocalScale"] = v_to_dict(np.ones(3))
        tfs[tf_pid].save_typetree(t)

    def disable_renderer(go_pid):
        for tname in ("MeshRenderer", "SkinnedMeshRenderer"):
            r = component(go_pid, tname)
            if r is not None:
                tt = r.read_typetree()
                tt["m_Enabled"] = False
                r.save_typetree(tt)

    def swap_body(go_pid):
        # Collider-only bodies exist too (the *_simple physics proxy has no renderers).
        mf = component(go_pid, "MeshFilter")
        mr = component(go_pid, "MeshRenderer")
        if mf is not None:
            t = mf.read_typetree()
            t["m_Mesh"] = {"m_FileID": 0, "m_PathID": pid_mesh}
            mf.save_typetree(t)
        if mr is not None:
            t = mr.read_typetree()
            t["m_Materials"] = [{"m_FileID": 0, "m_PathID": pid_mat}]
            t["m_Enabled"] = True
            mr.save_typetree(t)
        bc = component(go_pid, "BoxCollider")
        if bc is not None:
            t = bc.read_typetree()
            t["m_Center"] = v_to_dict(MESH_CENTER)
            t["m_Size"] = v_to_dict(MESH_SIZE)
            bc.save_typetree(t)

    # Pose of the tripwire visual's grenade model (weapon_f1 bone) in visual-root space.
    tripwire_model_local = None
    report = []
    for go_pid, g in go_tt.items():
        name = g["m_Name"]
        tf_pid = tf_of_go[go_pid]
        root = root_name(tf_pid)
        if name in BODY_NAMES:
            swap_body(go_pid)
            father = tf_tt[tf_pid]["m_Father"]["m_PathID"]
            if root in HANDS_ROOTS:
                set_local(tf_pid, HANDS_POS, HANDS_ROT)
                report.append(f"hands body in {root}")
            elif root == TRIPWIRE_ROOT:
                # Want the mesh at the visual root origin, standing up, front toward +Z.
                parent_w = world_matrix(father)
                desired = trs(np.zeros(3), R_STAND, np.ones(3))
                local = np.linalg.inv(parent_w) @ desired
                rot = local[:3, :3] / np.linalg.norm(local[:3, :3], axis=0)
                set_local(tf_pid, local[:3, 3], rot)
                tripwire_model_local = (local[:3, 3].copy(), rot.copy())
                report.append(f"tripwire body local pos {local[:3, 3]}")
            elif root == WORLD_ROOT:
                pass  # set below, once the tripwire pose is known
            else:
                disable_renderer(go_pid)
                report.append(f"disabled body in unused variant {root}")
        elif name in F1_PART_NAMES:
            disable_renderer(go_pid)
        elif name in TRIPWIRE_PEG_NAMES and root == TRIPWIRE_ROOT:
            disable_renderer(go_pid)

    assert tripwire_model_local is not None, "tripwire visual body not found"
    # The planted 'grenade' spawns at the tripwire grenade model's (weapon_f1) pose, so its mesh
    # child must sit at the same local pose for the swap to be seamless.
    for go_pid, g in go_tt.items():
        tf_pid = tf_of_go[go_pid]
        if g["m_Name"] == "weapon_grenade_f1_world(Clone)":
            set_local(tf_pid, *tripwire_model_local)
            report.append("world grenade mesh posed")
        if g["m_Name"] == "attach_wire_here" and root_name(tf_pid) == TRIPWIRE_ROOT:
            t = tf_tt[tf_pid]
            t["m_LocalPosition"] = v_to_dict(R_STAND @ FUSE_MESH)
            tfs[tf_pid].save_typetree(t)
            report.append(f"wire attach at {R_STAND @ FUSE_MESH}")

    # GrenadeSettings.Offset: the F-1's pivot sat 0.39 m from its body; ours is at the feet.
    for pid, o in sf.objects.items():
        if o.type.name != "MonoBehaviour":
            continue
        tt = o.read_typetree()
        if "Offset" in tt and "CollisionSound" in tt:
            tt["Offset"] = v_to_dict(np.array([0.0, 0.0, 0.0]))
            o.save_typetree(tt)
            report.append("GrenadeSettings offset reset")
        if "Icon" in tt and "pivotPosition" in tt:
            # Fallback icon pose if the client's custom icon is not used: front face to camera.
            tt["Icon"]["rotation"] = q_to_dict(m_to_q(np.array([[1.0, 0, 0], [0, 1.0, 0], [0, 0, 1.0]])))
            tt["Icon"]["boundsScale"] = 0.95
            o.save_typetree(tt)

    # --- rename root prefab, AssetBundle and CAB ---
    for go_pid, g in go_tt.items():
        if g["m_Name"] == ROOT_GO_OLD:
            g["m_Name"] = BUNDLE_NAME
            gos[go_pid].save_typetree(g)

    ab = next(o for o in sf.objects.values() if o.type.name == "AssetBundle")
    abt = ab.read_typetree()
    abt["m_Name"] = BUNDLE_NAME
    abt["m_AssetBundleName"] = "claymores/" + BUNDLE_NAME + ".bundle"
    new_container = []
    preload = abt["m_PreloadTable"]
    extra = [{"m_FileID": 0, "m_PathID": p} for p in [pid_mesh, pid_mat] + list(pid_tex.values())]
    # Rebuild the preload table, appending our new objects to every prefab's preload range.
    new_preload = []
    for path, info in abt["m_Container"]:
        start, size = info["preloadIndex"], info["preloadSize"]
        entries = preload[start:start + size]
        if path.endswith(".prefab"):
            entries = entries + extra
        info = dict(info)
        info["preloadIndex"] = len(new_preload)
        info["preloadSize"] = len(entries)
        new_preload.extend(entries)
        new_container.append((path.replace(CONTAINER_PREFIX_OLD, CONTAINER_PREFIX_NEW), info))
    abt["m_PreloadTable"] = new_preload
    abt["m_Container"] = new_container
    ab.save_typetree(abt)

    old_cab = sf.name
    new_cab = cab_name(BUNDLE_NAME)

    # Streamed data (audio clips, meshes, textures) points at "archive:/<CAB>/<CAB>.resS|.resource";
    # those paths must follow the rename or the clips/meshes load empty.
    rewired = 0
    for o in sf.objects.values():
        if o.type.name not in ("AudioClip", "Mesh", "Texture2D", "VideoClip"):
            continue
        if o.path_id in (pid_mesh, pid_mat, *pid_tex.values()):
            continue  # our inlined objects have no streamed data
        tt = o.read_typetree()
        changed = False
        for key, field in (("m_Resource", "m_Source"), ("m_StreamData", "path"), ("m_ExternalResources", "m_Source")):
            sub = tt.get(key)
            if isinstance(sub, dict) and isinstance(sub.get(field), str) and old_cab in sub[field]:
                sub[field] = sub[field].replace(old_cab, new_cab)
                changed = True
        if changed:
            o.save_typetree(tt)
            rewired += 1
    report.append(f"rewired {rewired} streamed resources to the new CAB")

    files = {}
    for k, v in bundle.files.items():
        files[k.replace(old_cab, new_cab) if k.startswith(old_cab) else k] = v
    bundle.files = files
    sf.name = new_cab

    data = bundle.save(packer="lz4")
    os.makedirs(os.path.dirname(os.path.abspath(out_path)), exist_ok=True)
    with open(out_path, "wb") as fh:
        fh.write(data)
    for line in report:
        print(line)
    print(f"wrote {out_path} ({len(data)} bytes), CAB {old_cab} -> {new_cab}")
    print("dependencies (externals):")
    for p in ext_paths:
        print("  ", p)


if __name__ == "__main__":
    main()
