using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.U2D.Animation;
using UnityEditor.U2D.Sprites;
using UnityEngine;
using UnityEngine.U2D;

namespace AutoRig2D
{
    /// <summary>Humanoid joint ids. "L"/"R" are the character's own sides (character facing the camera: L = right side of the image).</summary>
    public enum Joint
    {
        Pelvis, Chest, Neck, HeadTop,
        LShoulder, LElbow, LWrist, LHand,
        RShoulder, RElbow, RWrist, RHand,
        LHip, LKnee, LAnkle, LToe,
        RHip, RKnee, RAnkle, RToe,
    }

    public struct BoneDef
    {
        public string name;
        public int from;    // joint index, or -1 for "Hips" (computed)
        public int to;
        public int parent;  // bone index
        public Color32 color;

        public BoneDef(string name, int from, int to, int parent, Color32 color)
        {
            this.name = name; this.from = from; this.to = to; this.parent = parent; this.color = color;
        }
    }

    public class RigSettings
    {
        public float meshDetail = 60f;      // cells along the longer side of the opaque area
        public bool splitByBones = true;    // separate mesh regions per bone, joined only at joints (stops touching parts sticking)
        public float alphaThreshold = 0.1f; // pixels above this alpha belong to the character
        public float weightFalloff = 3f;    // higher = stiffer, sharper joints
        public bool keepExistingMesh = false;
        public bool includeHandsFeet = true;
        public bool rigidLayers = false;    // PSB: bind each layer to a single bone (cut-out style)
    }

    public static class AutoRig2DCore
    {
        public const int HipsBone = 0;
        public const int JointCount = 20;

        static readonly Color32 cSpine = new Color32(255, 200, 0, 255);
        static readonly Color32 cHead = new Color32(0, 220, 255, 255);
        static readonly Color32 cLArm = new Color32(90, 255, 60, 255);
        static readonly Color32 cRArm = new Color32(255, 70, 220, 255);
        static readonly Color32 cLLeg = new Color32(160, 90, 255, 255);
        static readonly Color32 cRLeg = new Color32(40, 140, 255, 255);

        /// <summary>Bone list. Bone 0 "Hips" is the root: a short bone from Pelvis pointing down.</summary>
        public static List<BoneDef> GetBones(bool includeHandsFeet)
        {
            var b = new List<BoneDef>
            {
                new BoneDef("Hips", -1, (int)Joint.Pelvis, -1, cSpine),                       // 0
                new BoneDef("Spine", (int)Joint.Pelvis, (int)Joint.Chest, 0, cSpine),        // 1
                new BoneDef("Chest", (int)Joint.Chest, (int)Joint.Neck, 1, cSpine),          // 2
                new BoneDef("Head", (int)Joint.Neck, (int)Joint.HeadTop, 2, cHead),          // 3
            };
            void Limb(string side, Joint a, Joint b2, Joint c, Joint d, int parent, Color32 col, string n1, string n2, string n3)
            {
                int i1 = b.Count;
                b.Add(new BoneDef($"{side}_{n1}", (int)a, (int)b2, parent, col));
                b.Add(new BoneDef($"{side}_{n2}", (int)b2, (int)c, i1, col));
                if (includeHandsFeet) b.Add(new BoneDef($"{side}_{n3}", (int)c, (int)d, i1 + 1, col));
            }
            Limb("L", Joint.LShoulder, Joint.LElbow, Joint.LWrist, Joint.LHand, 2, cLArm, "UpperArm", "ForeArm", "Hand");
            Limb("R", Joint.RShoulder, Joint.RElbow, Joint.RWrist, Joint.RHand, 2, cRArm, "UpperArm", "ForeArm", "Hand");
            Limb("L", Joint.LHip, Joint.LKnee, Joint.LAnkle, Joint.LToe, 0, cLLeg, "Thigh", "Shin", "Foot");
            Limb("R", Joint.RHip, Joint.RKnee, Joint.RAnkle, Joint.RToe, 0, cRLeg, "Thigh", "Shin", "Foot");
            return b;
        }

        public static Vector2 HipsStart(Vector2[] j)
        {
            // Root sits slightly below the pelvis, between the hips.
            Vector2 hipMid = (j[(int)Joint.LHip] + j[(int)Joint.RHip]) * 0.5f;
            Vector2 down = j[(int)Joint.Pelvis] - j[(int)Joint.Chest];
            float len = Mathf.Max(2f, down.magnitude * 0.25f);
            Vector2 p = new Vector2(j[(int)Joint.Pelvis].x, Mathf.Min(hipMid.y, j[(int)Joint.Pelvis].y));
            return p + (down.sqrMagnitude > 0 ? down.normalized : Vector2.down) * len;
        }

        public static void BoneSegment(BoneDef b, Vector2[] joints, out Vector2 s, out Vector2 e)
        {
            s = b.from < 0 ? HipsStart(joints) : joints[b.from];
            e = joints[b.to];
        }

        // ------------------------------------------------------------------ texture / sprite data

        /// <summary>Alpha map of a sprite rect or of the whole PSB canvas (row-major from bottom).</summary>
        public class SpriteContext
        {
            public int width, height;
            public float[] alpha;
            public Rect opaqueBounds;
            public int scale = 1;   // 1 map pixel = scale source pixels (canvas maps are downsampled)

