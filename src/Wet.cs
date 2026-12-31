using System.Collections.Generic;
using DiceKingdoms.Environment;
using DiceKingdoms.Game;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;
using UV2 = UnityEngine.Vector2;
using UV3 = UnityEngine.Vector3;

namespace Weather;

// The rain's water on the land, simulated. Each island has a grid of water depths, five to a tile. Near the view every
// drop that lands puts its water in the cell it hit; farther off the rain's own rate does. Water runs downhill: over the
// island's own steps, into the small hollows of its ground (a fixed pattern of noise), and, the island being a little
// higher in its middle, slowly out toward its shores; the wind pushes it along and heaps it on the lee side. Where it
// reaches an edge it runs over and falls down the cliff into the sea in thin trickles, still running for a while after
// the storm has passed. Nothing lies under buildings. It dries in the sun, slower under clouds and hardly at night, and
// the ground drinks a little.
// How it looks: a thin film of water only darkens the ground (see-through, as wet soil looks); where it stands deeper it
// is a puddle: drawn in the island's own ground material, so it is the very ground it lies on, only darker (wet), and
// lit like everything else: shadows fall on it, lamps and fires light it. Over it a thin layer darkens it more where it
// is deeper, mirrors the sky (more the flatter it is seen) and glints with the sun off its wind-ruffled surface where
// the sun reaches it.
// Where the ground steps up or down, water stops at the step along a smooth line, not in square stairs. The ground's
// heights are those of the island's mesh as drawn, so water lies on what is seen; ground under the sea's surface (the
// pale shallows by a beach) holds none. When the game rebuilds or repaints an island's ground (a wave, a meteor, a
// new building) the grid follows at once.
internal static class Wet
{
    const float Cell = 0.2f, Step = 0.1f;
    public static float RainRate = 0.0002f;              // depth a second where it rains hardest
    public static float SunDry = 0.00012f, Drink = 0.00003f, DampDry = 0.0065f;
    public static float FilmAt = 0.0012f, PoolAt = 0.006f, FilmCover = 0.3f, Gloss = 0.93f;
    const float Relief = 0.035f, Dome = 0.012f, DomeReach = 3f, Tilt = 0.002f, Flow = 0.22f, WindPush = 0.0016f, Spilled = 0.0016f;

    sealed class Isle
    {
        public IslandGrid G;
        public float Ox, Oz;
        public int Nx, Nz;
        public float[] Gy, Bed, W, Damp, DryK, OE, OW, ON, OS, Spill, SpillFall, NewGy;
        public byte[] Kind, NewLand;         // 0 ground, 1 under a building, 2 no ground (the sea)
        public int Row = -1;                 // the next row of the ground to look at, while it is being looked over
        public bool Ready;
        public sbyte[] SpillDir;
        public int X0, X1, Z0, Z1;           // cells that may hold water
        public bool Any;
        public int Houses = -1;
        public float NextGround;
        public float Oy;
        public byte[] Pal;                   // the palette cell of the ground in each cell (255: not known)
        public float[] MeshY;                // the height of the ground as drawn (NaN: no ground drawn there)
        public UV2[] GroundUv;               // where in the palette the ground in each cell takes its colour from
        public Material PaperMat;            // the ground's own material, and what the game and Dice Seasons give it
        public MaterialPropertyBlock PaperBlock;
        public float[] SunLit;               // per tile (1 by 1): how much of the sun reaches it (0 in shade)
        public int SunCursor;
        public int MeshId, UvHash;           // which mesh that was read from, and its colours (see CheckMesh)
        public float NextMeshCheck;
        public long MeshVersion = long.MinValue;
        public bool Urgent;                  // the ground was just rebuilt: look it over fast
        public int Slot;                     // its columns in the puddles' colour strip
        public readonly Color[] Colours = new Color[PalW];
        public bool HasColours;
        public float NextPalette;
        public int PaletteTex;
    }
    static readonly List<Isle> Isles = new();
    static float _next, _total, _dampDry;
    public static int Trickles, PoolPolys, FilmPolys;
    public static Vector3 LastTrickle;
    static readonly System.Random R = new();
    static float Rnd => (float)R.NextDouble();
    static readonly int[] Dx = { 1, -1, 0, 0 }, Dz = { 0, 0, 1, -1 };

    public static float Amount => _total;
    static readonly long[] Took = new long[4];

    public static void Frame(float dt, float t)
    {
        bool on = Plugin.Rain.Value && Plugin.WetGround.Value && !Sky.Winter;
        if (!on) { if (Isles.Count > 0 || _poolGo != null) Clear(); return; }
        long a = System.Diagnostics.Stopwatch.GetTimestamp(), b = a, c;
        if (t >= _next)
        {
            _next = t + Step;
            Plugin.Try("rain water", () => Simulate(t));
            b = System.Diagnostics.Stopwatch.GetTimestamp();
            Plugin.Try("puddles", Draw);
        }
        c = System.Diagnostics.Stopwatch.GetTimestamp();
        Plugin.Try("puddle ripples", () => Ripple(t));
        long d = System.Diagnostics.Stopwatch.GetTimestamp();
        Took[0] += b - a; Took[1] += c - b; Took[2] += d - c; Took[3]++;
    }

    // A rain drop landed here: its water goes into the cell it hit.
    public static void Drop(Vector3 at)
    {
        float share = Storm.DropShare;
        if (share <= 0f) return;
        var isle = IsleAt(at, out int i);
        if (isle == null || !isle.Ready || isle.Kind[i] != 0) return;
        isle.W[i] += share / (Cell * Cell);
        Wake(isle, i);
    }

    static Isle IsleAt(Vector3 p, out int i)
    {
        foreach (var s in Isles)
        {
            int x = (int)((p.x - s.Ox) / Cell), z = (int)((p.z - s.Oz) / Cell);
            if (x < 0 || z < 0 || x >= s.Nx || z >= s.Nz) continue;
            i = z * s.Nx + x;
            return s;
        }
        i = -1;
        return null;
    }

    static void Wake(Isle s, int i)
    {
        int x = i % s.Nx, z = i / s.Nx;
        if (!s.Any) { s.X0 = s.X1 = x; s.Z0 = s.Z1 = z; s.Any = true; return; }
        if (x < s.X0) s.X0 = x;
        if (x > s.X1) s.X1 = x;
        if (z < s.Z0) s.Z0 = z;
        if (z > s.Z1) s.Z1 = z;
    }

    // ---- the islands' grids ----

    static void Sync(float t)
    {
        int n = 0;
        bool stale = false;
        foreach (var g in Ground.All) { n++; if (Isles.Find(s => s.G == g) == null) stale = true; }
        if (n != Isles.Count) stale = true;
        foreach (var s in Isles) if (s.G == null) stale = true;
        if (stale)
        {
            Isles.Clear();
            foreach (var g in Ground.All)
            {
                var o = (Vector3)g.transform.position;
                var size = g.size;
                var s = new Isle { G = g, Ox = o.x, Oy = o.y, Oz = o.z, Nx = size.x * 5, Nz = size.y * 5, Slot = Isles.Count };
                int c = s.Nx * s.Nz;
                s.Gy = new float[c]; s.Bed = new float[c]; s.W = new float[c]; s.Damp = new float[c]; s.DryK = new float[c];
                s.OE = new float[c]; s.OW = new float[c]; s.ON = new float[c]; s.OS = new float[c];
                s.Spill = new float[c]; s.SpillFall = new float[c]; s.SpillDir = new sbyte[c]; s.Kind = new byte[c];
                s.NewGy = new float[c]; s.NewLand = new byte[c];
                Isles.Add(s);
            }
            _tintDirty = true;
        }
        Buildings.Find(t, 2f);
        foreach (var s in Isles)
        {
            // The game rebuilds an island's ground mesh whenever its ground changes (a wave, a meteor, building):
            // look it over again straight away, quickly, and read its colours again.
            long ver = s.G.meshJobLastCompletedVersion;
            if (ver != s.MeshVersion)
            {
                bool first = s.MeshVersion == long.MinValue;
                s.MeshVersion = ver;
                s.Pal = null;
                if (!first) { s.Row = 0; s.Urgent = true; }
            }
            // The game also repaints a mesh it has already made (its colours, for the island's people) without
            // counting a new version: a few times a minute, a cheap look at whether its colours changed.
            if (t >= s.NextMeshCheck) { s.NextMeshCheck = t + 4f + s.Slot * 0.37f; Plugin.Try("puddle ground check", () => CheckMesh(s)); }
            if (s.Pal == null) { Plugin.Try("puddle ground colours", () => GroundCells(s)); _tintDirty = true; }
            if (s.Row < 0 && (!s.Ready || t >= s.NextGround)) s.Row = 0;
            if (s.Row >= 0) Look(s, t);
            if (s.Ready && s.Houses != Buildings.Version) Shape(s);
            if (t >= s.NextPalette) { s.NextPalette = t + 6f; Plugin.Try("puddle palette", () => ReadPalette(s)); }
        }
        if (_tintDirty) Plugin.Try("puddle colours", BuildTint);
        Plugin.Try("puddle sun", Shade);
    }

