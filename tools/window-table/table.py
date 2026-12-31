# Lit windows and lamps of every building model, from the game's own meshes: faces painted with a glowing cell of the
# emission palette. A window: faces next to each other facing one way, upright. A lamp: a small knot of glowing faces
# facing every way (a lantern, a torch, a beacon). Writes the C# table the mod reads.
# Each window also gets how open it is: of the rays its light sends to the ground nearby, the share that the model itself
# does not stop (a window looking into a courtyard wall or onto its own lower roof lights nothing outside).
import sys, pickle, math
import numpy as np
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

def triangles(m):
    V = np.array(m["v"], dtype=np.float32)
    T = np.array([t for tris in m["tris"] for t in tris], dtype=np.int64)
    v0 = V[T[:, 0]]
    return v0, V[T[:, 1]] - v0, V[T[:, 2]] - v0

def first_hits(o, D, v0, e1, e2):
    # Distance along each ray (rows of D) to the nearest triangle, either face; inf where none.
    best = np.full(len(D), np.inf, dtype=np.float32)
    for a in range(0, len(v0), 16384):
        V0, E1, E2 = v0[a:a+16384], e1[a:a+16384], e2[a:a+16384]
        p = np.cross(D[:, None, :], E2[None, :, :])
        det = np.einsum("rtk,tk->rt", p, E1)
        ok = np.abs(det) > 1e-9
        inv = np.where(ok, 1.0 / np.where(ok, det, 1.0), 0.0)
        s = o[None, :] - V0
        u = np.einsum("rtk,tk->rt", p, s) * inv
        q = np.cross(s, E1)
        v = np.einsum("rk,tk->rt", D, q) * inv
        t = np.einsum("tk,tk->t", E2, q)[None, :] * inv
        hit = ok & (u >= 0) & (v >= 0) & (u + v <= 1) & (t > 0.02)
        best = np.minimum(best, np.where(hit, t, np.inf).min(axis=1))
    return best

def openness(P, N, size, tri):
    # The same light the mod makes: from just in front of the window, 40 degrees down, a 100 degree pyramid.
    flat = np.array([N[0], 0.0, N[2]]); ln = np.linalg.norm(flat)
    flat = flat / ln if ln > 1e-3 else np.array([0.0, 0.0, 1.0])
    d0 = flat * 0.77 + np.array([0.0, -0.64, 0.0]); d0 /= np.linalg.norm(d0)
    right = np.cross(np.array([0.0, 1.0, 0.0]), flat); right /= np.linalg.norm(right)
    up = np.cross(d0, right)
    k = math.tan(math.radians(50))
    D = np.array([d0 + right * (a * k) + up * (b * k) for a in np.linspace(-1, 1, 5) for b in np.linspace(-1, 1, 5)])
    D = (D / np.linalg.norm(D, axis=1)[:, None]).astype(np.float32)
    o = (np.array(P) + flat * 0.04).astype(np.float32)
    reach = min(max(1.4 + size * 6, 1.6), 4.5)
    down = D[:, 1] < -0.05
    ground = np.where(down, o[1] / np.maximum(-D[:, 1], 1e-6), np.inf)
    lands = ground < reach
    if not lands.any(): return 1.0
    hits = first_hits(o, D[lands], *tri)
    # Light that falls on the model's own floor (a yard, a plinth) is as good as on the ground.
    low = o[1] + D[lands][:, 1] * np.where(np.isfinite(hits), hits, 0.0) < 0.15
    return float(((hits >= ground[lands]) | low).mean())

out = []; total_w = total_l = 0; dropped = 0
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
    items = []; used = set(); tri = triangles(m)
    for g in cluster(faces, range(len(faces)), 0.2, True):
        A, P, N, ext = summary(faces, g); ln = length(N)
        if ln < 0.5: continue
        N = tuple(x/ln for x in N)
        if abs(N[1]) > 0.6: continue
        size = math.sqrt(A)
        if size < 0.03: continue
        used.update(g)
        op = openness(P, N, size, tri)
        if op < 0.3: dropped += 1; continue
        items.append(("w", P, N, size, op))
    rest = [i for i in range(len(faces)) if i not in used]
    for g in cluster(faces, rest, 0.08, False):
        A, P, N, ext = summary(faces, g)
        if len(g) < 6 or ext > 0.5 or length(N) > 0.5: continue
        items.append(("l", P, (0.0, 1.0, 0.0), max(ext, 0.02), 1.0))
    items.sort(key=lambda x: (x[0] != "w", -x[3]))
    items = items[:63]
    nw = sum(1 for x in items if x[0] == "w"); nl = len(items) - nw
    total_w += nw; total_l += nl
    print(f"{name}: {nw} windows, {nl} lamps", file=sys.stderr)
    if items:
        out.append(name + "=" + ";".join(f"{k}{P[0]:.3f},{P[1]:.3f},{P[2]:.3f},{N[0]:.2f},{N[1]:.2f},{N[2]:.2f},{s:.3f},{op:.2f}" for k, P, N, s, op in items))
print(f"total {total_w} windows, {total_l} lamps, {len(out)} models; {dropped} windows dropped as shut in by the model", file=sys.stderr)
body = "\n".join(out)
cs = '''// Generated from the game's building models (Dice Kingdoms 2021.3 build) by tools/window-table (extract.py, then table.py): their lit windows
// (w) and lamps (l) in each model's own space, as x,y,z, normal x,y,z, size, how open (the share of its light the model
// itself lets reach the ground). The models are not readable while the game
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
