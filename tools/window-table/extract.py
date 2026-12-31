# Dump building meshes (positions, palette uv, triangles) and the emission palette into one compact file.
import sys, UnityPy, pickle, re
from UnityPy.helpers.MeshHelper import MeshHandler
env = UnityPy.load(sys.argv[1])
out = {"meshes": {}, "palette": None}
pat = re.compile(r"^(barracks|castle|church|cottage|dock|farm|flag|guard-tower|house|lighthouse|market|sorcerer-tower|mill|wonder|tavern|forge|harbor|temple|workshop|statue|wall|gate|bank|school|university|tower|port|well|windmill|watermill|mine|lumber|quarry|smith|stable|academy)")
for obj in env.objects:
    t = obj.type.name
    if t == "Texture2D" and obj.peek_name() == "EmissionPalette":
        img = obj.read().image.convert("RGB")
        out["palette"] = [[img.getpixel((x, y)) for x in range(img.width)] for y in range(img.height)]
    if t != "Mesh": continue
    name = obj.peek_name()
    if re.search(r"_LOD[123]$", name) or not pat.match(name): continue
    m = obj.read(); h = MeshHandler(m); h.process()
    out["meshes"][name] = {"v": [tuple(p[:3]) for p in h.m_Vertices], "uv": [tuple(u[:2]) for u in h.m_UV0] if h.m_UV0 else None,
                           "tris": h.get_triangles()}
pickle.dump(out, open(sys.argv[2], "wb"))
print(len(out["meshes"]), "meshes;", sorted(out["meshes"])[:200])