    // Which wet tiles near the view the sun reaches, so the sun glints only in puddles out of the shade: those not in a
    // building's shadow (the game's buildings and trees have no colliders to cast rays at, so a building counts as a
    // post as tall as it is wide; trees are not known). A few dozen tiles a step in turn.
    static void Shade()
    {
        if (_poolUsed == 0) return;
        var toSun = Tube.Light.ToSun;
        if (toSun.y <= 0.02f || Day.NightLevel > 0.9f) return;
        float flat = Mathf.Sqrt(toSun.x * toSun.x + toSun.z * toSun.z);
        float hx = flat > 1e-4f ? toSun.x / flat : 0f, hz = flat > 1e-4f ? toSun.z / flat : 0f, reachPerHeight = flat / toSun.y;
        var f = View.Focus;
        float reach = View.Wide * 0.75f + 4f;
        int budget = 60;
        foreach (var s in Isles)
        {
            if (!s.Any) continue;
            int tx = s.Nx / 5, tz = s.Nz / 5;
            if (s.SunLit == null) { s.SunLit = new float[tx * tz]; System.Array.Fill(s.SunLit, 1f); }
            int x0 = Mathf.Max(0, (int)((f.x - reach - s.Ox) / 1f)), x1 = Mathf.Min(tx - 1, (int)((f.x + reach - s.Ox) / 1f));
            int z0 = Mathf.Max(0, (int)((f.z - reach - s.Oz) / 1f)), z1 = Mathf.Min(tz - 1, (int)((f.z + reach - s.Oz) / 1f));
            if (x1 < x0 || z1 < z0) continue;
            int w = x1 - x0 + 1, total = w * (z1 - z0 + 1);
            for (int tried = 0; tried < total && budget > 0; tried++)
            {
                int k = s.SunCursor++ % total;
                int x = x0 + k % w, z = z0 + k / w;
                int i = (z * 5 + 2) * s.Nx + x * 5 + 2;
                if (s.W[i] <= FilmAt && s.W[i - 2] <= FilmAt && s.W[i + 2] <= FilmAt) continue;
                budget--;
                float px = s.Ox + x + 0.5f, pz = s.Oz + z + 0.5f;
                bool shade = false;
                foreach (var (at, r) in Buildings.All)
                {
                    float dx = at.x - px, dz = at.z - pz, along = dx * hx + dz * hz;
                    if (along < -r) continue;
                    float side = Mathf.Abs(dx * hz - dz * hx);
                    if (side < r * 0.8f && along < (1f + 1.5f * r) * reachPerHeight + r) { shade = true; break; }
                }
                int t = z * tx + x;
                s.SunLit[t] = s.SunLit[t] * 0.4f + (shade ? 0f : 0.6f);
            }
        }
    }

    // The ground is looked over a few rows a step (asking the game for heights is slow), and the island reshaped only
    // if it has changed.
    static void Look(Isle s, float t)
    {
        int nx = s.Nx, end = Mathf.Min(s.Nz, s.Row + (s.Urgent ? 30 : 12));
        // (Straight from the game, not the remembered heights, which may be from before the ground changed.)
        for (int z = s.Row; z < end; z++)
            for (int x = 0; x < nx; x++)
            {
                int i = z * nx + x;
                // The ground as drawn, where it has been read (see GroundCells): ground that lies under the sea's
                // surface (the shallows by a beach) is sea. Otherwise the game's height map.
                float my = s.MeshY != null ? s.MeshY[i] : float.NaN;
                if (!float.IsNaN(my))
                {
                    bool dry = my >= Ground.WaterLevel + 0.01f;
                    s.NewGy[i] = dry ? my : Ground.WaterLevel;
                    s.NewLand[i] = dry ? (byte)1 : (byte)0;
                    continue;
                }
                float h;
                try { h = s.G.Height(new Unity.Mathematics.float2((x + 0.5f) * Cell, (z + 0.5f) * Cell)); } catch (System.Exception) { h = -9f; }
                bool land = !float.IsNaN(h) && h >= -0.3f && s.MeshY == null;
                s.NewGy[i] = land ? s.Oy + h : Ground.WaterLevel;
                s.NewLand[i] = land ? (byte)1 : (byte)0;
            }
        s.Row = end;
        if (end < s.Nz) return;
        s.Row = -1;
        s.Urgent = false;
        s.NextGround = t + 15f + Rnd * 3f;
        bool changed = !s.Ready;
        for (int i = 0; i < s.Gy.Length && !changed; i++)
            if (Mathf.Abs(s.NewGy[i] - s.Gy[i]) > 0.01f || (s.NewLand[i] == 1) != (s.Kind[i] != 2)) changed = true;
        if (!changed) return;
        bool was = s.Ready;
        for (int i = 0; i < s.Gy.Length; i++)
        {
            // Where the ground itself went (washed away, blasted, raised) the water and the wet go with it.
            if (was && (Mathf.Abs(s.NewGy[i] - s.Gy[i]) > 0.05f || s.NewLand[i] != 1)) { s.W[i] = 0f; s.Damp[i] = 0f; }
            s.Gy[i] = s.NewGy[i];
            s.Kind[i] = s.NewLand[i] == 1 ? (byte)0 : (byte)2;
        }
        s.Ready = true;
        Shape(s);
    }

    // Where buildings stand, the hollows of the ground, and the rise toward the island's middle.
    static void Shape(Isle s)
    {
        s.Houses = Buildings.Version;
        int nx = s.Nx, nz = s.Nz;
        for (int i = 0; i < s.Kind.Length; i++) if (s.Kind[i] == 1) s.Kind[i] = 0;
        foreach (var (at, r) in Buildings.All)
        {
            float rr = r * 0.75f;
            int x0 = Mathf.Max(0, (int)((at.x - rr - s.Ox) / Cell)), x1 = Mathf.Min(nx - 1, (int)((at.x + rr - s.Ox) / Cell));
            int z0 = Mathf.Max(0, (int)((at.z - rr - s.Oz) / Cell)), z1 = Mathf.Min(nz - 1, (int)((at.z + rr - s.Oz) / Cell));
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                {
                    int i = z * nx + x;
                    if (s.Kind[i] != 0) continue;
                    float dx = s.Ox + (x + 0.5f) * Cell - at.x, dz = s.Oz + (z + 0.5f) * Cell - at.z;
                    if (dx * dx + dz * dz < rr * rr) { s.Kind[i] = 1; s.W[i] = 0f; s.Damp[i] = 0f; }
                }
        }
        // How far each cell is from the shore (in cells), by spreading in from every cell that is not ground.
        var dist = new int[nx * nz];
        var queue = new Queue<int>();
        for (int i = 0; i < dist.Length; i++)
        {
            int x = i % nx, z = i / nx;
            bool shore = s.Kind[i] == 2 || x == 0 || z == 0 || x == nx - 1 || z == nz - 1;
            dist[i] = shore ? 0 : int.MaxValue;
            if (shore) queue.Enqueue(i);
        }
        while (queue.Count > 0)
        {
            int i = queue.Dequeue(), x = i % nx, z = i / nx;
            for (int k = 0; k < 4; k++)
            {
                int ax = x + Dx[k], az = z + Dz[k];
                if (ax < 0 || az < 0 || ax >= nx || az >= nz) continue;
                int j = az * nx + ax;
                if (dist[j] <= dist[i] + 1) continue;
                dist[j] = dist[i] + 1;
                queue.Enqueue(j);
            }
        }
        for (int i = 0; i < dist.Length; i++)
        {
            if (s.Kind[i] == 2) { s.Bed[i] = s.Gy[i]; s.W[i] = 0f; s.Damp[i] = 0f; continue; }
            float px = s.Ox + (i % nx + 0.5f) * Cell, pz = s.Oz + (i / nx + 0.5f) * Cell;
            // A steeper rise near the shore and a very gentle one all the way in, so that water on flat ground still
            // finds its way out in the end instead of filling every hollow into one lake.
            float low = Low(px, pz), d = dist[i] * Cell;
            s.Bed[i] = s.Gy[i] - low * Relief + Mathf.Min(d, DomeReach) * Dome + d * Tilt;
            // Higher ground dries first, hollows last.
            s.DryK[i] = 0.55f + 0.9f * (1f - low) + 0.25f * Noise.Perlin(px * 0.9f + 5.5f, pz * 0.9f + 12.1f);
        }
    }

    // The hollows of the ground: puddle-sized dips (about a tile or less across), ragged at the edges.
    static float Low(float x, float z)
    {
        float n = Noise.Perlin(x * 0.55f + 31.7f, z * 0.55f + 7.3f) * 0.55f + Noise.Perlin(x * 1.3f + 3.1f, z * 1.3f + 91.4f) * 0.3f
            + Noise.Perlin(x * 3.1f + 17.9f, z * 3.1f + 53.2f) * 0.15f;
        return Mathf.Clamp01((n - 0.42f) * 2.6f);
    }

    // ---- the water ----

    static void Simulate(float t)
    {
        Sync(t);
        float sun = (1f - Day.NightLevel) * (1f - 0.85f * Sky.CloudLevel);
        float dry = (SunDry * sun + Drink) * Step;
        _dampDry = (DampDry * sun + 0.0006f) * Step;
        var focus = View.Focus;
        float reach = View.Wide * 0.75f + 6f;
        float total = 0f;
        Trickles = 0;
        foreach (var s in Isles)
        {
            if (!s.Ready) continue;
            Rainfall(s, t);
            if (!s.Any) continue;
            var wind = Wind.Sample(new Vector3(s.Ox + s.Nx * Cell * 0.5f, 0f, s.Oz + s.Nz * Cell * 0.5f), out _);
            Run(s, wind, dry);
            bool near = focus.x > s.Ox - reach && focus.z > s.Oz - reach && focus.x < s.Ox + s.Nx * Cell + reach && focus.z < s.Oz + s.Nz * Cell + reach;
            Spills(s, near);
            if (!s.Any) continue;
            for (int z = s.Z0; z <= s.Z1; z++)
                for (int x = s.X0; x <= s.X1; x++) total += s.W[z * s.Nx + x];
        }
        _total = total * Cell * Cell;
    }

    // The rain's rate on each tile of the island, but where the drops themselves bring it.
    static void Rainfall(Isle s, float t)
    {
        bool any = false;
        float cx = s.Ox + s.Nx * Cell * 0.5f, cz = s.Oz + s.Nz * Cell * 0.5f, half = Mathf.Max(s.Nx, s.Nz) * Cell * 0.75f;
        foreach (var c in Thunder.Cells)
        {
            if (c.Raining(t) <= 0.01f) continue;
            var o = c.Centre(t);
            if (Mathf.Abs(o.x - cx) < c.Radius * 1.2f + half && Mathf.Abs(o.z - cz) < c.Radius * 1.2f + half) { any = true; break; }
        }
        if (!any) return;
        var box = Storm.DropCentre;
        float bh = Storm.DropHalf;
        int tx = s.Nx / 5, tz = s.Nz / 5;
        for (int j = 0; j < tz; j++)
            for (int k = 0; k < tx; k++)
            {
                var p = new Vector3(s.Ox + (k + 0.5f) * 5f * Cell, 0f, s.Oz + (j + 0.5f) * 5f * Cell);
                float rain = Thunder.RainAt(p, t);
                if (rain <= 0.01f) continue;
                // All the ground the rain falls on darkens within some seconds; the water itself comes from the drops
                // where they are made.
                bool drops = bh > 0f && Mathf.Abs(p.x - box.x) < bh && Mathf.Abs(p.z - box.z) < bh;
                float add = drops ? 0f : RainRate * rain * Step, wet = rain * Step * 0.15f;
                for (int z = j * 5; z < j * 5 + 5; z++)
                    for (int x = k * 5; x < k * 5 + 5; x++)
                    {
                        int i = z * s.Nx + x;
                        if (s.Kind[i] != 0) continue;
                        s.W[i] += add;
                        s.Damp[i] = Mathf.Min(1f, s.Damp[i] + wet);
                    }
                Wake(s, j * 5 * s.Nx + k * 5);
                Wake(s, (j * 5 + 4) * s.Nx + k * 5 + 4);
            }
    }