            public void ComputeBounds(float th)
            {
                int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < width; x++)
                        if (alpha[y * width + x] > th)
                        {
                            if (x < minX) minX = x; if (x > maxX) maxX = x;
                            if (y < minY) minY = y; if (y > maxY) maxY = y;
                        }
                opaqueBounds = maxX < 0 ? new Rect(0, 0, width, height) : Rect.MinMaxRect(minX, minY, maxX + 1, maxY + 1);
            }
        }

        /// <summary>One sprite to be meshed: the single sprite, or one PSB layer.</summary>
        public class Part
        {
            public string name;
            public GUID guid;
            public Vector2Int offset;   // position of the sprite rect inside the character canvas (0 for single sprites)
            public SpriteContext alpha;
        }

        public class RigTarget
        {
            public string path;
            public bool isCharacter;    // PSB/PSD in "Use as Rig" mode
            public ISpriteEditorDataProvider dataProvider;
            public List<Part> parts = new List<Part>();
            public Vector2Int canvasSize;
            public int texWidth = 1, texHeight = 1; // source texture size (sprite.rect space)
            public SpriteContext canvas; // alpha of the whole character, used to place joints
        }

        public static bool IsPsd(string path)
        {
            string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            return ext == ".psb" || ext == ".psd";
        }

        /// <param name="spriteName">Sprite to rig for normal textures; ignored for PSB (the whole character is rigged).</param>
        public static RigTarget Load(string path, string spriteName, float alphaThreshold, out string error)
        {
            error = null;
            var importer = AssetImporter.GetAtPath(path);
            if (importer == null) { error = "Không tìm thấy importer của asset."; return null; }

            var factory = new SpriteDataProviderFactories();
            factory.Init();
            var dp = factory.GetSpriteEditorDataProviderFromObject(importer);
            if (dp == null) { error = "Asset này không hỗ trợ Sprite Editor data provider."; return null; }
            dp.InitSpriteEditorDataProvider();

            if (dp.GetDataProvider<ISpriteBoneDataProvider>() == null || dp.GetDataProvider<ISpriteMeshDataProvider>() == null)
            { error = "Importer không hỗ trợ bone/mesh (cần package 2D Animation)."; return null; }

            var target = new RigTarget { path = path, dataProvider = dp };
            var charDP = dp.GetDataProvider<ICharacterDataProvider>();
            if (IsPsd(path) && charDP == null)
            {
                error = "File PSB chưa bật \"Use as Rig\". Chọn file → Inspector → tick Use as Rig → Apply, rồi thử lại.";
                return null;
            }

            var texDP = dp.GetDataProvider<ITextureDataProvider>();
            Texture2D readable = texDP?.GetReadableTexture2D();
            if (readable == null) { error = "Không đọc được pixel của texture."; return null; }
            texDP.GetTextureActualWidthAndHeight(out int actualW, out int actualH);
            float texScale = actualW > 0 ? (float)readable.width / actualW : 1f;
            target.texWidth = actualW > 0 ? actualW : readable.width;
            target.texHeight = actualH > 0 ? actualH : readable.height;
            Color32[] px = readable.GetPixels32();

            SpriteContext ReadRect(Rect r)
            {
                var c = new SpriteContext { width = Mathf.RoundToInt(r.width), height = Mathf.RoundToInt(r.height) };
                c.alpha = new float[c.width * c.height];
                int rw = readable.width, rh = readable.height;
                for (int y = 0; y < c.height; y++)
                {
                    int sy = Mathf.Clamp(Mathf.FloorToInt((r.y + y + 0.5f) * texScale), 0, rh - 1);
                    for (int x = 0; x < c.width; x++)
                    {
                        int sx = Mathf.Clamp(Mathf.FloorToInt((r.x + x + 0.5f) * texScale), 0, rw - 1);
                        c.alpha[y * c.width + x] = px[sy * rw + sx].a / 255f;
                    }
                }
                c.ComputeBounds(alphaThreshold);
                return c;
            }

            var rects = dp.GetSpriteRects();
            if (charDP != null)
            {
                target.isCharacter = true;
                CharacterData cd = charDP.GetCharacterData();
                var offsets = new Dictionary<string, Vector2Int>();
                if (cd.parts != null)
                    foreach (var p in cd.parts) offsets[p.spriteId] = p.spritePosition.position;
                foreach (var r in rects)
                {
                    offsets.TryGetValue(r.spriteID.ToString(), out Vector2Int off);
                    target.parts.Add(new Part { name = r.name, guid = r.spriteID, offset = off, alpha = ReadRect(r.rect) });
                }
                target.canvasSize = cd.dimension;
                if (target.canvasSize.x <= 0 || target.canvasSize.y <= 0)
                    foreach (var p in target.parts)
                        target.canvasSize = Vector2Int.Max(target.canvasSize, p.offset + new Vector2Int(p.alpha.width, p.alpha.height));

                // Composite alpha of all layers, downsampled so joint estimation stays fast.
                int sc = Mathf.Max(1, Mathf.CeilToInt(Mathf.Max(target.canvasSize.x, target.canvasSize.y) / 1024f));
                var canvas = new SpriteContext
                {
                    width = Mathf.CeilToInt(target.canvasSize.x / (float)sc),
                    height = Mathf.CeilToInt(target.canvasSize.y / (float)sc),
                    scale = sc,
                };
                canvas.alpha = new float[canvas.width * canvas.height];
                foreach (var p in target.parts)
                    for (int y = 0; y < p.alpha.height; y++)
                        for (int x = 0; x < p.alpha.width; x++)
                        {
                            int cx = (p.offset.x + x) / sc, cy = (p.offset.y + y) / sc;
                            if (cx < 0 || cy < 0 || cx >= canvas.width || cy >= canvas.height) continue;
                            int i = cy * canvas.width + cx;
                            canvas.alpha[i] = Mathf.Max(canvas.alpha[i], p.alpha.alpha[y * p.alpha.width + x]);
                        }
                canvas.ComputeBounds(alphaThreshold);
                target.canvas = canvas;
            }
            else
            {
                SpriteRect sr = rects.FirstOrDefault(r => r.name == spriteName) ?? (rects.Length == 1 ? rects[0] : null);
                if (sr == null) { error = $"Không tìm thấy SpriteRect tên '{spriteName}'."; return null; }
                var part = new Part { name = sr.name, guid = sr.spriteID, offset = Vector2Int.zero, alpha = ReadRect(sr.rect) };
                target.parts.Add(part);
                target.canvasSize = new Vector2Int(part.alpha.width, part.alpha.height);
                target.canvas = part.alpha;
            }
            return target;
        }

