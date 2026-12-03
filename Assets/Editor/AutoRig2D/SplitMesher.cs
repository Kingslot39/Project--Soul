using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace AutoRig2D
{
    /// <summary>
    /// Grid mesh split into per-bone regions so parts that merely touch in the image (two legs,
    /// an arm lying against the body) do not drag each other. Each opaque pixel is given to the bone it
    /// can reach most quickly *through the character* (not across transparent gaps). Regions of a
    /// parent/child pair share vertices only around the child's joint, so elbows, knees, shoulders and
    /// hips still bend smoothly while everything else is free to separate.
    /// </summary>
    public static class SplitMesher
    {
        public static AutoRig2DCore.MeshData Generate(AutoRig2DCore.SpriteContext c, Vector2 offset, List<EditBone> bones, RigSettings s)
        {
            int B = bones.Count;
            Rect ob = c.opaqueBounds;
            float cellWanted = Mathf.Max(2f, Mathf.Max(ob.width, ob.height) / Mathf.Max(4f, s.meshDetail));
            const int M = 4;                                         // samples per coarse cell side
            int step = Mathf.Max(1, Mathf.FloorToInt(cellWanted / M)); // sample / fine cell size (px)
            float cell = step * M;
            float th = s.alphaThreshold;

            // ---- 1. label opaque samples with the geodesically nearest bone
            int sw = Mathf.CeilToInt(c.width / (float)step), sh = Mathf.CeilToInt(c.height / (float)step);
            var opaque = new bool[sw * sh];
            for (int y = 0; y < sh; y++)
                for (int x = 0; x < sw; x++)
                    opaque[y * sw + x] = AnyOpaque(c, x * step, y * step, step, th);
            Vector2 SamplePos(int i) => new Vector2((i % sw + 0.5f) * step, (i / sw + 0.5f) * step) + offset;

            var label = Enumerable.Repeat(-1, sw * sh).ToArray();
            var dist = Enumerable.Repeat(float.MaxValue, sw * sh).ToArray();
            var heap = new SimpleHeap();
            for (int b = 0; b < B; b++)
            {
                Vector2 a = bones[b].head, e = bones[b].tail;
                int bestI = -1; float bestD = float.MaxValue; bool seeded = false;
                for (int i = 0; i < opaque.Length; i++)
                {
                    if (!opaque[i]) continue;
                    float d = DistToSegment(SamplePos(i), a, e);
                    if (d < bestD) { bestD = d; bestI = i; }
                    if (d <= step * 0.75f && d < dist[i]) { dist[i] = d; label[i] = b; heap.Push(i, d); seeded = true; }
                }
                if (!seeded && bestI >= 0 && bestD < dist[bestI]) { dist[bestI] = bestD; label[bestI] = b; heap.Push(bestI, bestD); }
            }
            int[] dx = { 1, -1, 0, 0, 1, 1, -1, -1 }, dy = { 0, 0, 1, -1, 1, -1, 1, -1 };
            while (heap.Count > 0)
            {
                heap.Pop(out int u, out float du);
                if (du > dist[u]) continue;
                int ux = u % sw, uy = u / sw;
                for (int k = 0; k < 8; k++)
                {
                    int vx = ux + dx[k], vy = uy + dy[k];
                    if (vx < 0 || vy < 0 || vx >= sw || vy >= sh) continue;
                    int v = vy * sw + vx;
                    if (!opaque[v]) continue;
                    float nd = du + (k < 4 ? step : step * 1.41421f);
                    if (nd < dist[v]) { dist[v] = nd; label[v] = label[u]; heap.Push(v, nd); }
                }
            }
            int NearestBone(Vector2 p)
            {
                int best = 0; float bd = float.MaxValue;
                for (int b = 0; b < B; b++) { float d = DistToSegment(p, bones[b].head, bones[b].tail); if (d < bd) { bd = d; best = b; } }
                return best;
            }
            for (int i = 0; i < label.Length; i++) if (opaque[i] && label[i] < 0) label[i] = NearestBone(SamplePos(i));

            // ---- 2. joint radius of every bone = local thickness at its head
            var jointR = new float[B];
            for (int b = 0; b < B; b++)
                jointR[b] = Mathf.Max(cell * 1.5f, Thickness(c, bones[b].head - offset, th) * 1.35f);

            // ---- 3. coarse cells (M x M samples). Cells holding one bone stay whole; cells on a
            //         boundary between bones are split into sample-sized sub-cells, each owned by one
            //         bone, so a region never carries more than a sliver of its neighbour's pixels.
            int nx = Mathf.CeilToInt(sw / (float)M), ny = Mathf.CeilToInt(sh / (float)M);
            var coarseLabel = new int[nx * ny];      // -1 empty, -2 split, else bone
            for (int gy = 0; gy < ny; gy++)
                for (int gx = 0; gx < nx; gx++)
                {
                    int found = -1; bool multi = false;
                    for (int fy = gy * M; fy < Mathf.Min(sh, (gy + 1) * M); fy++)
                        for (int fx = gx * M; fx < Mathf.Min(sw, (gx + 1) * M); fx++)
                        {
                            int i = fy * sw + fx;
                            if (!opaque[i]) continue;
                            if (found < 0) found = label[i]; else if (label[i] != found) multi = true;
                        }
                    coarseLabel[gy * nx + gx] = found < 0 ? -1 : multi ? -2 : found;
                }

            // ---- 4. nodes = (fine corner, bone); merged across related bones near joints
            int FW = sw + 1;
            var nodeId = new Dictionary<long, int>();
            var parentOf = new List<int>();
            var nodePos = new List<Vector2>();
            var nodeLab = new List<int>();
            Vector2 CornerPos(int fx, int fy) => new Vector2(Mathf.Min(fx * step, c.width), Mathf.Min(fy * step, c.height));
            int Node(int fx, int fy, int lab)
            {
                long key = ((long)(fy * FW + fx) << 16) | (uint)lab;
                if (nodeId.TryGetValue(key, out int id)) return id;
                id = parentOf.Count;
                nodeId[key] = id;
                parentOf.Add(id); nodePos.Add(CornerPos(fx, fy)); nodeLab.Add(lab);
                return id;
            }
            int Free(Vector2 pos, int lab)  // unshared node (cell centre)
            {
                int id = parentOf.Count;
                parentOf.Add(id); nodePos.Add(pos); nodeLab.Add(lab);
                return id;
            }
            int Find(int a) { while (parentOf[a] != a) { parentOf[a] = parentOf[parentOf[a]]; a = parentOf[a]; } return a; }
            void Union(int a, int b) { a = Find(a); b = Find(b); if (a != b) parentOf[b] = a; }

            bool IsSplit(int gx, int gy) => gx >= 0 && gy >= 0 && gx < nx && gy < ny && coarseLabel[gy * nx + gx] == -2;

            // Polygons (node lists, counter-clockwise) to triangulate.
            var quads = new List<int[]>();     // 4 nodes -> 2 triangles
            var fans = new List<(int centre, List<int> ring)>();
            for (int gy = 0; gy < ny; gy++)
                for (int gx = 0; gx < nx; gx++)
                {
                    int cl = coarseLabel[gy * nx + gx];
                    if (cl == -1) continue;
                    int fx0 = gx * M, fy0 = gy * M, fx1 = Mathf.Min(sw, (gx + 1) * M), fy1 = Mathf.Min(sh, (gy + 1) * M);
                    if (cl == -2)
                    {
                        for (int fy = fy0; fy < fy1; fy++)
                            for (int fx = fx0; fx < fx1; fx++)
                            {
                                int i = fy * sw + fx;
                                if (!opaque[i]) continue;
                                int lab = label[i];
                                quads.Add(new[] { Node(fx, fy, lab), Node(fx + 1, fy, lab), Node(fx + 1, fy + 1, lab), Node(fx, fy + 1, lab) });
                            }
                        continue;
                    }
                    // Whole cell. If a neighbour is split, walk that edge through every fine corner so the
                    // finer neighbour shares vertices with us (no T-junction cracks).
                    bool sB = IsSplit(gx, gy - 1), sR = IsSplit(gx + 1, gy), sT = IsSplit(gx, gy + 1), sL = IsSplit(gx - 1, gy);
                    if (!(sB || sR || sT || sL))
                    {
                        quads.Add(new[] { Node(fx0, fy0, cl), Node(fx1, fy0, cl), Node(fx1, fy1, cl), Node(fx0, fy1, cl) });
                        continue;
                    }
                    var ring = new List<int>();
                    for (int fx = fx0; fx < fx1; fx += sB ? 1 : fx1 - fx0) ring.Add(Node(fx, fy0, cl));
                    for (int fy = fy0; fy < fy1; fy += sR ? 1 : fy1 - fy0) ring.Add(Node(fx1, fy, cl));
                    for (int fx = fx1; fx > fx0; fx -= sT ? 1 : fx1 - fx0) ring.Add(Node(fx, fy1, cl));
                    for (int fy = fy1; fy > fy0; fy -= sL ? 1 : fy1 - fy0) ring.Add(Node(fx0, fy, cl));
                    int centre = Free((CornerPos(fx0, fy0) + CornerPos(fx1, fy1)) * 0.5f, cl);
                    fans.Add((centre, ring));
                }

            // Joints: merge (corner, a) with (corner, b) for related bones close to the joint.
            var cornerLabels = new Dictionary<int, List<int>>();
            foreach (var kv in nodeId)
            {
                int corner = (int)(kv.Key >> 16), lab = (int)(kv.Key & 0xffff);
                if (!cornerLabels.TryGetValue(corner, out var l)) cornerLabels[corner] = l = new List<int>();
                l.Add(lab);
            }
            foreach (var kv in cornerLabels)
            {
                var labs = kv.Value;
                if (labs.Count < 2) continue;
                int fx = kv.Key % FW, fy = kv.Key / FW;
                Vector2 p = CornerPos(fx, fy) + offset;
                for (int i = 0; i < labs.Count; i++)
                    for (int j = i + 1; j < labs.Count; j++)
                    {
                        int a = labs[i], b = labs[j];
                        int child = bones[a].parent == b ? a : bones[b].parent == a ? b : -1;
                        bool join;
                        if (child >= 0)
                            join = Vector2.Distance(p, bones[child].head) <= jointR[child];          // elbow, knee, shoulder...
                        else if (bones[a].parent == bones[b].parent)
                            // Siblings (e.g. spine and thighs under the hips): stitch only around their joints,
                            // so the waist stays whole while the legs below remain separate.
                            join = Vector2.Distance(p, bones[a].head) <= jointR[a] || Vector2.Distance(p, bones[b].head) <= jointR[b];
                        else join = false;
                        if (join) Union(Node(fx, fy, a), Node(fx, fy, b));
                    }
            }

            // ---- 5. compact vertices, triangles, outline
            var rootToVert = new Dictionary<int, int>();
            var verts = new List<Vector2>();
            var masks = new List<ulong>();
            int V(int node)
            {
                int r = Find(node);
                if (!rootToVert.TryGetValue(r, out int v)) { v = verts.Count; rootToVert[r] = v; verts.Add(nodePos[r]); masks.Add(0); }
                int lab = nodeLab[node];
                if (lab < 64) masks[v] |= 1UL << lab;
                return v;
            }
            var idx = new List<int>();
            foreach (var q in quads)
            {
                int a = V(q[0]), b = V(q[1]), cc = V(q[2]), d = V(q[3]);
                idx.AddRange(new[] { a, d, cc, a, cc, b });
            }
            foreach (var (centre, ring) in fans)
            {
                int ce = V(centre);
                for (int k = 0; k < ring.Count; k++)
                    idx.AddRange(new[] { ce, V(ring[(k + 1) % ring.Count]), V(ring[k]) });
            }

            // Outline = edges used by exactly one triangle.
            var edgeCount = new Dictionary<long, int>();
            for (int t = 0; t + 2 < idx.Count; t += 3)
                for (int k = 0; k < 3; k++)
                {
                    int a = idx[t + k], b = idx[t + (k + 1) % 3];
                    long key = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
                    edgeCount[key] = edgeCount.TryGetValue(key, out int n0) ? n0 + 1 : 1;
                }
            var edges = edgeCount.Where(kv => kv.Value == 1).Select(kv => new Vector2Int((int)(kv.Key >> 32), (int)(kv.Key & 0xffffffff))).ToArray();

            return new AutoRig2DCore.MeshData { vertices = verts.ToArray(), indices = idx.ToArray(), edges = edges, regionMask = B <= 64 ? masks.ToArray() : null };
        }

        static bool AnyOpaque(AutoRig2DCore.SpriteContext c, int x0, int y0, int size, float th, int x1 = -1, int y1 = -1)
        {
            if (x1 < 0) x1 = Mathf.Min(c.width, x0 + size);
            if (y1 < 0) y1 = Mathf.Min(c.height, y0 + size);
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                    if (c.alpha[y * c.width + x] > th) return true;
            return false;
        }

        /// <summary>Distance from p to the nearest transparent pixel (16 rays), i.e. the local half-thickness.</summary>
        static float Thickness(AutoRig2DCore.SpriteContext c, Vector2 p, float th)
        {
            float best = float.MaxValue;
            for (int k = 0; k < 16; k++)
            {
                float a = k * Mathf.PI / 8f;
                Vector2 d = new Vector2(Mathf.Cos(a), Mathf.Sin(a));
                float r = 0;
                for (; r < 2000; r += 1f)
                {
                    int x = Mathf.RoundToInt(p.x + d.x * r), y = Mathf.RoundToInt(p.y + d.y * r);
                    if (x < 0 || y < 0 || x >= c.width || y >= c.height || c.alpha[y * c.width + x] <= th) break;
                }
                best = Mathf.Min(best, r);
            }
            return best == float.MaxValue ? 0 : best;
        }

        static float DistToSegment(Vector2 p, Vector2 a, Vector2 b)
        {
            Vector2 ab = b - a;
            float t = ab.sqrMagnitude < 1e-6f ? 0f : Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude);
            return Vector2.Distance(p, a + ab * t);
        }

        class SimpleHeap
        {
            readonly List<(int id, float key)> h = new List<(int, float)>();
            public int Count => h.Count;
            public void Push(int id, float key)
            {
                h.Add((id, key));
                int i = h.Count - 1;
                while (i > 0) { int p = (i - 1) / 2; if (h[p].key <= h[i].key) break; (h[p], h[i]) = (h[i], h[p]); i = p; }
            }
            public void Pop(out int id, out float key)
            {
                (id, key) = h[0];
                h[0] = h[h.Count - 1]; h.RemoveAt(h.Count - 1);
                int i = 0;
                while (true)
                {
                    int l = 2 * i + 1, r = l + 1, m = i;
                    if (l < h.Count && h[l].key < h[m].key) m = l;
                    if (r < h.Count && h[r].key < h[m].key) m = r;
                    if (m == i) break;
                    (h[m], h[i]) = (h[i], h[m]); i = m;
                }
            }
        }
    }
}