    // One step of flow: each cell sends water to its lower neighbours in proportion to the drop in the water's surface
    // (the wind tilting it a little), never more than it has; over an edge into the sea it pours away.
    static void Run(Isle s, Vector3 wind, float dry)
    {
        int nx = s.Nx, nz = s.Nz;
        int x0 = Mathf.Max(0, s.X0 - 1), x1 = Mathf.Min(nx - 1, s.X1 + 1), z0 = Mathf.Max(0, s.Z0 - 1), z1 = Mathf.Min(nz - 1, s.Z1 + 1);
        var W = s.W; var B = s.Bed; var K = s.Kind;
        float pe = wind.x * WindPush, pn = wind.z * WindPush;
        for (int z = z0; z <= z1; z++)
            for (int x = x0; x <= x1; x++)
            {
                int i = z * nx + x;
                float w = W[i];
                if (K[i] != 0 || w <= 0f) { s.OE[i] = s.OW[i] = s.ON[i] = s.OS[i] = 0f; continue; }
                float h = B[i] + w;
                float e = Out(s, i, x + 1 < nx ? i + 1 : -1, h, pe, w);
                float wv = Out(s, i, x > 0 ? i - 1 : -1, h, -pe, w);
                float n = Out(s, i, z + 1 < nz ? i + nx : -1, h, pn, w);
                float so = Out(s, i, z > 0 ? i - nx : -1, h, -pn, w);
                float sum = e + wv + n + so;
                if (sum > w) { float k = w / sum; e *= k; wv *= k; n *= k; so *= k; }
                s.OE[i] = e; s.OW[i] = wv; s.ON[i] = n; s.OS[i] = so;
            }
        int mx0 = int.MaxValue, mx1 = -1, mz0 = int.MaxValue, mz1 = -1;
        var D = s.Damp; var DK = s.DryK;
        for (int z = z0; z <= z1; z++)
            for (int x = x0; x <= x1; x++)
            {
                int i = z * nx + x;
                if (K[i] != 0) continue;
                float w = W[i] - (s.OE[i] + s.OW[i] + s.ON[i] + s.OS[i]);
                if (x > 0) w += s.OE[i - 1];
                if (x + 1 < nx) w += s.OW[i + 1];
                if (z > 0) w += s.ON[i - nx];
                if (z + 1 < nz) w += s.OS[i + nx];
                w -= dry;
                if (w < 1e-6f) w = 0f;
                W[i] = w;
                // The ground is dark where water is or was: at once where water comes, drying slowly after.
                float wet = w / FilmAt, damp = D[i];
                damp = wet >= damp ? Mathf.Min(1f, wet) : Mathf.Max(Mathf.Min(1f, wet), damp - _dampDry * DK[i]);
                if (damp < 0.01f) damp = 0f;
                D[i] = damp;
                if (w > 0f || damp > 0f) { if (x < mx0) mx0 = x; if (x > mx1) mx1 = x; if (z < mz0) mz0 = z; if (z > mz1) mz1 = z; }
            }
        // Flows that were worked out for the edge of the last box must not be read again next step.
        for (int z = z0; z <= z1; z++)
            for (int x = x0; x <= x1; x++) { int i = z * nx + x; s.OE[i] = s.OW[i] = s.ON[i] = s.OS[i] = 0f; }
        s.Any = mx1 >= 0;
        if (s.Any) { s.X0 = mx0; s.X1 = mx1; s.Z0 = mz0; s.Z1 = mz1; }
    }

    // What one cell sends one way. Toward the sea or off the grid it pours over the edge (counted, for the trickles);
    // down a step of the island the same, in a smaller way; into a building not at all.
    static float Out(Isle s, int i, int j, float h, float push, float w)
    {
        if (j < 0 || s.Kind[j] == 2)
        {
            float o = w * 0.45f;
            s.Spill[i] += o;
            s.SpillFall[i] = s.Gy[i] - Ground.WaterLevel;
            s.SpillDir[i] = (sbyte)(j < 0 ? -2 : DirTo(i, j));
            return o;
        }
        if (s.Kind[j] == 1) return 0f;
        float d = h - (s.Bed[j] + s.W[j]) + push;
        if (d <= 0f) return 0f;
        float f = d * Flow;
        float fall = s.Gy[i] - s.Gy[j];
        if (fall > 0.15f) { s.Spill[i] += f; s.SpillFall[i] = fall; s.SpillDir[i] = (sbyte)DirTo(i, j); }
        return f;
    }

    static int DirTo(int i, int j) => j == i + 1 ? 0 : j == i - 1 ? 1 : j > i ? 2 : 3;

    // Water going over an edge falls in thin trickles, where they can be seen.
    static void Spills(Isle s, bool near)
    {
        if (!s.Any) return;
        int nx = s.Nx;
        for (int z = Mathf.Max(0, s.Z0 - 1); z <= Mathf.Min(s.Nz - 1, s.Z1 + 1); z++)
            for (int x = Mathf.Max(0, s.X0 - 1); x <= Mathf.Min(nx - 1, s.X1 + 1); x++)
            {
                int i = z * nx + x;
                float sp = s.Spill[i];
                if (sp <= 0f) continue;
                if (!near || s.SpillDir[i] < 0 || Trickles > 160) { s.Spill[i] = 0f; continue; }
                if (sp < Spilled) continue;
                // It goes over in gushes: a few drops at once, at different speeds, so they string out down the cliff
                // into a little stream.
                int n = Mathf.Min(6, 2 + (int)(sp / Spilled));
                s.Spill[i] = 0f;
                int d = s.SpillDir[i];
                var dir = new Vector3(Dx[d], 0f, Dz[d]);
                var at = new Vector3(s.Ox + (x + 0.5f) * Cell, s.Gy[i] + 0.01f, s.Oz + (z + 0.5f) * Cell) + dir * (Cell * 0.5f);
                if (!View.Visible(at, 0.5f)) continue;
                for (int k = 0; k < n; k++)
                {
                    var side = new Vector3(-dir.z, 0f, dir.x) * ((Rnd - 0.5f) * Cell);
                    Rain.Trickle(at + side * 0.4f, dir * (0.2f + Rnd * 0.2f) + Vector3.down * (0.1f + k * 0.35f + Rnd * 0.2f), s.Gy[i] - s.SpillFall[i]);
                    Trickles++;
                    LastTrickle = at;
                }
            }
    }

    // ---- how it looks ----

    // Each piece of a surface is a polygon of up to six points (a fan; points it does not use repeat its last one). Only
    // the pieces in use are sent to the meshes.
    const int MaxFilm = 30000, MaxPool = 12000, Slots = 6;
    static GameObject _filmGo, _poolGo, _skyGo;
    static Mesh _filmMesh, _poolMesh, _skyMesh;
    static Material _poolMat, _wetMat;
    static readonly UV3[] FV = new UV3[MaxFilm * Slots], PV = new UV3[MaxPool * Slots], PN = new UV3[MaxPool * Slots], SV = new UV3[MaxPool * Slots];
    static readonly Color[] FC = new Color[MaxFilm * Slots], SC = new Color[MaxPool * Slots];
    static readonly UV2[] PU = new UV2[MaxPool * Slots];
    static readonly byte[] PolyN = new byte[MaxPool];
    static Il2CppStructArray<UV3> _fv, _pv, _pn, _sv;
    static Il2CppStructArray<Color> _fc, _sc;
    static Il2CppStructArray<UV2> _pu;
    static Il2CppStructArray<int> _tris;
    static int _poolUsed, _filmUsed, _filmSent, _poolSent, _skySent;
    static float _nextRipple;
    static bool _filmTurn;
    const MeshUpdateFlags Quiet = MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices | MeshUpdateFlags.DontResetBoneBounds;

    static bool MakeLook()
    {
        if (_poolGo != null) return true;
        var lit = Shader.Find("HDRP/Lit");
        var mist = Tube.Mat();
        if (lit == null || mist == null) return false;
        // The puddle itself is normally drawn in each island's own ground material (see SendPaper), darker; this lit
        // smooth material, coloured from a strip of guessed ground colours (see BuildTint), is the stand-in when that
        // is off or an island's material is not known yet. Over either a thin layer: the sky, the depth's darkening
        // and the sun's glints (see Mirror).
        _poolMat = new Material(lit) { name = "dice-weather-puddle" };
        _poolMat.hideFlags = HideFlags.HideAndDontSave;
        _poolMat.SetColor("_BaseColor", Color.white);
        if (_tint == null) BuildTint();
        _poolMat.SetTexture("_BaseColorMap", _tint);
        _poolMat.SetFloat("_Smoothness", Gloss);
        _poolMat.SetFloat("_Metallic", 0f);
        // The see-through layers (the wet ground's darkening, the sky in the puddles) go before the rain, so drops
        // falling into a puddle are seen over it.
        _wetMat = new Material(mist) { name = "dice-weather-wet", renderQueue = 2990 };
        _wetMat.hideFlags = HideFlags.HideAndDontSave;
        var tris = new int[MaxFilm * 12];
        for (int p = 0; p < MaxFilm; p++)
        {
            int b = p * Slots, o = p * 12;
            for (int k = 0; k < 4; k++) { tris[o + k * 3] = b; tris[o + k * 3 + 1] = b + k + 2; tris[o + k * 3 + 2] = b + k + 1; }
        }
        _tris = new Il2CppStructArray<int>(tris);
        _poolGo = Surface("dice-weather-puddles", _poolMat, out _poolMesh, true);
        _skyGo = Surface("dice-weather-puddle-sky", _wetMat, out _skyMesh, false);
        _filmGo = Surface("dice-weather-wet-ground", _wetMat, out _filmMesh, false);
        _pv = new Il2CppStructArray<UV3>(MaxPool * Slots); _pn = new Il2CppStructArray<UV3>(MaxPool * Slots); _pu = new Il2CppStructArray<UV2>(MaxPool * Slots);
        _sv = new Il2CppStructArray<UV3>(MaxPool * Slots); _sc = new Il2CppStructArray<Color>(MaxPool * Slots);
        _fv = new Il2CppStructArray<UV3>(MaxFilm * Slots); _fc = new Il2CppStructArray<Color>(MaxFilm * Slots);
        _filmSent = _poolSent = _skySent = 0;
        return true;
    }