        /// <summary>Joints in canvas pixels (sprite-rect pixels for single sprites).</summary>
        public static Vector2[] EstimateJoints(RigTarget t, float th)
        {
            var j = EstimateJoints(t.canvas, th);
            if (t.canvas.scale != 1)
                for (int i = 0; i < j.Length; i++) j[i] *= t.canvas.scale;
            return j;
        }

        public static bool IsOpaque(SpriteContext c, int x, int y, float th)
            => x >= 0 && y >= 0 && x < c.width && y < c.height && c.alpha[y * c.width + x] > th;

        // ------------------------------------------------------------------ joint estimation

        static readonly Vector2[] Template =
        {
            new Vector2(0.50f, 0.50f), new Vector2(0.50f, 0.68f), new Vector2(0.50f, 0.80f), new Vector2(0.50f, 0.99f),
            new Vector2(0.67f, 0.77f), new Vector2(0.74f, 0.63f), new Vector2(0.78f, 0.50f), new Vector2(0.79f, 0.44f),
            new Vector2(0.33f, 0.77f), new Vector2(0.26f, 0.63f), new Vector2(0.22f, 0.50f), new Vector2(0.21f, 0.44f),
            new Vector2(0.58f, 0.47f), new Vector2(0.59f, 0.27f), new Vector2(0.60f, 0.07f), new Vector2(0.63f, 0.01f),
            new Vector2(0.42f, 0.47f), new Vector2(0.41f, 0.27f), new Vector2(0.40f, 0.07f), new Vector2(0.37f, 0.01f),
        };

        /// <summary>Opaque horizontal runs (start,end) of a row, ignoring tiny gaps.</summary>
        static List<Vector2Int> Runs(SpriteContext c, int y, float th)
        {
            var runs = new List<Vector2Int>();
            y = Mathf.Clamp(y, 0, c.height - 1);
            int minGap = Mathf.Max(2, c.width / 100);
            int start = -1, lastOpaque = -100;
            for (int x = 0; x < c.width; x++)
            {
                if (!IsOpaque(c, x, y, th)) continue;
                if (start < 0) start = x;
                else if (x - lastOpaque > minGap) { runs.Add(new Vector2Int(start, lastOpaque)); start = x; }
                lastOpaque = x;
            }
            if (start >= 0) runs.Add(new Vector2Int(start, lastOpaque));
            int minLen = Mathf.Max(2, c.width / 200);
            runs.RemoveAll(r => r.y - r.x + 1 < minLen);
            return runs;
        }

        static float Center(Vector2Int r) => (r.x + r.y + 1) * 0.5f;

        /// <summary>Template-based humanoid joints, refined with the silhouette (leg gap, arms, head top).</summary>
        public static Vector2[] EstimateJoints(SpriteContext c, float th)
        {
            // Measure the silhouette first (works for any body proportions); fall back to the template.
            try
            {
                var measured = JointEstimator.Estimate(c, th);
                if (measured != null) return measured;
            }
            catch (Exception ex) { Debug.LogWarning("[Auto Rig 2D] Joint estimation fell back to template: " + ex.Message); }
            return EstimateJointsTemplate(c, th);
        }

