# Lit windows and lamps of every building model, from the game's own meshes: faces painted with a glowing cell of the
# emission palette. A window: faces next to each other facing one way, upright. A lamp: a small knot of glowing faces
# facing every way (a lantern, a torch, a beacon). Writes the C# table the mod reads.
import sys, pickle, math
d = pickle.load(open(sys.argv[1], "rb"))
pal = d["palette"]; H = len(pal)
glow = {(x, H - 1 - y) for y in range(H) for x in range(8) if max(pal[y][x]) > 25}
def sub(a, b): return (a[0]-b[0], a[1]-b[1], a[2]-b[2])
def cross(a, b): return (a[1]*b[2]-a[2]*b[1], a[2]*b[0]-a[0]*b[2], a[0]*b[1]-a[1]*b[0])
def dot(a, b): return a[0]*b[0]+a[1]*b[1]+a[2]*b[2]
def length(a): return math.sqrt(dot(a, a))

def cluster(faces, idx, near, same_way):
    parent = {i: i for i in idx}
    def root(i):
        while parent[i] != i:
            parent[i] = parent[parent[i]]; i = parent[i]
        return i
    grid = {}
    key = lambda c: (math.floor(c[0]/near), math.floor(c[1]/near), math.floor(c[2]/near))
    for i in idx: grid.setdefault(key(faces[i][0]), []).append(i)
    for i in idx:
        c, n = faces[i][0], faces[i][1]; k = key(c)
        for dx in (-1, 0, 1):
            for dy in (-1, 0, 1):
                for dz in (-1, 0, 1):
                    for j in grid.get((k[0]+dx, k[1]+dy, k[2]+dz), ()):
                        if j <= i: continue
                        if dot(sub(c, faces[j][0]), sub(c, faces[j][0])) < near*near and (not same_way or dot(n, faces[j][1]) > 0.8):
                            ri, rj = root(i), root(j)
                            if ri != rj: parent[ri] = rj
    groups = {}
    for i in idx: groups.setdefault(root(i), []).append(i)
    return list(groups.values())

def summary(faces, g):
    A = sum(faces[i][2] for i in g)
    P = tuple(sum(faces[i][0][k]*faces[i][2] for i in g)/A for k in range(3))
    N = tuple(sum(faces[i][1][k]*faces[i][2] for i in g)/A for k in range(3))
    lo = [min(faces[i][0][k] for i in g) for k in range(3)]; hi = [max(faces[i][0][k] for i in g) for k in range(3)]
    return A, P, N, max(hi[k]-lo[k] for k in range(3))

out = []; total_w = total_l = 0
for name, m in sorted(d["meshes"].items()):
    v, uv = m["v"], m["uv"]
    if not uv: continue
    faces = []
    for tris in m["tris"]:
        for t in tris:
            a, b, c = t[0], t[1], t[2]
            u = (uv[a][0] + uv[b][0] + uv[c][0]) / 3; w = (uv[a][1] + uv[b][1] + uv[c][1]) / 3
            if (min(7, max(0, int(u * 8))), min(7, max(0, int(w * 8)))) not in glow: continue
            cr = cross(sub(v[b], v[a]), sub(v[c], v[a])); area = length(cr) * 0.5
            if area < 1e-8: continue
            faces.append((tuple((v[a][k]+v[b][k]+v[c][k])/3 for k in range(3)), tuple(x/(2*area) for x in cr), area))
    if not faces: continue
    items = []; used = set()
    for g in cluster(faces, range(len(faces)), 0.2, True):
        A, P, N, ext = summary(faces, g); ln = length(N)
        if ln < 0.5: continue
        N = tuple(x/ln for x in N)
        if abs(N[1]) > 0.6: continue
        size = math.sqrt(A)
        if size < 0.03: continue
        items.append(("w", P, N, size)); used.update(g)
    rest = [i for i in range(len(faces)) if i not in used]
    for g in cluster(faces, rest, 0.08, False):
        A, P, N, ext = summary(faces, g)
        if len(g) < 6 or ext > 0.5 or length(N) > 0.5: continue
        items.append(("l", P, (0.0, 1.0, 0.0), max(ext, 0.02)))
    items.sort(key=lambda x: (x[0] != "w", -x[3]))
    items = items[:63]
    nw = sum(1 for x in items if x[0] == "w"); nl = len(items) - nw
    total_w += nw; total_l += nl
    print(f"{name}: {nw} windows, {nl} lamps", file=sys.stderr)
    if items:
        out.append(name + "=" + ";".join(f"{k}{P[0]:.3f},{P[1]:.3f},{P[2]:.3f},{N[0]:.2f},{N[1]:.2f},{N[2]:.2f},{s:.3f}" for k, P, N, s in items))
print(f"total {total_w} windows, {total_l} lamps, {len(out)} models", file=sys.stderr)
body = "\n".join(out)
cs = '''// Generated from the game's building models (Dice Kingdoms 2021.3 build) by tools/window-table (extract.py, then table.py): their lit windows
// (w) and lamps (l) in each model's own space, as x,y,z, normal x,y,z, size. The models are not readable while the game
// runs, so this is how the night lights know where the windows are.
namespace Weather;

internal static class WindowTable
{
    public const string Data = @"
''' + body + '''
";
}
'''
open(sys.argv[2], "w").write(cs)