    static GameObject Surface(string name, Material mat, out Mesh mesh, bool lit)
    {
        var go = new GameObject(name);
        Object.DontDestroyOnLoad(go);
        go.layer = Ground.Layer();
        mesh = new Mesh { name = name, indexFormat = IndexFormat.UInt32 };
        mesh.hideFlags = HideFlags.HideAndDontSave;
        mesh.MarkDynamic();
        mesh.bounds = new Bounds(UV3.zero, UV3.one * 5000f);
        go.AddComponent<MeshFilter>().sharedMesh = mesh;
        var r = go.AddComponent<MeshRenderer>();
        r.sharedMaterial = mat;
        r.shadowCastingMode = ShadowCastingMode.Off;
        r.receiveShadows = lit;
        go.SetActive(false);
        return go;
    }

    // The puddles in the ground's own material: one part of the mesh for each island, in that island's material with
    // its palette (as the game and Dice Seasons paint it), so a puddle shows exactly the ground it lies on, darker.
    static void SendPaper(int polys)
    {
        var r = _poolGo.GetComponent<MeshRenderer>();
        int n = Isles.Count;
        if (_papersDirty || _paperSubs != n)
        {
            _papersDirty = false;
            var mats = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Material>(n);
            for (int k = 0; k < n; k++) mats[k] = Isles[k].PaperMat != null ? Isles[k].PaperMat : _poolMat;
            r.sharedMaterials = mats;
            _blocksDirty = true;
        }
        int nv = polys * Slots;
        if (_paperSubs != n)
        {
            _poolMesh.subMeshCount = n;
            _paperSubs = n;
            _poolSent = int.MaxValue;
        }
        bool grow = nv >= _poolSent;
        if (!grow) SetParts(n);
        _poolMesh.SetVertices(_pv, 0, nv, Quiet);
        _poolMesh.SetNormals(_pn, 0, nv, Quiet);
        _poolMesh.SetUVs(0, _pu, 0, nv, Quiet);
        if (grow) SetParts(n);
        _poolSent = nv;
        if (_blocksDirty)
        {
            _blocksDirty = false;
            for (int k = 0; k < n; k++) if (Isles[k].PaperBlock != null) r.SetPropertyBlock(Isles[k].PaperBlock, k);
        }
    }

    static void SetParts(int n)
    {
        for (int k = 0; k < n; k++)
        {
            int from = k < PoolFrom.Count ? PoolFrom[k] : 0, cnt = k < PoolCount.Count ? PoolCount[k] : 0;
            _poolMesh.SetTriangles(_tris, from * 12, cnt * 12, k, false, 0);
        }
    }

    // Sends this many pieces to a mesh: points (and what goes with them) first when it grows, the triangles first when
    // it shrinks, so they never point past its end.
    static void Send(Mesh m, ref int sent, int polys, Il2CppStructArray<UV3> v, Il2CppStructArray<Color> c, Il2CppStructArray<UV2> uv, Il2CppStructArray<UV3> n)
    {
        int nv = polys * Slots, ni = polys * 12;
        if (nv < sent) m.SetTriangles(_tris, 0, ni, 0, false, 0);
        m.SetVertices(v, 0, nv, Quiet);
        if (n != null) m.SetNormals(n, 0, nv, Quiet);
        if (c != null) m.SetColors(c, 0, nv, Quiet);
        if (uv != null) m.SetUVs(0, uv, 0, nv, Quiet);
        if (nv >= sent) m.SetTriangles(_tris, 0, ni, 0, false, 0);
        sent = nv;
    }

    static unsafe void Put(UV3[] from, Il2CppStructArray<UV3> to, int count)
    {
        long bytes = count * 12L;
        fixed (UV3* src = from) System.Buffer.MemoryCopy(src, (void*)(to.Pointer + 4 * System.IntPtr.Size), bytes, bytes);
    }

    static unsafe void Put(Color[] from, Il2CppStructArray<Color> to, int count)
    {
        long bytes = count * 16L;
        fixed (Color* src = from) System.Buffer.MemoryCopy(src, (void*)(to.Pointer + 4 * System.IntPtr.Size), bytes, bytes);
    }

    static unsafe void Put(UV2[] from, Il2CppStructArray<UV2> to, int count)
    {
        long bytes = count * 8L;
        fixed (UV2* src = from) System.Buffer.MemoryCopy(src, (void*)(to.Pointer + 4 * System.IntPtr.Size), bytes, bytes);
    }

    // Each step: the puddles near the view, cut out of the depth grid along their outlines; every other step the wet
    // ground likewise (it changes slowly), so that no one frame does both.
    static void Draw()
    {
        bool any = false;
        foreach (var s in Isles) any |= s.Any;
        if (!any) { Hide(); return; }
        if (!MakeLook()) return;
        _filmTurn = !_filmTurn;
        bool film = _filmTurn;
        var f = View.Focus;
        float reach = View.Wide * 0.75f + 4f;
        int count = 0;
        if (!film) { PoolFrom.Clear(); PoolCount.Clear(); }
        foreach (var s in Isles)
        {
            if (!film) { PoolFrom.Add(count); PoolCount.Add(0); }
            if (!s.Any) continue;
            int x0 = Mathf.Max(s.X0 - 1, (int)((f.x - reach - s.Ox) / Cell)), x1 = Mathf.Min(s.X1, (int)((f.x + reach - s.Ox) / Cell));
            int z0 = Mathf.Max(s.Z0 - 1, (int)((f.z - reach - s.Oz) / Cell)), z1 = Mathf.Min(s.Z1, (int)((f.z + reach - s.Oz) / Cell));
            x0 = Mathf.Max(0, x0); z0 = Mathf.Max(0, z0); x1 = Mathf.Min(s.Nx - 2, x1); z1 = Mathf.Min(s.Nz - 2, z1);
            int max = film ? MaxFilm : MaxPool;
            var field = film ? s.Damp : s.W;
            float at = film ? 0.04f : PoolAt;
            // A tile (5 by 5 cells) at a time, only those in view.
            for (int tz = z0 / 5; tz <= z1 / 5; tz++)
                for (int tx = x0 / 5; tx <= x1 / 5; tx++)
                {
                    var mid = new Vector3(s.Ox + (tx + 0.5f) * 5f * Cell, s.Gy[Mathf.Min(s.Nz - 1, tz * 5 + 2) * s.Nx + Mathf.Min(s.Nx - 1, tx * 5 + 2)], s.Oz + (tz + 0.5f) * 5f * Cell);
                    if (!View.Visible(mid, 1f)) continue;
                    for (int z = Mathf.Max(z0, tz * 5); z <= Mathf.Min(z1, tz * 5 + 4); z++)
                        for (int x = Mathf.Max(x0, tx * 5); x <= Mathf.Min(x1, tx * 5 + 4); x++)
                            if (count < max) count += Cut(s, field, x, z, at, count, max, film);
                }
            if (!film) PoolCount[PoolCount.Count - 1] = count - PoolFrom[PoolFrom.Count - 1];
        }
        if (film)
        {
            _filmUsed = FilmPolys = count;
            Put(FV, _fv, count * Slots); Put(FC, _fc, count * Slots);
            Send(_filmMesh, ref _filmSent, count, _fv, _fc, null, null);
            _filmGo.SetActive(count > 0);
            return;
        }
        _poolUsed = PoolPolys = count;
        int nv = count * Slots;
        for (int i = 0; i < nv; i++) { SV[i].x = PV[i].x; SV[i].y = PV[i].y + 0.002f; SV[i].z = PV[i].z; }
        // The surface and its sky are worked out now for the new pieces, so they never show unruffled.
        Ripple(Time.time, true);
        Put(PV, _pv, nv); Put(PU, _pu, nv); Put(PN, _pn, nv);
        if (PaperBody) SendPaper(count); else Send(_poolMesh, ref _poolSent, count, _pv, null, _pu, _pn);
        Put(SV, _sv, nv); Put(SC, _sc, nv);
        Send(_skyMesh, ref _skySent, count, _sv, _sc, null, null);
        _poolGo.SetActive(count > 0);
        _skyGo.SetActive(count > 0);
        Reflect(Reflections && count > 0);
    }

    static readonly float[] CX = new float[4], CY = new float[4], CZ = new float[4], CG = new float[4];
    static readonly float[] CornerD = new float[4], CornerW = new float[4];
    static readonly int[] CI = new int[4];

    // One square between four cell centres, clipped to where the water is deeper than the threshold (the outline cuts
    // its sides where the depth crosses it). Its corners on one level of the ground make one piece; where the square
    // spans a step of the island, the corners on each level make their own piece, which ends half way to the corner on
    // the other level, so along a step the edge runs smoothly instead of in square stairs. Pieces written: 0 to 2.
    static int Cut(Isle s, float[] field, int x, int z, float at, int poly, int max, bool film)
    {
        int nx = s.Nx;
        CI[0] = z * nx + x; CI[1] = CI[0] + 1; CI[2] = CI[0] + nx + 1; CI[3] = CI[0] + nx;
        bool any = false;
        for (int k = 0; k < 4; k++) { CornerD[k] = field[CI[k]]; any |= CornerD[k] > at; }
        if (!any) return 0;
        float px = s.Ox + (x + 0.5f) * Cell, pz = s.Oz + (z + 0.5f) * Cell;
        CX[0] = px; CX[1] = px + Cell; CX[2] = px + Cell; CX[3] = px;
        CZ[0] = pz; CZ[1] = pz; CZ[2] = pz + Cell; CZ[3] = pz + Cell;
        for (int k = 0; k < 4; k++)
        {
            int i = CI[k];
            CornerW[k] = s.W[i];
            CG[k] = s.Gy[i];
            CY[k] = Level(s, i, CornerW[k], film);
        }
        int used = 0, made = 0;
        for (int pass = 0; pass < 2 && poly + made < max; pass++)
        {
            int best = -1;
            for (int k = 0; k < 4; k++)
                if ((used >> k & 1) == 0 && CornerD[k] > at && (best < 0 || CornerD[k] > CornerD[best])) best = k;
            if (best < 0) break;
            int group = 0;
            for (int k = 0; k < 4; k++)
                if ((used >> k & 1) == 0 && Mathf.Abs(CG[k] - CG[best]) <= 0.08f) group |= 1 << k;
            used |= group;
            if (Piece(s, group, best, at, poly + made, film)) made++;
        }
        return made;
    }