        static Vector2[] EstimateJointsTemplate(SpriteContext c, float th)
        {
            Rect b = c.opaqueBounds;
            var j = new Vector2[JointCount];
            for (int i = 0; i < JointCount; i++)
                j[i] = new Vector2(b.xMin + Template[i].x * b.width, b.yMin + Template[i].y * b.height);

            int RowAt(float t) => Mathf.RoundToInt(b.yMin + t * b.height);

            // Body centre line from the torso row.
            var torso = Runs(c, RowAt(0.70f), th);
            float cx = b.center.x;
            if (torso.Count > 0)
            {
                var main = torso.OrderBy(r => Mathf.Abs(Center(r) - b.center.x) - (r.y - r.x) * 0.5f).First();
                cx = Center(main);
            }
            foreach (Joint k in new[] { Joint.Pelvis, Joint.Chest, Joint.Neck, Joint.HeadTop })
                j[(int)k].x = cx;

            // Head top = top of the opaque column at the centre line.
            for (int y = c.height - 1; y >= 0; y--)
                if (IsOpaque(c, Mathf.RoundToInt(cx), y, th)) { j[(int)Joint.HeadTop].y = y; break; }

            // Shoulders: edges of the main run at shoulder height, inset a little.
            var sh = Runs(c, RowAt(0.76f), th);
            var shMain = sh.Where(r => r.x <= cx && r.y >= cx).DefaultIfEmpty(new Vector2Int(-1, -1)).First();
            if (shMain.x >= 0)
            {
                float half = (shMain.y - shMain.x) * 0.5f * 0.75f;
                j[(int)Joint.LShoulder].x = cx + half;
                j[(int)Joint.RShoulder].x = cx - half;
            }

            // Arms: when a row shows 3+ runs, the outer ones are the arms.
            void ArmRow(float t, Joint left, Joint right)
            {
                var runs = Runs(c, RowAt(t), th);
                if (runs.Count >= 3)
                {
                    j[(int)right].x = Center(runs[0]);
                    j[(int)left].x = Center(runs[runs.Count - 1]);
                }
                else if (runs.Count >= 1)
                {
                    // Arm glued to body: put the joint just inside the silhouette edge.
                    float w = (runs[runs.Count - 1].y - runs[0].x) * 0.08f;
                    j[(int)right].x = runs[0].x + w;
                    j[(int)left].x = runs[runs.Count - 1].y - w;
                }
            }
            ArmRow(0.63f, Joint.LElbow, Joint.RElbow);
            ArmRow(0.50f, Joint.LWrist, Joint.RWrist);
            ArmRow(0.44f, Joint.LHand, Joint.RHand);

            // Legs: two runs below the crotch.
            void LegRow(float t, Joint left, Joint right)
            {
                var runs = Runs(c, RowAt(t), th);
                if (runs.Count < 2) return;
                // Pick the two widest runs (feet/legs), sorted left->right.
                var two = runs.OrderByDescending(r => r.y - r.x).Take(2).OrderBy(r => r.x).ToList();
                j[(int)right].x = Center(two[0]);
                j[(int)left].x = Center(two[1]);
            }
            LegRow(0.30f, Joint.LHip, Joint.RHip);
            LegRow(0.27f, Joint.LKnee, Joint.RKnee);
            LegRow(0.08f, Joint.LAnkle, Joint.RAnkle);
            j[(int)Joint.LHip].x = Mathf.Lerp(cx, j[(int)Joint.LHip].x, 0.85f);
            j[(int)Joint.RHip].x = Mathf.Lerp(cx, j[(int)Joint.RHip].x, 0.85f);

            // Toes: lowest opaque row under each ankle, nudged outward.
            foreach (var (ankle, toe, dir) in new[] { (Joint.LAnkle, Joint.LToe, 1f), (Joint.RAnkle, Joint.RToe, -1f) })
            {
                j[(int)toe].x = j[(int)ankle].x + dir * b.width * 0.03f;
                j[(int)toe].y = b.yMin + 1;
            }
            return j;
        }

        public static void MirrorLeftToRight(Vector2[] j)
        {
            float cx = j[(int)Joint.Pelvis].x;
            (Joint l, Joint r)[] pairs =
            {
                (Joint.LShoulder, Joint.RShoulder), (Joint.LElbow, Joint.RElbow), (Joint.LWrist, Joint.RWrist), (Joint.LHand, Joint.RHand),
                (Joint.LHip, Joint.RHip), (Joint.LKnee, Joint.RKnee), (Joint.LAnkle, Joint.RAnkle), (Joint.LToe, Joint.RToe),
            };
            foreach (var (l, r) in pairs)
                j[(int)r] = new Vector2(2 * cx - j[(int)l].x, j[(int)l].y);
        }

        // ------------------------------------------------------------------ mesh

        public class MeshData
        {
            public Vector2[] vertices;
            public int[] indices;
            public Vector2Int[] edges;
            public ulong[] regionMask;   // optional: bit b set = vertex belongs to bone b's region
        }

        /// <summary>Grid mesh over every cell that contains opaque pixels. Robust, keeps limbs separated by gaps.</summary>
        public static MeshData GenerateGridMesh(SpriteContext c, RigSettings s)
        {
            Rect ob = c.opaqueBounds;
            float cell = Mathf.Max(2f, Mathf.Max(ob.width, ob.height) / Mathf.Max(4f, s.meshDetail));
            int nx = Mathf.CeilToInt(c.width / cell), ny = Mathf.CeilToInt(c.height / cell);
            var used = new bool[nx, ny];
            for (int y = 0; y < c.height; y++)
                for (int x = 0; x < c.width; x++)
                    if (c.alpha[y * c.width + x] > s.alphaThreshold)
                        used[Mathf.Min(nx - 1, (int)(x / cell)), Mathf.Min(ny - 1, (int)(y / cell))] = true;

            var vIndex = new Dictionary<int, int>();
            var verts = new List<Vector2>();
            int V(int gx, int gy)
            {
                int key = gy * (nx + 1) + gx;
                if (!vIndex.TryGetValue(key, out int id))
                {
                    id = verts.Count;
                    vIndex[key] = id;
                    verts.Add(new Vector2(Mathf.Min(gx * cell, c.width), Mathf.Min(gy * cell, c.height)));
                }
                return id;
            }

            var idx = new List<int>();
            var edges = new List<Vector2Int>();
            bool Used(int gx, int gy) => gx >= 0 && gy >= 0 && gx < nx && gy < ny && used[gx, gy];
            for (int gy = 0; gy < ny; gy++)
                for (int gx = 0; gx < nx; gx++)
                {
                    if (!used[gx, gy]) continue;
                    int a = V(gx, gy), b = V(gx + 1, gy), cc = V(gx + 1, gy + 1), d = V(gx, gy + 1);
                    if (((gx + gy) & 1) == 0) { idx.AddRange(new[] { a, d, cc, a, cc, b }); }
                    else { idx.AddRange(new[] { a, d, b, b, d, cc }); }
                    if (!Used(gx, gy - 1)) edges.Add(new Vector2Int(a, b));
                    if (!Used(gx + 1, gy)) edges.Add(new Vector2Int(b, cc));
                    if (!Used(gx, gy + 1)) edges.Add(new Vector2Int(cc, d));
                    if (!Used(gx - 1, gy)) edges.Add(new Vector2Int(d, a));
                }
            return new MeshData { vertices = verts.ToArray(), indices = idx.ToArray(), edges = edges.ToArray() };
        }

