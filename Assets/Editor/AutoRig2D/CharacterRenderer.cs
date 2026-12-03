using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.U2D;
using UnityEngine.U2D.Animation;

namespace AutoRig2D
{
    /// <summary>
    /// Draws a rigged character (SpriteRenderers + SpriteSkins) inside an EditorWindow with GL,
    /// deforming the sprite meshes on the CPU from the current bone transforms. Independent from the
    /// Scene view and from SpriteSkin's own (frame-delayed) deformation.
    /// </summary>
    public class CharacterRenderer
    {
        public class Snapshot
        {
            public readonly List<(Texture tex, Vector2[] world, Vector2[] uv, int[] tris)> meshes = new List<(Texture, Vector2[], Vector2[], int[])>();
        }

        class Part
        {
            public SpriteRenderer sr;
            public SpriteSkin skin;
            public Vector3[] pos;
            public Vector2[] uv;
            public int[] tris;
            public BoneWeight[] weights;
            public Matrix4x4[] bind;
        }

        readonly List<Part> parts = new List<Part>();
        Material mat;

        public void Bind(GameObject root)
        {
            parts.Clear();
            if (root == null) return;
            var renderers = root.GetComponentsInChildren<SpriteRenderer>(true)
                .Where(r => r.sprite != null)
                .OrderBy(r => SortingLayer.GetLayerValueFromID(r.sortingLayerID))
                .ThenBy(r => r.sortingOrder)
                .ToList();
            foreach (var r in renderers)
            {
                var s = r.sprite;
                var p = new Part { sr = r, skin = r.GetComponent<SpriteSkin>() };
                p.pos = s.GetVertexAttribute<Vector3>(VertexAttribute.Position).ToArray();
                p.uv = s.GetVertexAttribute<Vector2>(VertexAttribute.TexCoord0).ToArray();
                p.tris = s.GetIndices().ToArray().Select(i => (int)i).ToArray();
                if (s.HasVertexAttribute(VertexAttribute.BlendWeight) && p.skin != null && p.skin.boneTransforms != null)
                {
                    p.weights = s.GetVertexAttribute<BoneWeight>(VertexAttribute.BlendWeight).ToArray();
                    p.bind = s.GetBindPoses().ToArray();
                }
                parts.Add(p);
            }
        }

        public bool IsEmpty => parts.Count == 0;

        /// <summary>Deformed world-space 2D vertices of every sprite, using the current bone transforms.</summary>
        public Snapshot Capture()
        {
            var snap = new Snapshot();
            foreach (var p in parts)
            {
                if (p.sr == null) continue;
                var world = new Vector2[p.pos.Length];
                var bonesT = p.skin != null ? p.skin.boneTransforms : null;
                bool skinned = p.weights != null && bonesT != null && p.skin.enabled && p.bind.Length == bonesT.Length && bonesT.All(b => b != null);
                if (skinned)
                {
                    var m = new Matrix4x4[bonesT.Length];
                    for (int b = 0; b < m.Length; b++) m[b] = bonesT[b].localToWorldMatrix * p.bind[b];
                    for (int v = 0; v < world.Length; v++)
                    {
                        var w = p.weights[v];
                        Vector3 x = p.pos[v];
                        Vector3 acc = Vector3.zero;
                        if (w.weight0 > 0) acc += w.weight0 * m[w.boneIndex0].MultiplyPoint3x4(x);
                        if (w.weight1 > 0) acc += w.weight1 * m[w.boneIndex1].MultiplyPoint3x4(x);
                        if (w.weight2 > 0) acc += w.weight2 * m[w.boneIndex2].MultiplyPoint3x4(x);
                        if (w.weight3 > 0) acc += w.weight3 * m[w.boneIndex3].MultiplyPoint3x4(x);
                        float sum = w.weight0 + w.weight1 + w.weight2 + w.weight3;
                        world[v] = sum > 0 ? (Vector2)(acc / sum) : (Vector2)p.sr.transform.TransformPoint(x);
                    }
                }
                else
                {
                    var l2w = p.sr.transform.localToWorldMatrix;
                    for (int v = 0; v < world.Length; v++) world[v] = l2w.MultiplyPoint3x4(p.pos[v]);
                }
                snap.meshes.Add((p.sr.sprite.texture, world, p.uv, p.tris));
            }
            return snap;
        }

        public Bounds WorldBounds()
        {
            var b = new Bounds();
            bool init = false;
            foreach (var p in parts)
            {
                if (p.sr == null) continue;
                if (!init) { b = p.sr.bounds; init = true; } else b.Encapsulate(p.sr.bounds);
            }
            return b;
        }

        Material Mat()
        {
            if (mat) return mat;
            mat = new Material(Shader.Find("UI/Default") ?? Shader.Find("Sprites/Default")) { hideFlags = HideFlags.HideAndDontSave };
            mat.SetInt("unity_GUIZTestMode", (int)CompareFunction.Always);
            return mat;
        }

        /// <summary>Draws a snapshot. toScreen maps world to window GUI coordinates. tint multiplies colour.</summary>
        public void Draw(Snapshot snap, System.Func<Vector2, Vector2> toScreen, Color tint)
        {
            if (Event.current.type != EventType.Repaint || snap == null) return;
            var m = Mat();
            foreach (var (tex, world, uv, tris) in snap.meshes)
            {
                m.mainTexture = tex;
                m.SetPass(0);
                GL.PushMatrix();
                GL.Begin(GL.TRIANGLES);
                GL.Color(tint);
                for (int i = 0; i + 2 < tris.Length; i += 3)
                    for (int k = 0; k < 3; k++)
                    {
                        int v = tris[i + k];
                        Vector2 s = toScreen(world[v]);
                        GL.TexCoord2(uv[v].x, uv[v].y);
                        GL.Vertex3(s.x, s.y, 0);
                    }
                GL.End();
                GL.PopMatrix();
            }
        }

        public void Dispose()
        {
            if (mat) Object.DestroyImmediate(mat);
        }
    }
}