    static bool Piece(Isle s, int group, int lead, float at, int poly, bool film)
    {
        int b = poly * Slots, n = 0;
        float col = 0f, row = -1f;
        if (!film)
        {
            if (PaperBody && s.GroundUv != null) { var g = s.GroundUv[CI[lead]]; col = g.x; row = g.y; }
            else col = Column(s, CI[lead]);
        }
        _row = row;
        for (int k = 0; k < 4; k++)
        {
            int m = (k + 1) & 3;
            bool gk = (group >> k & 1) != 0, gm = (group >> m & 1) != 0;
            float fa = CornerD[k] - at, fb = CornerD[m] - at;
            bool ink = gk && fa > 0f, inm = gm && fb > 0f;
            if (ink) Point(b + n++, CX[k], CY[k], CZ[k], CornerD[k], CornerW[k], film, col);
            if (ink == inm) continue;
            if (gk && gm)
            {
                float u = fa / (fa - fb);
                Point(b + n++, CX[k] + (CX[m] - CX[k]) * u, ink ? CY[k] : CY[m], CZ[k] + (CZ[m] - CZ[k]) * u, at, CornerW[k] + (CornerW[m] - CornerW[k]) * u, film, col);
            }
            else
            {
                // Toward a corner on the other level of a step: up to half way, as deep as it is here.
                int src = ink ? k : m;
                Point(b + n++, (CX[k] + CX[m]) * 0.5f, CY[src], (CZ[k] + CZ[m]) * 0.5f, CornerD[src], CornerW[src], film, col);
            }
        }
        if (n < 3) return false;
        if (!film) PolyN[poly] = (byte)n;
        for (int k = n; k < Slots; k++)
        {
            if (film) { FV[b + k] = FV[b + n - 1]; FC[b + k] = FC[b + n - 1]; }
            else { PV[b + k] = PV[b + n - 1]; PU[b + k] = PU[b + n - 1]; PDep[b + k] = PDep[b + n - 1]; }
        }
        return true;
    }

    static float Level(Isle s, int i, float d, bool film)
    {
        if (s.Kind[i] != 0) return s.Gy[i] + 0.004f;
        return s.Gy[i] + (film ? 0.004f : 0.006f + Mathf.Min(d, 0.05f) * 0.1f);
    }