        // ------------------------------------------------------------------ weights

        static float DistToSegment(Vector2 p, Vector2 a, Vector2 b)
        {
            Vector2 ab = b - a;
            float t = ab.sqrMagnitude < 1e-6f ? 0f : Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude);
            return Vector2.Distance(p, a + ab * t);
        }

        /// <summary>
        /// Geodesic (along the mesh) distance from each bone segment, so weights do not jump across
        /// transparent gaps (between legs, arm and body). Inverse-distance falloff, top 4 kept, normalized.
        /// Returns dense weights: result[v * segs.Count + b].
        /// </summary>
        public static float[] ComputeWeights(Vector2[] verts, int[] indices, IList<(Vector2 s, Vector2 e)> segs, float falloff, ulong[] regionMask = null)
        {
            int n = verts.Length, B = segs.Count;
            var result = new float[n * B];
            if (n == 0 || B == 0) return result;

            var adj = BuildAdjacency(verts, indices, out float avgEdge);
            var dist = new float[B][];
            var eu = new float[B][];
            for (int bi = 0; bi < B; bi++)
            {
                var (s, e) = segs[bi];
                var euclid = new float[n];
                float minD = float.MaxValue;
                for (int i = 0; i < n; i++) { euclid[i] = DistToSegment(verts[i], s, e); minD = Mathf.Min(minD, euclid[i]); }
                float seedR = minD + avgEdge * 1.5f;

                var d = new float[n];
                var heap = new MinHeap(n);
                bool useRegion = regionMask != null && regionMask.Length == n && bi < 64 && regionMask.Any(m => (m & (1UL << bi)) != 0);
                for (int i = 0; i < n; i++)
                {
                    bool seed = useRegion ? (regionMask[i] & (1UL << bi)) != 0 : euclid[i] <= seedR;
                    d[i] = seed ? euclid[i] : float.MaxValue;
                    if (d[i] < float.MaxValue) heap.Push(i, d[i]);
                }
                while (heap.Count > 0)
                {
                    heap.Pop(out int u, out float du);
                    if (du > d[u]) continue;
                    foreach (var (v, w) in adj[u])
                    {
                        float nd = du + w;
                        if (nd < d[v]) { d[v] = nd; heap.Push(v, nd); }
                    }
                }
                // Unreachable through the mesh = no influence (handled below if a vertex gets nothing at all).
                dist[bi] = d;
                eu[bi] = euclid;
            }

            float eps = avgEdge * 0.5f;
            var tmp = new float[B];
            for (int i = 0; i < n; i++)
            {
                bool any = false;
                for (int bi = 0; bi < B; bi++)
                {
                    tmp[bi] = dist[bi][i] == float.MaxValue ? 0f : 1f / Mathf.Pow(dist[bi][i] + eps, falloff);
                    any |= tmp[bi] > 0;
                }
                if (!any) for (int bi = 0; bi < B; bi++) tmp[bi] = 1f / Mathf.Pow(eu[bi][i] + eps, falloff);
                for (int bi = 0; bi < B; bi++) result[i * B + bi] = tmp[bi];
                KeepTop4AndNormalize(result, i, B, 0.02f);
            }
            return result;
        }

        /// <summary>Every vertex fully bound to the bone most of the part's vertices are closest to (cut-out style).</summary>
        public static float[] RigidWeights(Vector2[] verts, IList<(Vector2 s, Vector2 e)> segs)
        {
            int n = verts.Length, B = segs.Count;
            var result = new float[n * B];
            if (n == 0 || B == 0) return result;
            var votes = new int[B];
            foreach (var v in verts)
            {
                int best = 0; float bd = float.MaxValue;
                for (int b = 0; b < B; b++)
                {
                    float d = DistToSegment(v, segs[b].s, segs[b].e);
                    if (d < bd) { bd = d; best = b; }
                }
                votes[best]++;
            }
            int win = Array.IndexOf(votes, votes.Max());
            for (int i = 0; i < n; i++) result[i * B + win] = 1f;
            return result;
        }

        public static List<(int, float)>[] BuildAdjacency(Vector2[] verts, int[] indices, out float avgEdge)
        {
            int n = verts.Length;
            var adj = new List<(int, float)>[n];
            for (int i = 0; i < n; i++) adj[i] = new List<(int, float)>();
            var seen = new HashSet<long>();
            double sum = 0;
            void Link(int a, int b)
            {
                long key = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
                if (!seen.Add(key)) return;
                float d = Vector2.Distance(verts[a], verts[b]);
                adj[a].Add((b, d)); adj[b].Add((a, d));
                sum += d;
            }
            for (int t = 0; t + 2 < indices.Length; t += 3)
            {
                Link(indices[t], indices[t + 1]); Link(indices[t + 1], indices[t + 2]); Link(indices[t + 2], indices[t]);
            }
            avgEdge = seen.Count > 0 ? (float)(sum / seen.Count) : 1f;
            return adj;
        }

        /// <summary>Zeroes all but the 4 largest weights of vertex v (and those under minShare), then normalizes.</summary>
        public static void KeepTop4AndNormalize(float[] w, int v, int B, float minShare = 0f)
        {
            int o = v * B;
            if (B > 4)
            {
                var order = Enumerable.Range(0, B).OrderByDescending(b => w[o + b]).ToArray();
                for (int k = 4; k < B; k++) w[o + order[k]] = 0;
            }
            float sum = 0;
            for (int b = 0; b < B; b++) sum += w[o + b];
            if (sum <= 0) return;
            if (minShare > 0)
            {
                for (int b = 0; b < B; b++) if (w[o + b] / sum < minShare) w[o + b] = 0;
                sum = 0;
                for (int b = 0; b < B; b++) sum += w[o + b];
                if (sum <= 0) return;
            }
            for (int b = 0; b < B; b++) w[o + b] /= sum;
        }

        /// <summary>Converts one vertex of dense weights to a Unity BoneWeight (top 4, normalized), optionally remapping bone ids.</summary>
        public static BoneWeight ToBoneWeight(float[] w, int v, int B, Dictionary<int, int> remap = null)
        {
            var top = new List<(int b, float w)>();
            for (int b = 0; b < B; b++) if (w[v * B + b] > 0) top.Add((b, w[v * B + b]));
            top.Sort((x, y) => y.w.CompareTo(x.w));
            if (top.Count > 4) top.RemoveRange(4, top.Count - 4);
            float sum = top.Sum(t => t.w);
            var bw = new BoneWeight();
            if (top.Count == 0 || sum <= 0) return bw;
            int Id(int b) => remap != null ? remap[b] : b;
            bw.boneIndex0 = Id(top[0].b); bw.weight0 = top[0].w / sum;
            if (top.Count > 1) { bw.boneIndex1 = Id(top[1].b); bw.weight1 = top[1].w / sum; }
            if (top.Count > 2) { bw.boneIndex2 = Id(top[2].b); bw.weight2 = top[2].w / sum; }
            if (top.Count > 3) { bw.boneIndex3 = Id(top[3].b); bw.weight3 = top[3].w / sum; }
            return bw;
        }

        class MinHeap
        {
            readonly List<(int id, float key)> h;
            public MinHeap(int cap) { h = new List<(int, float)>(cap); }
            public int Count => h.Count;
            public void Push(int id, float key)
            {
                h.Add((id, key));
                int i = h.Count - 1;
                while (i > 0)
                {
                    int p = (i - 1) / 2;
                    if (h[p].key <= h[i].key) break;
                    (h[p], h[i]) = (h[i], h[p]); i = p;
                }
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

        // ------------------------------------------------------------------ parts (mesh + weights per sprite)

        public static List<PartRig> BuildParts(RigTarget t, RigSettings s, List<EditBone> bones = null)
        {
            var meshDP = t.dataProvider.GetDataProvider<ISpriteMeshDataProvider>();
            var result = new List<PartRig>();
            foreach (var part in t.parts)
            {
                var pr = new PartRig { name = part.name, guid = part.guid.ToString(), offset = part.offset };
                var existing = meshDP.GetVertices(part.guid);
                if (s.keepExistingMesh && existing != null && existing.Length > 0)
                {
                    pr.vertices = existing.Select(v => v.position).ToArray();
                    pr.indices = meshDP.GetIndices(part.guid);
                    pr.edges = meshDP.GetEdges(part.guid);
                }
                else
                {
                    var m = s.splitByBones && bones != null && bones.Count > 0
                        ? SplitMesher.Generate(part.alpha, part.offset, bones, s)
                        : GenerateGridMesh(part.alpha, s);
                    pr.vertices = m.vertices; pr.indices = m.indices; pr.edges = m.edges;
                    pr.regionMask = m.regionMask ?? new ulong[0];
                }
                pr.weights = new float[0];
                result.Add(pr);
            }
            return result;
        }

        public static void AutoWeights(List<PartRig> parts, List<EditBone> bones, RigSettings s, bool isCharacter)
        {
            var segs = bones.Select(b => (b.head, b.tail)).ToList();
            foreach (var p in parts)
            {
                Vector2 off = p.offset;
                var cv = p.vertices.Select(v => v + off).ToArray();
                p.weights = isCharacter && s.rigidLayers ? RigidWeights(cv, segs) : ComputeWeights(cv, p.indices, segs, s.weightFalloff, p.regionMask);
            }
        }

        // ------------------------------------------------------------------ read an existing rig back

        /// <summary>World (canvas) head/angle/length for SpriteBones whose roots are relative to origin.</summary>
        static void SpriteBonesToWorld(IList<SpriteBone> sb, Vector2 origin, out Vector2[] head, out float[] angle)
        {
            int n = sb.Count;
            head = new Vector2[n]; angle = new float[n];
            var done = new bool[n];
            var h = head; var a = angle;
            void Solve(int i, int depth)
            {
                if (done[i]) return;
                int p = sb[i].parentId;
                float local = sb[i].rotation.eulerAngles.z;
                if (p < 0 || p >= n || depth > n)
                {
                    h[i] = origin + (Vector2)sb[i].position; a[i] = local;
                }
                else
                {
                    Solve(p, depth + 1);
                    h[i] = h[p] + (Vector2)(Quaternion.Euler(0, 0, a[p]) * (Vector2)sb[i].position);
                    a[i] = a[p] + local;
                }
                done[i] = true;
            }
            for (int i = 0; i < n; i++) Solve(i, 0);
        }

        static List<EditBone> EditBonesFrom(IList<SpriteBone> sb, Vector2 origin)
        {
            SpriteBonesToWorld(sb, origin, out var head, out var angle);
            var list = new List<EditBone>();
            for (int i = 0; i < sb.Count; i++)
            {
                Vector2 dir = Quaternion.Euler(0, 0, angle[i]) * Vector2.right;
                list.Add(new EditBone
                {
                    name = sb[i].name,
                    guid = string.IsNullOrEmpty(sb[i].guid) ? GUID.Generate().ToString() : sb[i].guid,
                    head = head[i],
                    tail = head[i] + dir * sb[i].length,
                    parent = sb[i].parentId,
                    color = sb[i].color.a == 0 ? (Color32)Color.HSVToRGB((i * 0.13f) % 1f, 0.8f, 1f) : sb[i].color,
                });
            }
            foreach (var b in list)
                if (b.parent >= 0 && b.parent < list.Count && Vector2.Distance(b.head, list[b.parent].tail) < 0.75f) b.connected = true;
            RigModel.Reorder(list, null);
            return list;
        }

        /// <summary>Reads the rig stored in the asset. Returns false when it has no bones yet.</summary>
        public static bool LoadExisting(RigTarget t, out List<EditBone> bones, out List<PartRig> parts)
        {
            bones = null; parts = null;
            var boneDP = t.dataProvider.GetDataProvider<ISpriteBoneDataProvider>();
            var meshDP = t.dataProvider.GetDataProvider<ISpriteMeshDataProvider>();
            Dictionary<string, int[]> partBones = null;
            List<SpriteBone> raw;
            if (t.isCharacter)
            {
                var cd = t.dataProvider.GetDataProvider<ICharacterDataProvider>().GetCharacterData();
                if (cd.bones == null || cd.bones.Length == 0) return false;
                raw = cd.bones.ToList();
                partBones = new Dictionary<string, int[]>();
                if (cd.parts != null) foreach (var p in cd.parts) partBones[p.spriteId] = p.bones ?? new int[0];
            }
            else
            {
                raw = boneDP.GetBones(t.parts[0].guid);
                if (raw == null || raw.Count == 0) return false;
            }

            // EditBonesFrom may reorder; keep a map from stored index to new index.
            bones = EditBonesFrom(raw, Vector2.zero);
            var guidToNew = new Dictionary<string, int>();
            for (int i = 0; i < bones.Count; i++) guidToNew[bones[i].guid] = i;
            int B = bones.Count;

            parts = new List<PartRig>();
            foreach (var part in t.parts)
            {
                var verts = meshDP.GetVertices(part.guid);
                var pr = new PartRig
                {
                    name = part.name, guid = part.guid.ToString(), offset = part.offset,
                    vertices = verts.Select(v => v.position).ToArray(),
                    indices = meshDP.GetIndices(part.guid),
                    edges = meshDP.GetEdges(part.guid),
                };
                pr.weights = new float[pr.vertices.Length * B];
                int[] subset = null;
                if (partBones != null) partBones.TryGetValue(part.guid.ToString(), out subset);
                int Global(int local)
                {
                    int stored = subset != null ? (local < subset.Length ? subset[local] : -1) : local;
                    if (stored < 0 || stored >= raw.Count) return -1;
                    return guidToNew.TryGetValue(raw[stored].guid ?? "", out int g) ? g : Mathf.Min(stored, B - 1);
                }
                for (int v = 0; v < verts.Length; v++)
                {
                    var bw = verts[v].boneWeight;
                    void Add(int li, float w) { int g = Global(li); if (w > 0 && g >= 0) pr.weights[v * B + g] += w; }
                    Add(bw.boneIndex0, bw.weight0); Add(bw.boneIndex1, bw.weight1);
                    Add(bw.boneIndex2, bw.weight2); Add(bw.boneIndex3, bw.weight3);
                }
                parts.Add(pr);
            }
            return true;
        }

        // ------------------------------------------------------------------ write

        static List<SpriteBone> ToSpriteBones(List<EditBone> bones, IList<int> subset, Vector2 origin)
        {
            var list = new List<SpriteBone>();
            for (int k = 0; k < subset.Count; k++)
            {
                int i = subset[k];
                var b = bones[i];
                int p = b.parent;
                int pk = p >= 0 ? subset.IndexOf(p) : -1;
                float angle = RigModel.Angle(b);
                Vector2 pos; float localAngle;
                if (pk < 0) { pos = b.head - origin; localAngle = angle; }
                else
                {
                    float pa = RigModel.Angle(bones[p]);
                    pos = Quaternion.Euler(0, 0, -pa) * (b.head - bones[p].head);
                    localAngle = angle - pa;
                }
                list.Add(new SpriteBone
                {
                    name = b.name,
                    guid = b.guid,
                    position = new Vector3(pos.x, pos.y, 0),
                    rotation = Quaternion.Euler(0, 0, localAngle),
                    length = Mathf.Max(0.5f, (b.tail - b.head).magnitude),
                    parentId = pk,
                    color = b.color,
                });
            }
            return list;
        }

        public static bool Apply(RigTarget t, List<EditBone> bones, List<PartRig> parts, out string message)
        {
            if (bones.Count == 0) { message = "Chưa có xương nào."; return false; }
            foreach (var b in bones) if (string.IsNullOrEmpty(b.guid)) b.guid = GUID.Generate().ToString();
            int B = bones.Count;
            var boneDP = t.dataProvider.GetDataProvider<ISpriteBoneDataProvider>();
            var meshDP = t.dataProvider.GetDataProvider<ISpriteMeshDataProvider>();
            var allBones = Enumerable.Range(0, B).ToList();
            var partBones = new Dictionary<string, int[]>();
            int totalVerts = 0;

            foreach (var pr in parts)
            {
                var guid = new GUID(pr.guid);
                if (pr.vertices == null || pr.vertices.Length == 0 || pr.weights == null || pr.weights.Length != pr.vertices.Length * B)
                {
                    if (pr.vertices != null && pr.vertices.Length > 0) { message = $"Trọng số của '{pr.name}' chưa khớp số xương — bấm \"Tự tính trọng số\"."; return false; }
                    boneDP.SetBones(guid, new List<SpriteBone>());
                    partBones[pr.guid] = new int[0];
                    continue;
                }

                List<int> subset = allBones;
                Dictionary<int, int> remap = null;
                if (t.isCharacter)
                {
                    var used = new SortedSet<int>();
                    for (int v = 0; v < pr.vertices.Length; v++)
                    {
                        var bw = ToBoneWeight(pr.weights, v, B);
                        if (bw.weight0 > 0) used.Add(bw.boneIndex0);
                        if (bw.weight1 > 0) used.Add(bw.boneIndex1);
                        if (bw.weight2 > 0) used.Add(bw.boneIndex2);
                        if (bw.weight3 > 0) used.Add(bw.boneIndex3);
                    }
                    subset = used.ToList();
                    remap = new Dictionary<int, int>();
                    for (int k = 0; k < subset.Count; k++) remap[subset[k]] = k;
                    partBones[pr.guid] = subset.ToArray();
                }

                var meta = new Vertex2DMetaData[pr.vertices.Length];
                for (int v = 0; v < meta.Length; v++)
                    meta[v] = new Vertex2DMetaData { position = pr.vertices[v], boneWeight = ToBoneWeight(pr.weights, v, B, remap) };
                boneDP.SetBones(guid, ToSpriteBones(bones, subset, pr.offset));
                meshDP.SetVertices(guid, meta);
                meshDP.SetIndices(guid, pr.indices);
                meshDP.SetEdges(guid, pr.edges);
                totalVerts += meta.Length;
            }

            if (t.isCharacter)
            {
                var charDP = t.dataProvider.GetDataProvider<ICharacterDataProvider>();
                CharacterData cd = charDP.GetCharacterData();
                cd.bones = ToSpriteBones(bones, allBones, Vector2.zero).ToArray();
                if (cd.parts != null)
                    for (int i = 0; i < cd.parts.Length; i++)
                        cd.parts[i].bones = partBones.TryGetValue(cd.parts[i].spriteId, out var pb) ? pb : new int[0];
                charDP.SetCharacterData(cd);
            }

            t.dataProvider.Apply();
            if (t.dataProvider.targetObject is AssetImporter imp) imp.SaveAndReimport();

            string what = t.isCharacter ? $"nhân vật PSB ({parts.Count} layer)" : $"'{t.parts[0].name}'";
            message = $"Đã lưu rig {what}: {B} xương, {totalVerts} đỉnh.";
            return true;
        }

        /// <summary>
        /// Single sprite: GameObject with SpriteRenderer + SpriteSkin + bone transforms (same as SpriteSkin "Create Bones").
        /// PSB: instantiates the prefab the PSD Importer generates (bones and Sprite Skins already set up).
        /// </summary>
        public static GameObject CreateRiggedObject(string path, Sprite sprite)
        {
            if (IsPsd(path))
            {
                var prefab = AssetDatabase.LoadMainAssetAtPath(path) as GameObject;
                if (prefab == null) return null;
                var inst = (GameObject)PrefabUtility.InstantiatePrefab(prefab);
                Undo.RegisterCreatedObjectUndo(inst, "Create Rigged Character");
                Selection.activeGameObject = inst;
                return inst;
            }

            var go = new GameObject(sprite.name + "_Rig");
            Undo.RegisterCreatedObjectUndo(go, "Create Rigged Sprite");
            var sr = go.AddComponent<SpriteRenderer>();
            sr.sprite = sprite;
            var skin = go.AddComponent<UnityEngine.U2D.Animation.SpriteSkin>();

            SpriteBone[] sb = sprite.GetBones();
            var t = new Transform[sb.Length];
            for (int i = 0; i < sb.Length; i++) t[i] = new GameObject(sb[i].name).transform;
            for (int i = 0; i < sb.Length; i++)
            {
                t[i].SetParent(sb[i].parentId >= 0 ? t[sb[i].parentId] : go.transform, false);
                t[i].localPosition = sb[i].position;
                t[i].localRotation = sb[i].rotation;
                t[i].localScale = Vector3.one;
            }
            skin.SetRootBone(sb.Length > 0 ? go.transform : null);
            skin.SetBoneTransforms(t);
            Selection.activeGameObject = go;
            return go;
        }
    }
}
