using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace AutoRig2D
{
    /// <summary>A bone being edited, in canvas pixels (sprite-rect pixels for single sprites).</summary>
    [Serializable]
    public class EditBone
    {
        public string name;
        public string guid;
        public Vector2 head;
        public Vector2 tail;
        public int parent = -1;
        public bool connected;      // head glued to the parent's tail
        public Color32 color = new Color32(255, 200, 0, 255);

        public EditBone Clone() => (EditBone)MemberwiseClone();
    }

    /// <summary>Mesh + dense weights of one sprite (single sprite or PSB layer).</summary>
    [Serializable]
    public class PartRig
    {
        public string name;
        public string guid;
        public Vector2Int offset;
        public Vector2[] vertices = new Vector2[0];
        public int[] indices = new int[0];
        public Vector2Int[] edges = new Vector2Int[0];
        public float[] weights = new float[0];  // [vertex * boneCount + bone]
        public ulong[] regionMask = new ulong[0]; // bone regions per vertex (split mesh); cleared when bone indices change
    }

    public static class RigModel
    {
        public static float Angle(EditBone b)
        {
            Vector2 d = b.tail - b.head;
            return d.sqrMagnitude < 1e-8f ? 0f : Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg;
        }

        public static Color32 NextColor(int i) => Color.HSVToRGB((i * 0.137f + 0.1f) % 1f, 0.75f, 1f);

        /// <summary>Glues connected bones' heads to their parent tails (parents come first in the list).</summary>
        public static void SyncConnected(List<EditBone> bones)
        {
            for (int i = 0; i < bones.Count; i++)
            {
                var b = bones[i];
                if (b.connected && b.parent >= 0 && b.parent < bones.Count) b.head = bones[b.parent].tail;
            }
        }

        public static List<int> Descendants(List<EditBone> bones, int root, bool includeSelf = true)
        {
            var res = new List<int>();
            if (includeSelf) res.Add(root);
            for (int i = 0; i < bones.Count; i++)
            {
                int p = bones[i].parent, guard = 0;
                while (p >= 0 && guard++ < bones.Count)
                {
                    if (p == root) { res.Add(i); break; }
                    p = bones[p].parent;
                }
            }
            return res;
        }

        public static bool IsAncestor(List<EditBone> bones, int ancestor, int bone)
        {
            int p = bones[bone].parent, guard = 0;
            while (p >= 0 && guard++ < bones.Count) { if (p == ancestor) return true; p = bones[p].parent; }
            return false;
        }

        /// <summary>Stable topological order (parents before children). Remaps parents and weight columns.</summary>
        public static void Reorder(List<EditBone> bones, List<PartRig> parts)
        {
            int n = bones.Count;
            var order = new List<int>();
            var placed = new bool[n];
            int guard = 0;
            while (order.Count < n && guard++ < n + 1)
                for (int i = 0; i < n; i++)
                {
                    if (placed[i]) continue;
                    int p = bones[i].parent;
                    if (p < 0 || p >= n || placed[p]) { order.Add(i); placed[i] = true; }
                }
            for (int i = 0; i < n; i++) if (!placed[i]) { bones[i].parent = -1; order.Add(i); } // cycles: break

            var oldToNew = new int[n];
            for (int k = 0; k < n; k++) oldToNew[order[k]] = k;
            if (order.Select((o, k) => o == k).All(x => x)) return;

            var copy = bones.ToList();
            for (int k = 0; k < n; k++)
            {
                var b = copy[order[k]];
                if (b.parent >= 0 && b.parent < n) b.parent = oldToNew[b.parent];
                bones[k] = b;
            }
            if (parts != null) RemapWeights(parts, oldToNew, n, n);
        }

        /// <summary>oldToNew[i] = new column of old bone i, or -1 when the bone was removed.</summary>
        public static void RemapWeights(List<PartRig> parts, int[] oldToNew, int oldCount, int newCount)
        {
            foreach (var p in parts)
            {
                int V = p.vertices.Length;
                if (p.weights == null || p.weights.Length != V * oldCount) { p.weights = new float[V * newCount]; p.regionMask = new ulong[0]; continue; }
                var w = new float[V * newCount];
                for (int v = 0; v < V; v++)
                {
                    float sum = 0;
                    for (int b = 0; b < oldCount; b++)
                    {
                        int nb = oldToNew[b];
                        if (nb < 0) continue;
                        w[v * newCount + nb] = p.weights[v * oldCount + b];
                        sum += p.weights[v * oldCount + b];
                    }
                    if (sum > 0) for (int b = 0; b < newCount; b++) w[v * newCount + b] /= sum;
                }
                p.weights = w;
                p.regionMask = new ulong[0];
            }
        }

        public static void DeleteBone(List<EditBone> bones, List<PartRig> parts, int index)
        {
            int n = bones.Count;
            var del = bones[index];
            foreach (var b in bones)
                if (b.parent == index) { b.parent = del.parent; b.connected = false; }
            bones.RemoveAt(index);
            foreach (var b in bones) if (b.parent > index) b.parent--;
            var map = new int[n];
            for (int i = 0; i < n; i++) map[i] = i < index ? i : i == index ? -1 : i - 1;
            RemapWeights(parts, map, n, n - 1);
        }

        public static void AddBone(List<EditBone> bones, List<PartRig> parts, EditBone b)
        {
            int n = bones.Count;
            bones.Add(b);
            var map = Enumerable.Range(0, n).ToArray();
            RemapWeights(parts, map, n, n + 1);
        }

        // ------------------------------------------------------------------ naming / mirror

        static readonly (string a, string b)[] SidePairs =
        {
            ("L_", "R_"), ("_L", "_R"), ("Left", "Right"), ("left", "right"), (".L", ".R"), (" L", " R"),
        };

        public static string MirrorName(string name)
        {
            foreach (var (a, b) in SidePairs)
            {
                if (name.StartsWith(a)) return b + name.Substring(a.Length);
                if (name.StartsWith(b)) return a + name.Substring(b.Length);
                if (name.EndsWith(a)) return name.Substring(0, name.Length - a.Length) + b;
                if (name.EndsWith(b)) return name.Substring(0, name.Length - b.Length) + a;
                if (name.Contains(a)) return name.Replace(a, b);
                if (name.Contains(b)) return name.Replace(b, a);
            }
            return null;
        }

        public static int MirrorIndex(List<EditBone> bones, int i)
        {
            string m = MirrorName(bones[i].name ?? "");
            return m == null ? -1 : bones.FindIndex(b => b.name == m);
        }

        public static string UniqueName(List<EditBone> bones, string baseName)
        {
            if (bones.All(b => b.name != baseName)) return baseName;
            for (int k = 1; ; k++) if (bones.All(b => b.name != $"{baseName}_{k}")) return $"{baseName}_{k}";
        }

        /// <summary>Mirror axis: x of the first root bone (character centre line).</summary>
        public static float MirrorAxis(List<EditBone> bones, float fallback)
        {
            var root = bones.FirstOrDefault(b => b.parent < 0);
            return root != null ? root.head.x : fallback;
        }

        /// <summary>Copies every bone on one side to its mirror partner.</summary>
        public static void MirrorSide(List<EditBone> bones, bool leftToRight, float axis)
        {
            for (int i = 0; i < bones.Count; i++)
            {
                string n = bones[i].name ?? "";
                bool isLeft = SidePairs.Any(p => n.StartsWith(p.a) || n.EndsWith(p.a) || n.Contains(p.a));
                bool isRight = SidePairs.Any(p => n.StartsWith(p.b) || n.EndsWith(p.b) || n.Contains(p.b));
                if (leftToRight ? !isLeft : !isRight) continue;
                int m = MirrorIndex(bones, i);
                if (m < 0) continue;
                bones[m].head = new Vector2(2 * axis - bones[i].head.x, bones[i].head.y);
                bones[m].tail = new Vector2(2 * axis - bones[i].tail.x, bones[i].tail.y);
            }
            SyncConnected(bones);
        }

        // ------------------------------------------------------------------ humanoid template

        public static List<EditBone> FromHumanoid(Vector2[] joints, bool includeHandsFeet)
        {
            var defs = AutoRig2DCore.GetBones(includeHandsFeet);
            var list = new List<EditBone>();
            for (int i = 0; i < defs.Count; i++)
            {
                var d = defs[i];
                AutoRig2DCore.BoneSegment(d, joints, out Vector2 s, out Vector2 e);
                bool connected = d.parent >= 0 && d.from >= 0 && defs[d.parent].to == d.from;
                list.Add(new EditBone
                {
                    name = d.name,
                    guid = GUID.Generate().ToString(),
                    head = s, tail = e, parent = d.parent, connected = connected, color = d.color,
                });
            }
            return list;
        }

        // ------------------------------------------------------------------ pose (for the in-window deformation test)

        /// <summary>
        /// Posed world transforms. poseDelta[i] = extra local rotation (degrees) of bone i.
        /// Returns per-bone (posedHead, rotationDeltaFromBind) so a point p moves to posedHead + R(delta)·(p - bindHead).
        /// </summary>
        public static void Evaluate(List<EditBone> bones, float[] poseDelta, out Vector2[] posedHead, out float[] posedAngle)
        {
            int n = bones.Count;
            posedHead = new Vector2[n];
            posedAngle = new float[n];
            for (int i = 0; i < n; i++)
            {
                var b = bones[i];
                float bind = Angle(b);
                float delta = poseDelta != null && i < poseDelta.Length ? poseDelta[i] : 0f;
                int p = b.parent;
                if (p < 0 || p >= i)
                {
                    posedHead[i] = b.head;
                    posedAngle[i] = bind + delta;
                }
                else
                {
                    float pBind = Angle(bones[p]);
                    Vector2 rel = Quaternion.Euler(0, 0, -pBind) * (b.head - bones[p].head);
                    posedHead[i] = posedHead[p] + (Vector2)(Quaternion.Euler(0, 0, posedAngle[p]) * rel);
                    posedAngle[i] = posedAngle[p] + (bind - pBind) + delta;
                }
            }
        }

        public static Vector2 Skin(Vector2 p, float[] w, int v, int B, List<EditBone> bones, Vector2[] posedHead, float[] posedAngle)
        {
            if (w == null || w.Length < (v + 1) * B) return p;
            Vector2 acc = Vector2.zero; float sum = 0;
            for (int b = 0; b < B; b++)
            {
                float wb = w[v * B + b];
                if (wb <= 0) continue;
                float d = posedAngle[b] - Angle(bones[b]);
                acc += wb * (posedHead[b] + (Vector2)(Quaternion.Euler(0, 0, d) * (p - bones[b].head)));
                sum += wb;
            }
            return sum > 0 ? acc / sum : p;
        }
    }
}