    // (Unity's own vectors and colours are written field by field: their constructors and maths are calls into the
    // game, far too slow for every point every frame.)
    static void Point(int i, float x, float y, float z, float v, float d, bool film, float col)
    {
        if (film)
        {
            FV[i].x = x; FV[i].y = y; FV[i].z = z;
            // Darkened where wet (v: how damp); inside a puddle the puddle itself shows.
            float cover = FilmCover * Mathf.Pow(Mathf.Clamp01(v), 0.7f) * (1f - Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((d - PoolAt) / (PoolAt * 0.8f))));
            float a = Mathf.Sqrt(Mathf.Clamp01(cover));
            FC[i].r = 0f; FC[i].g = 0f; FC[i].b = 0f; FC[i].a = a;
        }
        else
        {
            PV[i].x = x; PV[i].y = y; PV[i].z = z;
            // The colour strip: across, the ground's palette cell under it; down, how deep (darker deeper).
            float deep = Mathf.Clamp01((d - PoolAt) / 0.02f);
            PDep[i] = deep;
            PU[i].x = col; PU[i].y = _row >= 0f ? _row : (deep * (Rows - 1) + 0.5f) / Rows;
        }
    }

    // ---- the colour of the ground under the water ----

    const int PalW = 65, Rows = 16;          // 64 palette cells and one for ground of unknown colour
    static readonly int TintId = Shader.PropertyToID("_ColorTint");
    static bool _papersDirty = true, _blocksDirty = true;
    static readonly List<int> PoolFrom = new(), PoolCount = new();
    static int _paperSubs;
    static readonly int PaletteId = Shader.PropertyToID("_ColorPalette");
    static Texture2D _tint;
    static bool _tintDirty = true;
    static MaterialPropertyBlock _block;
    static readonly float[] PDep = new float[MaxPool * Slots];
    static float _row;

    static float Column(Isle s, int i)
    {
        int cell = s.Pal != null ? s.Pal[i] : 255;
        if (cell >= 64) cell = 64;
        int width = Mathf.Max(1, Isles.Count) * PalW;
        return (s.Slot * PalW + cell + 0.5f) / width;
    }

    // Which palette cell the island's ground shows in each cell of the grid: from its own mesh (the top surface only,
    // not the sides of its steps), at the middle of each cell.
    static void GroundCells(Isle s)
    {
        var pal = new byte[s.Nx * s.Nz];
        System.Array.Fill(pal, (byte)255);
        s.Pal = pal;
        s.MeshY = null;
        s.GroundUv = null;
        s.MeshId = 0;
        var mf = s.G.groundMeshFilter;
        var mesh = mf != null ? mf.sharedMesh : null;
        if (mesh == null || !mesh.isReadable) return;
        var verts = mesh.vertices;
        var uvs = mesh.uv;
        var tris = mesh.triangles;
        if (verts == null || uvs == null || tris == null || uvs.Length != verts.Length) return;
        var m = mf.transform.localToWorldMatrix;
        int nv = verts.Length;
        var wx = new float[nv]; var wy = new float[nv]; var wz = new float[nv]; var tu = new float[nv]; var tv = new float[nv];
        for (int i = 0; i < nv; i++)
        {
            var v = verts[i];
            wx[i] = m.m00 * v.x + m.m01 * v.y + m.m02 * v.z + m.m03;
            wy[i] = m.m10 * v.x + m.m11 * v.y + m.m12 * v.z + m.m13;
            wz[i] = m.m20 * v.x + m.m21 * v.y + m.m22 * v.z + m.m23;
            var uv = uvs[i];
            tu[i] = uv.x; tv[i] = uv.y;
        }
        var top = new float[pal.Length];
        System.Array.Fill(top, -1e9f);
        var uvAt = new UV2[pal.Length];
        int nt = tris.Length, nx = s.Nx, nz = s.Nz;
        var T = new int[nt];
        for (int i = 0; i < nt; i++) T[i] = tris[i];
        for (int t = 0; t + 2 < nt; t += 3)
        {
            int ia = T[t], ib = T[t + 1], ic = T[t + 2];
            float ax = wx[ia], ay = wy[ia], az = wz[ia], bx = wx[ib], by = wy[ib], bz = wz[ib], cx = wx[ic], cy = wy[ic], cz = wz[ic];
            float e1x = bx - ax, e1y = by - ay, e1z = bz - az, e2x = cx - ax, e2y = cy - ay, e2z = cz - az;
            float nxx = e1y * e2z - e1z * e2y, nyy = e1z * e2x - e1x * e2z, nzz = e1x * e2y - e1y * e2x;
            float len = Mathf.Sqrt(nxx * nxx + nyy * nyy + nzz * nzz);
            if (len < 1e-8f || nyy < 0.5f * len) continue;          // only faces that look up, not walls or overhangs
            float den = (bz - cz) * (ax - cx) + (cx - bx) * (az - cz);
            if (Mathf.Abs(den) < 1e-9f) continue;
            float minx = Mathf.Min(ax, Mathf.Min(bx, cx)), maxx = Mathf.Max(ax, Mathf.Max(bx, cx));
            float minz = Mathf.Min(az, Mathf.Min(bz, cz)), maxz = Mathf.Max(az, Mathf.Max(bz, cz));
            int x0 = Mathf.Max(0, Mathf.CeilToInt((minx - s.Ox) / Cell - 0.5f)), x1 = Mathf.Min(nx - 1, Mathf.FloorToInt((maxx - s.Ox) / Cell - 0.5f));
            int z0 = Mathf.Max(0, Mathf.CeilToInt((minz - s.Oz) / Cell - 0.5f)), z1 = Mathf.Min(nz - 1, Mathf.FloorToInt((maxz - s.Oz) / Cell - 0.5f));
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                {
                    float qx = s.Ox + (x + 0.5f) * Cell, qz = s.Oz + (z + 0.5f) * Cell;
                    float l1 = ((bz - cz) * (qx - cx) + (cx - bx) * (qz - cz)) / den;
                    float l2 = ((cz - az) * (qx - cx) + (ax - cx) * (qz - cz)) / den;
                    float l3 = 1f - l1 - l2;
                    if (l1 < -1e-4f || l2 < -1e-4f || l3 < -1e-4f) continue;
                    int i = z * nx + x;
                    float y = l1 * ay + l2 * by + l3 * cy;
                    if (y <= top[i]) continue;
                    top[i] = y;
                    float u = l1 * tu[ia] + l2 * tu[ib] + l3 * tu[ic], v = l1 * tv[ia] + l2 * tv[ib] + l3 * tv[ic];
                    int px = Mathf.Clamp((int)Mathf.Floor(u * 8f), 0, 7), py = Mathf.Clamp((int)Mathf.Floor(v * 8f), 0, 7);
                    pal[i] = (byte)(py * 8 + px);
                    uvAt[i].x = u; uvAt[i].y = v;
                }
        }
        bool any = false;
        var counts = new int[64];
        for (int i = 0; i < top.Length; i++) { if (top[i] < -1e8f) top[i] = float.NaN; else { any = true; counts[pal[i]]++; } }
        s.MeshY = any ? top : null;
        int common = 0;
        for (int c = 1; c < 64; c++) if (counts[c] > counts[common]) common = c;
        var cu = new UV2(((common & 7) + 0.5f) / 8f, ((common >> 3) + 0.5f) / 8f);
        for (int i = 0; i < top.Length; i++) if (pal[i] == 255) uvAt[i] = cu;
        s.GroundUv = uvAt;
        var check = Signature(mesh);
        s.MeshId = check.id; s.UvHash = check.hash;
    }

    static (int id, int hash) Signature(Mesh mesh)
    {
        var uv = mesh.uv;
        int h = mesh.vertexCount;
        if (uv != null)
            for (int i = 0; i < uv.Length; i++) { var u = uv[i]; h = h * 31 + ((int)(u.x * 8f) << 3 | (int)(u.y * 8f)); }
        return (mesh.GetInstanceID(), h);
    }

    // Whether the island's ground mesh was swapped or repainted since its colours were read.
    static void CheckMesh(Isle s)
    {
        if (s.Pal == null) return;
        var mf = s.G.groundMeshFilter;
        var mesh = mf != null ? mf.sharedMesh : null;
        if (mesh == null || !mesh.isReadable) return;
        var check = Signature(mesh);
        if (check.id == s.MeshId && check.hash == s.UvHash) return;
        s.Pal = null;
        s.Row = 0;
        s.Urgent = true;
    }

    // The island's palette as it is now (Dice Seasons recolours it through the renderer, so it is read from there),
    // in linear colour.
    static void ReadPalette(Isle s)
    {
        var mf = s.G.groundMeshFilter;
        var r = mf != null ? mf.GetComponent<MeshRenderer>() : null;
        if (r == null) return;
        // The puddles drawn in the ground's own material (see MakeLook): the same palette, darkened as wet ground is.
        s.PaperBlock ??= new MaterialPropertyBlock();
        r.GetPropertyBlock(s.PaperBlock);
        // The paper shader blends the ground's colour toward _ColorTint by its alpha (a tint of white turns it white):
        // wet ground is the same colour darker, i.e. blended toward black, on top of whatever tint the game has on it.
        var tintNow = s.PaperBlock.isEmpty ? new Color(0f, 0f, 0f, 0f) : s.PaperBlock.GetColor(TintId);
        float aNow = Mathf.Clamp01(tintNow.a), aWet = 1f - WetEdge * (1f - aNow);
        float keep = aWet > 1e-4f ? WetEdge * aNow / aWet : 0f;
        s.PaperBlock.SetColor(TintId, new Color(tintNow.r * keep, tintNow.g * keep, tintNow.b * keep, aWet));
        if (s.PaperMat == null || s.PaperMat.Pointer != r.sharedMaterial.Pointer) { s.PaperMat = r.sharedMaterial; _papersDirty = true; }
        _blocksDirty = true;
        _block ??= new MaterialPropertyBlock();
        r.GetPropertyBlock(_block);
        Texture tex = _block.GetTexture(PaletteId);
        var mat = r.sharedMaterial;
        if (tex == null && mat != null && mat.HasProperty(PaletteId)) tex = mat.GetTexture(PaletteId);
        if (tex == null) return;
        var t2 = tex.TryCast<Texture2D>();
        Texture2D read = t2 != null && t2.isReadable ? t2 : null, copy = null;
        if (read == null)
        {
            // The game's own palette never changes: read back from the graphics card once.
            if (s.HasColours && s.PaletteTex == tex.GetInstanceID()) return;
            int w = tex.width, h = tex.height;
            var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            var before = RenderTexture.active;
            Graphics.Blit(tex, rt);
            RenderTexture.active = rt;
            copy = new Texture2D(w, h, TextureFormat.RGBA32, false, false);
            copy.ReadPixels(new Rect(0, 0, w, h), 0, 0);
            copy.Apply(false);
            RenderTexture.active = before;
            RenderTexture.ReleaseTemporary(rt);
            read = copy;
        }
        bool changed = !s.HasColours;
        for (int c = 0; c < 64; c++)
        {
            var px = read.GetPixelBilinear(((c & 7) + 0.5f) / 8f, ((c >> 3) + 0.5f) / 8f);
            var lin = new Color(Mathf.Pow(px.r, 2.2f), Mathf.Pow(px.g, 2.2f), Mathf.Pow(px.b, 2.2f), 1f);
            var old = s.Colours[c];
            if (Mathf.Abs(old.r - lin.r) + Mathf.Abs(old.g - lin.g) + Mathf.Abs(old.b - lin.b) > 0.004f) changed = true;
            s.Colours[c] = lin;
        }
        if (copy != null) Object.Destroy(copy);
        s.PaletteTex = tex.GetInstanceID();
        s.HasColours = true;
        if (changed) _tintDirty = true;
    }

    // The colour strip the puddles are drawn with: for each island and palette cell, wet ground at the shallow edge
    // (darker, as soaked soil is), the ground ever darker and the water's own dark tint toward the deep middle.
    static void BuildTint()
    {
        _tintDirty = false;
        int width = Mathf.Max(1, Isles.Count) * PalW;
        if (_tint == null || _tint.width != width)
        {
            if (_tint != null) Object.Destroy(_tint);
            _tint = new Texture2D(width, Rows, TextureFormat.RGBA32, false, true) { name = "dice-weather-puddle-colour", wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            _tint.hideFlags = HideFlags.HideAndDontSave;
            if (_poolMat != null) _poolMat.SetTexture("_BaseColorMap", _tint);
        }
        var px = new Color[width * Rows];
        var mud = new Color(0.075f, 0.062f, 0.05f);
        foreach (var s in Isles)
        {
            // The unknown cell: the island's commonest ground colour, or mud.
            var common = mud;
            if (s.HasColours && s.Pal != null)
            {
                var counts = new int[64];
                foreach (var b in s.Pal) if (b < 64) counts[b]++;
                int best = -1;
                for (int c = 0; c < 64; c++) if (counts[c] > 0 && (best < 0 || counts[c] > counts[best])) best = c;
                if (best >= 0) common = Shown(s, best);
            }
            for (int c = 0; c < PalW; c++)
            {
                var g = c < 64 && s.HasColours ? Shown(s, c) : common;
                var edge = new Color(g.r * WetEdge, g.g * WetEdge, g.b * WetEdge);
                var deep = new Color(g.r * WetDeep + 0.008f, g.g * WetDeep + 0.011f, g.b * WetDeep + 0.015f);
                for (int k = 0; k < Rows; k++)
                {
                    float f = k / (Rows - 1f);
                    f = f * f * (3f - 2f * f);
                    px[k * width + s.Slot * PalW + c] = new Color(edge.r + (deep.r - edge.r) * f, edge.g + (deep.g - edge.g) * f, edge.b + (deep.b - edge.b) * f, 1f);
                }
            }
        }
        _tint.SetPixels(px);
        _tint.Apply(false);
    }

    // For the plain lit puddles only (PaperBody off): a guess at the colour the ground shows for a palette cell, half
    // its own and half the one under it in the palette. The game's paper shader does more than look its cell up (on a
    // Viking island this guess matches, on a green one it does not), which is why the puddles are normally drawn in
    // the ground's own material.
    static Color Shown(Isle s, int c)
    {
        var a = s.Colours[c];
        if (RowMix <= 0f) return a;
        var b = s.Colours[(((c >> 3) + 7) & 7) * 8 + (c & 7)];
        return new Color(a.r + (b.r - a.r) * RowMix, a.g + (b.g - a.g) * RowMix, a.b + (b.b - a.b) * RowMix, 1f);
    }

    public static float WetEdge = 0.5f, WetDeep = 0.28f, RowMix = 0.5f;
    public static void Retint() { _tintDirty = true; foreach (var s in Isles) s.NextPalette = 0f; }

    public static float SkyCover = 1f, SkyBoost = 1.6f, DeepDark = 0.5f, Glint = 1.2f;

    // How much sun the tile under a puddle piece gets.
    static float SunAt(int p)
    {
        for (int k = 0; k < Isles.Count && k < PoolFrom.Count; k++)
        {
            if (p < PoolFrom[k] || p >= PoolFrom[k] + PoolCount[k]) continue;
            var s = Isles[k];
            if (s.SunLit == null) return 1f;
            int x = (int)(PV[p * Slots].x - s.Ox), z = (int)(PV[p * Slots].z - s.Oz), tx = s.Nx / 5;
            if (x < 0 || z < 0 || x >= tx || z >= s.Nz / 5) return 1f;
            return s.SunLit[z * tx + x];
        }
        return 1f;
    }
    public static bool PaperBody = true;
    public static void Rebuild() => DropLook();
    static readonly float[] CosT = MakeCos(), NoiseT = MakeNoise();
    const int CosN = 4096, NoiseN = 256;

    static float[] MakeCos()
    {
        var t = new float[CosN];
        for (int i = 0; i < CosN; i++) t[i] = Mathf.Cos(i * (2f * Mathf.PI / CosN));
        return t;
    }

    static float[] MakeNoise()
    {
        var t = new float[NoiseN * NoiseN];
        for (int z = 0; z < NoiseN; z++)
            for (int x = 0; x < NoiseN; x++) t[z * NoiseN + x] = Noise.Perlin(x / 8f + 0.37f, z / 8f + 0.61f);
        return t;
    }

    static float Cos(float a) => CosT[(int)(a * (CosN / (2f * Mathf.PI))) & (CosN - 1)];

    // The noise from a table (eight samples to a unit, repeating every 32), smoothly between samples.
    static float Smooth(float x, float z)
    {
        x *= 8f; z *= 8f;
        int ix = (int)Mathf.Floor(x), iz = (int)Mathf.Floor(z);
        float fx = x - ix, fz = z - iz;
        int x0 = ix & (NoiseN - 1), z0 = iz & (NoiseN - 1), x1 = (x0 + 1) & (NoiseN - 1), z1 = (z0 + 1) & (NoiseN - 1);
        float a = NoiseT[z0 * NoiseN + x0], b = NoiseT[z0 * NoiseN + x1], c = NoiseT[z1 * NoiseN + x0], d = NoiseT[z1 * NoiseN + x1];
        float ab = a + (b - a) * fx, cd = c + (d - c) * fx;
        return ab + (cd - ab) * fz;
    }

    // Some 45 times a second (and for new pieces at once): the puddles' surface ruffled by the wind, the ripples
    // running downwind so the sun's and the lamps' glints move with them; and the sky in them.
    static void Ripple(float t, bool now = false)
    {
        if (_poolGo == null || _poolUsed == 0) return;
        if (!now && t < _nextRipple) return;
        _nextRipple = t + 1f / 45f;
        var w = Wind.Sample(View.Focus, out float gust);
        float str = w.magnitude;
        var d = str > 1e-4f ? w / str : Wind.Dir;
        float d1x = d.x, d1z = d.z;
        float d2x = d.x * 0.9f - d.z * 0.44f, d2z = d.z * 0.9f + d.x * 0.44f;
        float d3x = d.x * 0.87f + d.z * 0.5f, d3z = d.z * 0.87f - d.x * 0.5f;
        float amp = Mathf.Clamp(0.02f + str * 0.12f * (1f + gust), 0.02f, 0.35f) + Storm.Raining * 0.08f;
        float s1 = t * 5f, s2 = t * 7f, s3 = t * 9.5f;
        for (int p = 0; p < _poolUsed; p++)
        {
            int b = p * Slots, n = PolyN[p];
            for (int i = b; i < b + n; i++)
            {
                float x = PV[i].x, z = PV[i].z;
                float c1 = Cos((x * d1x + z * d1z) * 9f - s1) * amp, c2 = Cos((x * d2x + z * d2z) * 15f - s2) * amp * 0.6f, c3 = Cos((x * d3x + z * d3z) * 23f - s3) * amp * 0.35f;
                float gx = d1x * c1 + d2x * c2 + d3x * c3, gz = d1z * c1 + d2z * c2 + d3z * c3;
                float inv = 1f / Mathf.Sqrt(1f + gx * gx + gz * gz);
                PN[i].x = -gx * inv; PN[i].y = inv; PN[i].z = -gz * inv;
            }
            for (int i = b + n; i < b + Slots; i++) PN[i] = PN[b + n - 1];
        }
        Mirror(t, w);
        if (now) return;
        int nv = _poolUsed * Slots;
        Put(PN, _pn, nv);
        _poolMesh.SetNormals(_pn, 0, nv, Quiet);
        Put(SC, _sc, nv);
        _skyMesh.SetColors(_sc, 0, nv, Quiet);
    }

    // The sky in the puddles: more of it the flatter they are seen (as water does), clouds drifting across it with the
    // wind, its colour by the hour and the weather; at the shallow edge it thins and the bottom shows through.
    public static Color NightSky = new(0.07f, 0.11f, 0.2f), NightCloud = new(0.1f, 0.12f, 0.16f);

    static void Mirror(float t, Vector3 wind)
    {
        var cam = View.Cam;
        if (cam == null) return;
        var eye = (Vector3)cam.transform.position;
        float night = Day.NightLevel, cloud = Sky.CloudLevel, storm = Sky.StormLevel;
        var toSun = Tube.Light.ToSun;
        var sunC = Tube.Light.SunColour;
        float low = (1f - Mathf.Clamp01(toSun.y / 0.45f)) * (1f - night);
        var blue = Color.Lerp(new Color(0.3f, 0.52f, 0.86f), new Color(0.46f, 0.49f, 0.53f), cloud);
        blue = Color.Lerp(blue, blue * 0.55f + sunC * 0.4f, low * 0.7f);
        var puff = Color.Lerp(new Color(0.78f, 0.84f, 0.93f), new Color(0.6f, 0.62f, 0.65f), storm);
        puff = Color.Lerp(puff, puff * 0.6f + sunC * 0.5f, low);
        float lit = Mathf.Lerp(1f, 0.07f, night) * (1f - 0.45f * storm);
        blue *= lit; puff *= lit;
        if (night > 0.5f) { blue = Color.Lerp(blue, NightSky, (night - 0.5f) * 2f); puff = Color.Lerp(puff, NightCloud, (night - 0.5f) * 2f); }
        // Water mirrors little of the sky seen from above and much of it seen flat (Fresnel); a little more than true,
        // so the sky reads in it. At night a faint moonlit sheen, so puddles are not black holes in the ground.
        float cover = SkyCover, moon = night * 0.08f;
        // How much of the sky is cloud: a few puffs on a clear day, most of it under a storm.
        float covered = Mathf.Clamp01(0.08f + 0.85f * cloud);
        float edge0 = 1f - covered, ox = -wind.x * t * 0.6f, oz = -wind.z * t * 0.6f;
        float br = blue.r, bg = blue.g, bb = blue.b, pr = puff.r, pg = puff.g, pb = puff.b;
        float ex = eye.x, ey = eye.y, ez = eye.z;
        // The sun glinting off the ripples where it reaches (see Shade): its colour, not through cloud, not at night.
        float sunOut = Mathf.Clamp01(toSun.y / 0.06f) * (1f - night) * (1f - Mathf.Clamp01(cloud * 1.3f)) * (1f - storm) * Glint;
        float lx = toSun.x, ly = toSun.y, lz = toSun.z, gr = sunC.r * sunOut, gg = sunC.g * sunOut, gb = sunC.b * sunOut;
        for (int p = 0; p < _poolUsed; p++)
        {
            int b = p * Slots, n = PolyN[p];
            float sun = sunOut > 0f ? SunAt(p) : 0f;
            for (int i = b; i < b + n; i++)
            {
                float px = PV[i].x, py = PV[i].y, pz = PV[i].z, nx = PN[i].x, ny = PN[i].y, nz = PN[i].z;
                float vx = px - ex, vy = py - ey, vz = pz - ez;
                float il = 1f / Mathf.Sqrt(vx * vx + vy * vy + vz * vz);
                vx *= il; vy *= il; vz *= il;
                float dn = vx * nx + vy * ny + vz * nz;
                float g = 1f - Mathf.Clamp01(-dn), g2 = g * g;
                float f = Mathf.Min(1f, (0.04f + 0.96f * g2 * g2 * g) * SkyBoost);
                // Where the mirrored ray meets the clouds' height (about 8 above), a pattern drifting with the wind.
                float rx = vx - 2f * dn * nx, ry = Mathf.Max(0.15f, vy - 2f * dn * ny), rz = vz - 2f * dn * nz;
                float cx = (px + rx / ry * 8f + ox) * 0.09f, cz = (pz + rz / ry * 8f + oz) * 0.09f;
                float k = Smooth(cx + 11.3f, cz + 47.9f) * 0.7f + Smooth(cx * 2.7f + 3.3f, cz * 2.7f + 8.1f) * 0.3f;
                float m = Mathf.Clamp01((k - edge0) / 0.22f);
                m = m * m * (3f - 2f * m);
                float depth = Mathf.Clamp01(PDep[i] * 4f);
                // How much sky (w), and over the ground's own colour how much darker the deeper (dark): drawn as
                // under * (1 - w) * (1 - dark) + sky * w (the layer's alpha is squared by its shader).
                float w = Mathf.Clamp01((f + moon) * (0.45f + 0.55f * depth) * cover);
                float dark = PaperBody ? DeepDark * Mathf.SmoothStep(0f, 1f, PDep[i]) : 0f;
                float a2 = 1f - (1f - w) * (1f - dark), a = Mathf.Sqrt(a2);
                float glint = 0f;
                if (sun > 0.01f && PaperBody)
                {
                    float rd = (vx - 2f * dn * nx) * lx + (vy - 2f * dn * ny) * ly + (vz - 2f * dn * nz) * lz;
                    if (rd > 0.95f) { float q = (rd - 0.95f) / 0.05f; q *= q; glint = q * q * sun * (0.4f + 0.6f * depth); }
                }
                if (glint > 0.001f && a < 0.25f) a = 0.25f;
                float sk = a > 1e-4f ? w / a : 0f, gk = a > 1e-4f ? glint / a : 0f;
                SC[i].r = (br + (pr - br) * m) * sk + gr * gk; SC[i].g = (bg + (pg - bg) * m) * sk + gg * gk; SC[i].b = (bb + (pb - bb) * m) * sk + gb * gk; SC[i].a = a;
            }
            for (int i = b + n; i < b + Slots; i++) SC[i] = SC[b + n - 1];
        }
    }

    static void Hide()
    {
        Reflect(false);
        if (_filmGo != null && _filmGo.activeSelf) _filmGo.SetActive(false);
        if (_poolGo != null && _poolGo.activeSelf) _poolGo.SetActive(false);
        if (_skyGo != null && _skyGo.activeSelf) _skyGo.SetActive(false);
        _filmUsed = _poolUsed = 0;
        FilmPolys = PoolPolys = 0;
    }

    public static void Restyle() { if (_poolMat != null) _poolMat.SetFloat("_Smoothness", Gloss); }

    // Screen-space reflections, so puddles mirror the houses, trees and lights round them (test: wet's fourth number).
    public static bool Reflections;
    static GameObject _ssrGo;
    static bool _ssrOn;

    public static void Reflect(bool on)
    {
        if (on == _ssrOn) return;
        if (on)
        {
            if (!CameraBits.Want(UnityEngine.Rendering.HighDefinition.FrameSettingsField.SSR, true)) return;
            if (_ssrGo == null)
            {
                _ssrGo = new GameObject("dice-weather-puddle-reflections");
                Object.DontDestroyOnLoad(_ssrGo);
                var vol = _ssrGo.AddComponent<Volume>();
                var profile = ScriptableObject.CreateInstance(Il2CppInterop.Runtime.Il2CppType.Of<VolumeProfile>()).Cast<VolumeProfile>();
                profile.name = "dice-weather-puddle-reflections";
                var ssr = profile.Add(Il2CppInterop.Runtime.Il2CppType.Of<UnityEngine.Rendering.HighDefinition.ScreenSpaceReflection>(), false).Cast<UnityEngine.Rendering.HighDefinition.ScreenSpaceReflection>();
                ssr.enabled.overrideState = true; ssr.enabled.value = true;
                ssr.m_MinSmoothness.overrideState = true; ssr.m_MinSmoothness.value = 0.86f;
                ssr.m_SmoothnessFadeStart.overrideState = true; ssr.m_SmoothnessFadeStart.value = 0.9f;
                ssr.reflectSky.overrideState = true; ssr.reflectSky.value = true;
                ssr.depthBufferThickness.overrideState = true; ssr.depthBufferThickness.value = 0.06f;
                vol.isGlobal = true;
                vol.priority = 63f;
                vol.sharedProfile = profile;
            }
            _ssrGo.SetActive(true);
        }
        else
        {
            CameraBits.Want(UnityEngine.Rendering.HighDefinition.FrameSettingsField.SSR, false);
            if (_ssrGo != null) _ssrGo.SetActive(false);
        }
        _ssrOn = on;
    }

    public static void Clear()
    {
        DropLook();
        Isles.Clear();
        _total = 0f;
    }

    // Takes down what the water is drawn with (made again when next drawn), keeping the water itself.
    static void DropLook()
    {
        if (_filmGo != null) Object.Destroy(_filmGo);
        if (_poolGo != null) Object.Destroy(_poolGo);
        if (_skyGo != null) Object.Destroy(_skyGo);
        if (_skyMesh != null) Object.Destroy(_skyMesh);
        if (_wetMat != null) Object.Destroy(_wetMat);
        _skyGo = null; _skyMesh = null; _wetMat = null;
        if (_filmMesh != null) Object.Destroy(_filmMesh);
        if (_poolMesh != null) Object.Destroy(_poolMesh);
        if (_poolMat != null) Object.Destroy(_poolMat);
        if (_tint != null) Object.Destroy(_tint);
        _filmGo = _poolGo = null; _filmMesh = _poolMesh = null; _poolMat = null; _tint = null;
        _paperSubs = 0; _papersDirty = _blocksDirty = true;
        _tintDirty = true;
        Reflect(false);
        _filmUsed = _poolUsed = 0;
        _filmSent = _poolSent = _skySent = 0;
    }

    // Test: pour this much water (depth) onto the ground round the view.
    public static void Soak(float depth)
    {
        Sync(Time.time);
        var f = View.Focus;
        foreach (var s in Isles)
            for (int z = 0; z < s.Nz; z++)
                for (int x = 0; x < s.Nx; x++)
                {
                    int i = z * s.Nx + x;
                    if (s.Kind[i] != 0) continue;
                    float dx = s.Ox + (x + 0.5f) * Cell - f.x, dz = s.Oz + (z + 0.5f) * Cell - f.z;
                    if (dx * dx + dz * dz > 12f * 12f) continue;
                    s.W[i] += depth;
                    Wake(s, i);
                }
    }

    // Test: what the puddles take the ground's colour from on the island under the view, and whether reading the
    // ground again now would find anything different (it should not).
    public static string Colours()
    {
        var s = IsleAt(View.Focus, out int at);
        if (s == null) return "puddle colours: no island under the view";
        var sb = new System.Text.StringBuilder($"puddle colours: island {s.Slot}, palette read {s.HasColours}, cells known {s.Pal != null}, heights from the mesh {s.MeshY != null}");
        if (s.Pal == null) return sb.ToString();
        var oldPal = s.Pal; var oldY = s.MeshY;
        GroundCells(s);
        int dp = 0, dy = 0, sea = 0;
        var counts = new int[256];
        for (int i = 0; i < oldPal.Length; i++)
        {
            if (oldPal[i] != s.Pal[i]) dp++;
            float a = oldY != null ? oldY[i] : float.NaN, b = s.MeshY != null ? s.MeshY[i] : float.NaN;
            if (float.IsNaN(a) != float.IsNaN(b) || (!float.IsNaN(a) && Mathf.Abs(a - b) > 0.001f)) dy++;
            if (s.Kind[i] == 2) sea++;
            if (s.Kind[i] == 0) counts[s.Pal[i]]++;
        }
        int lit = 0, tiles = 0;
        if (s.SunLit != null) foreach (var v in s.SunLit) { if (v < 0.5f) lit++; tiles++; }
        sb.Append($"; tiles in a building's shade {lit}/{tiles}");
        sb.Append($"; a fresh read differs in {dp} cells' colour and {dy} heights; {sea} sea cells; under the view cell {s.Pal[at]}; most of the ground:");
        for (int k = 0; k < 4; k++)
        {
            int best = -1;
            for (int c = 0; c < 256; c++) if (counts[c] > 0 && (best < 0 || counts[c] > counts[best])) best = c;
            if (best < 0) break;
            sb.Append($" cell {best} x{counts[best]} {(best < 64 ? Hex(Shown(s, best)) : "?")}");
            counts[best] = 0;
        }
        return sb.ToString();
    }

    static string Hex(Color c) => $"#{(int)(Mathf.Pow(c.r, 1f / 2.2f) * 255):X2}{(int)(Mathf.Pow(c.g, 1f / 2.2f) * 255):X2}{(int)(Mathf.Pow(c.b, 1f / 2.2f) * 255):X2}";

    public static string Describe()
    {
        int cells = 0, wet = 0, pools = 0;
        foreach (var s in Isles)
        {
            cells += s.Nx * s.Nz;
            if (!s.Any) continue;
            for (int z = s.Z0; z <= s.Z1; z++)
                for (int x = s.X0; x <= s.X1; x++) { int i = z * s.Nx + x; if (s.Damp[i] > 0.04f) wet++; if (s.W[i] > PoolAt) pools++; }
        }
        double f = 1000.0 / System.Diagnostics.Stopwatch.Frequency / System.Math.Max(1, Took[3]);
        string took = $"ms a frame: sim {Took[0] * f:0.00}, mesh {Took[1] * f:0.00}, ripples {Took[2] * f:0.00}";
        System.Array.Clear(Took, 0, 4);
        return took + $"; water {_total:0.000} on {Isles.Count} islands ({cells} cells): {wet} wet, {pools} under puddles; drawn {FilmPolys} film and {PoolPolys} puddle pieces; {Trickles} trickles this step (last at {LastTrickle.x:0.0} {LastTrickle.z:0.0}); drop share {Storm.DropShare:0.000000}";
    }
}

// The game's own trees, grass, crops, flags and sails sway by their shader. Under a storm they bend further (the shader
// has no speed to change, only how far up and how hard the bend reaches; both change smoothly), and the way they lean
// and flutter is turned to the wind blowing at the view, so they go the same way as the rain and Dice Seasons' trees.
internal static class Sway
{
    struct M { public Material Mat; public float Height, Power; public Vector4 Factor; public bool HasH, HasF; }
    static readonly List<M> Mats = new();
    static readonly HashSet<int> Seen = new();
    static float _k, _applied = -1f, _nextScan, _nextTurn;
    static bool _turned;
    static readonly int WindHeight = Shader.PropertyToID("_WindHeight"), WindPower = Shader.PropertyToID("_WindCurvaturePower"), WindFactor = Shader.PropertyToID("_WindFactor");
    public static float HeightCut = 0.45f, PowerCut = 0f;

    public static void Frame(float dt, float t)
    {
        bool on = Plugin.Gusts.Value;
        float want = on ? Mathf.Clamp01(Sky.StormLevel * 1.1f + Sky.RainLevel * 0.25f) : 0f;
        _k = Mathf.MoveTowards(_k, want, dt * 0.15f);
        if (t > _nextScan) { _nextScan = t + 10f; Plugin.Try("sway scan", Scan); }
        if (on && t > _nextTurn) { _nextTurn = t + 0.25f; Turn(t); }
        else if (!on && _turned) Restore();
        if (Mathf.Abs(_k - _applied) < 0.01f) return;
        _applied = _k;
        foreach (var m in Mats)
        {
            if (m.Mat == null || !m.HasH) continue;
            m.Mat.SetFloat(WindHeight, m.Height * (1f - HeightCut * _k));
            m.Mat.SetFloat(WindPower, Mathf.Max(0.5f, m.Power * (1f - PowerCut * _k)));
        }
    }

    // The lean's direction from the wind at the view; its strength from the game's own, more in a gust or a storm.
    static void Turn(float t)
    {
        var w = Wind.Sample(View.Focus, out _);
        float s = w.magnitude;
        if (s < 1e-4f) return;
        var d = w / s;
        float gain = Mathf.Clamp(s / 0.4f, 0.4f, 2.6f);
        foreach (var m in Mats)
        {
            if (m.Mat == null || !m.HasF) continue;
            float size = Mathf.Sqrt(m.Factor.x * m.Factor.x + m.Factor.z * m.Factor.z) * gain;
            m.Mat.SetVector(WindFactor, new Vector4(d.x * size, m.Factor.y, d.z * size, m.Factor.w));
        }
        _turned = true;
    }

    public static string Describe()
    {
        var sb = new System.Text.StringBuilder($"bend {_k:0.00}, {Mats.Count} materials");
        int shown = 0;
        foreach (var m in Mats)
        {
            if (m.Mat == null || shown++ >= 6) continue;
            sb.Append($"; {m.Mat.name} [{m.Mat.shader.name}]");
            if (m.HasF) { var f = m.Mat.GetVector(WindFactor); sb.Append($" factor ({f.x:0.00}, {f.z:0.00})"); }
            var sh = m.Mat.shader;
            for (int i = 0; i < sh.GetPropertyCount(); i++)
            {
                string n = sh.GetPropertyName(i);
                if (n.IndexOf("Wind", System.StringComparison.OrdinalIgnoreCase) >= 0) sb.Append(' ').Append(n);
            }
        }
        return sb.ToString();
    }

    static void Scan()
    {
        foreach (var g in Ground.All)
            foreach (var root in new[] { g.natureParent, g.transform.Find("Buildings") })
            {
                if (root == null) continue;
                foreach (var r in root.GetComponentsInChildren<Renderer>(false))
                {
                    var mat = r != null ? r.sharedMaterial : null;
                    if (mat == null) continue;
                    bool h = mat.HasProperty(WindHeight), f = mat.HasProperty(WindFactor);
                    if (!h && !f || !Seen.Add(mat.GetInstanceID())) continue;
                    Mats.Add(new M
                    {
                        Mat = mat, HasH = h, HasF = f,
                        Height = h ? mat.GetFloat(WindHeight) : 0f,
                        Power = h && mat.HasProperty(WindPower) ? mat.GetFloat(WindPower) : 2f,
                        Factor = f ? mat.GetVector(WindFactor) : default,
                    });
                }
            }
        _applied = -1f;
    }

    public static int Count => Mats.Count;

    public static void Restore()
    {
        foreach (var m in Mats)
        {
            if (m.Mat == null) continue;
            if (m.HasH) { m.Mat.SetFloat(WindHeight, m.Height); m.Mat.SetFloat(WindPower, m.Power); }
            if (m.HasF) m.Mat.SetVector(WindFactor, m.Factor);
        }
        _applied = -1f;
        _k = 0f;
        _turned = false;
    }
}
