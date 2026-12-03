using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.U2D;
using UnityEngine.U2D.Animation;

namespace AutoRig2D
{
    /// <summary>Animatable channel of a 2D bone.</summary>
    public enum Channel { RotZ, PosX, PosY }

    public enum TangentPreset { Auto, Spline, Linear, Flat, Stepped }

    /// <summary>
    /// Everything the animation editor needs about one rigged character: its bones, rest pose,
    /// the clip being edited and helpers to sample / key / edit curves. Plain object, owned by a window.
    /// </summary>
    [Serializable]
    public class AnimSession
    {
        public GameObject root;
        public AnimationClip clip;
        public float time;

        [NonSerialized] public List<Transform> bones = new List<Transform>();
        [NonSerialized] public Dictionary<Transform, float> length = new Dictionary<Transform, float>();
        [NonSerialized] public Dictionary<Transform, (Vector3 pos, Quaternion rot)> rest = new Dictionary<Transform, (Vector3, Quaternion)>();
        [NonSerialized] public int version;   // bumped whenever the clip changes (for caches)

        public static readonly Channel[] AllChannels = { Channel.RotZ, Channel.PosX, Channel.PosY };

        public static string Prop(Channel c) => c == Channel.RotZ ? "localEulerAnglesRaw.z" : c == Channel.PosX ? "m_LocalPosition.x" : "m_LocalPosition.y";
        public static string Label(Channel c) => c == Channel.RotZ ? "Rotate Z" : c == Channel.PosX ? "Translate X" : "Translate Y";
        public static Color ChannelColor(Channel c) => c == Channel.RotZ ? new Color(0.35f, 0.65f, 1f) : c == Channel.PosX ? new Color(1f, 0.35f, 0.35f) : new Color(0.4f, 0.9f, 0.4f);

        public bool Valid => root != null && bones.Count > 0 && bones.All(b => b != null);
        public float FrameRate => clip != null && clip.frameRate > 0 ? clip.frameRate : 30f;
        public float SnapTime(float t) => Mathf.Max(0f, Mathf.Round(t * FrameRate) / FrameRate);
        public int Frame => Mathf.RoundToInt(time * FrameRate);

        // ------------------------------------------------------------------ binding

        public void Bind(GameObject go)
        {
            RestoreRest();
            root = go;
            bones.Clear(); length.Clear(); rest.Clear();
            version++;
            if (go == null) return;

            var restWorld = new Dictionary<Transform, Matrix4x4>();
            foreach (var skin in go.GetComponentsInChildren<SpriteSkin>(true))
            {
                var tr = skin.boneTransforms;
                var sr = skin.GetComponent<SpriteRenderer>();
                if (tr == null || sr == null || sr.sprite == null) continue;
                SpriteBone[] sb = sr.sprite.GetBones();
                var bind = sr.sprite.GetBindPoses();
                for (int i = 0; i < tr.Length; i++)
                {
                    var t = tr[i];
                    if (t == null) continue;
                    if (!bones.Contains(t)) bones.Add(t);
                    if (i < sb.Length && !length.ContainsKey(t)) length[t] = sb[i].length;
                    // Bind pose gives the bone's rest matrix in sprite space: world = renderer * bind^-1.
                    if (i < bind.Length && !restWorld.ContainsKey(t))
                        restWorld[t] = sr.transform.localToWorldMatrix * bind[i].inverse;
                }
            }
            bones.Sort((a, b) => string.CompareOrdinal(Path(a), Path(b)));

            foreach (var t in bones)
            {
                if (!length.ContainsKey(t))
                {
                    var child = bones.FirstOrDefault(c => c.parent == t);
                    length[t] = child != null ? Mathf.Max(0.05f, child.localPosition.magnitude) : 0.3f;
                }
                rest[t] = RestOf(t, restWorld);
            }
            if (clip == null || !Clips().Contains(clip)) clip = Clips().FirstOrDefault();
        }

        /// <summary>Rest local transform: from bind poses when available, else prefab source, else current.</summary>
        static (Vector3, Quaternion) RestOf(Transform t, Dictionary<Transform, Matrix4x4> restWorld)
        {
            if (restWorld.TryGetValue(t, out var w))
            {
                Matrix4x4 parentW = t.parent == null ? Matrix4x4.identity
                    : restWorld.TryGetValue(t.parent, out var pw) ? pw : t.parent.localToWorldMatrix;
                Matrix4x4 local = parentW.inverse * w;
                Vector3 pos = local.GetColumn(3);
                Vector3 right = local.GetColumn(0);
                float ang = Mathf.Atan2(right.y, right.x) * Mathf.Rad2Deg;
                return (new Vector3(pos.x, pos.y, t.localPosition.z), Quaternion.Euler(0, 0, ang));
            }
            var src = PrefabUtility.GetCorrespondingObjectFromSource(t);
            if (src != null) return (src.localPosition, src.localRotation);
            return (t.localPosition, t.localRotation);
        }

        public string Path(Transform t) => root ? AnimationUtility.CalculateTransformPath(t, root.transform) : t.name;

        public int Depth(Transform t)
        {
            int d = 0;
            while (t != null && t != root.transform) { d++; t = t.parent; }
            return d;
        }

        public Vector3 Tip(Transform t)
        {
            float len = length.TryGetValue(t, out var l) ? l : 0.3f;
            return t.position + t.right * len * Mathf.Abs(t.lossyScale.x);
        }

        // ------------------------------------------------------------------ clips

        public List<AnimationClip> Clips()
        {
            var anim = root ? root.GetComponent<Animator>() : null;
            if (anim == null || anim.runtimeAnimatorController == null) return new List<AnimationClip>();
            return anim.runtimeAnimatorController.animationClips.Where(c => c != null).Distinct().ToList();
        }

        public AnimationClip CreateClip(string defaultFolder)
        {
            if (root == null) return null;
            var anim = root.GetComponent<Animator>();
            string folder = defaultFolder ?? "Assets";
            if (anim != null && anim.runtimeAnimatorController != null)
                folder = System.IO.Path.GetDirectoryName(AssetDatabase.GetAssetPath(anim.runtimeAnimatorController)).Replace('\\', '/');
            string path = EditorUtility.SaveFilePanelInProject("Clip mới", root.name + "_Anim", "anim", "Lưu animation clip", folder);
            if (string.IsNullOrEmpty(path)) return null;

            var c = new AnimationClip { frameRate = 30f };
            var s = AnimationUtility.GetAnimationClipSettings(c);
            s.loopTime = true;
            AnimationUtility.SetAnimationClipSettings(c, s);
            AssetDatabase.CreateAsset(c, path);

            if (anim == null) anim = Undo.AddComponent<Animator>(root);
            var ctrl = anim.runtimeAnimatorController as AnimatorController;
            if (ctrl == null)
            {
                string ctrlPath = AssetDatabase.GenerateUniqueAssetPath(System.IO.Path.GetDirectoryName(path).Replace('\\', '/') + "/" + root.name + ".controller");
                ctrl = AnimatorController.CreateAnimatorControllerAtPath(ctrlPath);
                Undo.RecordObject(anim, "Assign Controller");
                anim.runtimeAnimatorController = ctrl;
            }
            ctrl.AddMotion(c);
            AssetDatabase.SaveAssets();
            clip = c;
            time = 0;
            version++;
            Sample();
            return c;
        }

        public bool Loop
        {
            get => clip != null && AnimationUtility.GetAnimationClipSettings(clip).loopTime;
            set
            {
                if (clip == null) return;
                Undo.RecordObject(clip, "Loop");
                var s = AnimationUtility.GetAnimationClipSettings(clip);
                s.loopTime = value;
                AnimationUtility.SetAnimationClipSettings(clip, s);
                EditorUtility.SetDirty(clip);
            }
        }

        // ------------------------------------------------------------------ pose

        public void RestoreRest()
        {
            foreach (var kv in rest)
                if (kv.Key != null) { kv.Key.localPosition = kv.Value.pos; kv.Key.localRotation = kv.Value.rot; }
        }

        public void Sample() => Sample(time);

        public void Sample(float t)
        {
            if (root == null) return;
            RestoreRest();
            if (clip != null) clip.SampleAnimation(root, t);
        }

        public float GetValue(Transform t, Channel c)
        {
            switch (c)
            {
                case Channel.RotZ: return t.localEulerAngles.z;
                case Channel.PosX: return t.localPosition.x;
                default: return t.localPosition.y;
            }
        }

        public void SetValue(Transform t, Channel c, float v)
        {
            Undo.RecordObject(t, "Edit Channel");
            switch (c)
            {
                case Channel.RotZ: var e = t.localEulerAngles; t.localEulerAngles = new Vector3(e.x, e.y, v); break;
                case Channel.PosX: t.localPosition = new Vector3(v, t.localPosition.y, t.localPosition.z); break;
                default: t.localPosition = new Vector3(t.localPosition.x, v, t.localPosition.z); break;
            }
        }

        public bool MovedFromRest(Transform t)
            => rest.TryGetValue(t, out var r) && ((Vector2)(t.localPosition - r.pos)).sqrMagnitude > 1e-8f;

        // ------------------------------------------------------------------ curves

        public EditorCurveBinding Binding(Transform t, Channel c) => EditorCurveBinding.FloatCurve(Path(t), typeof(Transform), Prop(c));

        public AnimationCurve GetCurve(Transform t, Channel c)
            => clip == null ? null : AnimationUtility.GetEditorCurve(clip, Binding(t, c));

        public void SetCurve(Transform t, Channel c, AnimationCurve curve)
        {
            if (clip == null) return;
            AnimationUtility.SetEditorCurve(clip, Binding(t, c), curve != null && curve.length > 0 ? curve : null);
            version++;
        }

        public bool HasCurve(Transform t, Channel c) => GetCurve(t, c) != null;

        public static int KeyIndexAt(AnimationCurve c, float time)
        {
            if (c == null) return -1;
            for (int i = 0; i < c.length; i++) if (Mathf.Abs(c[i].time - time) < 1e-4f) return i;
            return -1;
        }

        public bool HasKeyAt(Transform t, Channel c, float time) => KeyIndexAt(GetCurve(t, c), time) >= 0;

        public bool AnyKeyAt(Transform t, float time) => AllChannels.Any(c => HasKeyAt(t, c, time));

        public static void ApplyTangent(AnimationCurve c, int i, TangentPreset p)
        {
            AnimationUtility.TangentMode mode;
            switch (p)
            {
                case TangentPreset.Spline: mode = AnimationUtility.TangentMode.Auto; break;
                case TangentPreset.Linear: mode = AnimationUtility.TangentMode.Linear; break;
                case TangentPreset.Stepped: mode = AnimationUtility.TangentMode.Constant; break;
                case TangentPreset.Flat: mode = AnimationUtility.TangentMode.Free; break;
                default: mode = AnimationUtility.TangentMode.ClampedAuto; break;
            }
            AnimationUtility.SetKeyBroken(c, i, false);
            AnimationUtility.SetKeyLeftTangentMode(c, i, mode);
            AnimationUtility.SetKeyRightTangentMode(c, i, mode);
            if (p == TangentPreset.Flat) { var k = c[i]; k.inTangent = 0; k.outTangent = 0; c.MoveKey(i, k); }
        }

        /// <summary>Keys the given channels of the given bones at the current time with their current values.</summary>
        public void Key(IEnumerable<Transform> which, IEnumerable<Channel> channels, TangentPreset tangent)
        {
            if (clip == null) return;
            Undo.RecordObject(clip, "Set Key");
            float tm = SnapTime(time);
            foreach (var t in which.ToList())
            {
                if (t == null) continue;
                foreach (var c in channels)
                {
                    var curve = GetCurve(t, c);
                    bool isNew = curve == null;
                    curve = curve ?? new AnimationCurve();
                    float v = GetValue(t, c);
                    if (c == Channel.RotZ)
                    {
                        float reference = curve.length > 0 ? curve.Evaluate(tm) : v;
                        v += 360f * Mathf.Round((reference - v) / 360f); // shortest path: no 359°→0° spins
                    }
                    int i = KeyIndexAt(curve, tm);
                    var k = new Keyframe(tm, v);
                    if (i >= 0) curve.MoveKey(i, k); else i = curve.AddKey(k);
                    if (i >= 0) ApplyTangent(curve, i, tangent);
                    SetCurve(t, c, curve);

                    if (isNew)
                    {
                        // Companion curves Unity expects for euler / position triples.
                        var extras = c == Channel.RotZ
                            ? new[] { ("localEulerAnglesRaw.x", t.localEulerAngles.x), ("localEulerAnglesRaw.y", t.localEulerAngles.y) }
                            : new[] { ("m_LocalPosition.z", t.localPosition.z) };
                        foreach (var (prop, val) in extras)
                        {
                            var b = EditorCurveBinding.FloatCurve(Path(t), typeof(Transform), prop);
                            if (AnimationUtility.GetEditorCurve(clip, b) != null) continue;
                            AnimationUtility.SetEditorCurve(clip, b, AnimationCurve.Constant(tm, tm, val));
                        }
                    }
                }
            }
            EditorUtility.SetDirty(clip);
        }

        /// <summary>Default channels to key for a bone: rotation always, position when moved or already animated.</summary>
        public IEnumerable<Channel> DefaultChannels(Transform t)
        {
            yield return Channel.RotZ;
            if (MovedFromRest(t) || HasCurve(t, Channel.PosX) || HasCurve(t, Channel.PosY))
            {
                yield return Channel.PosX;
                yield return Channel.PosY;
            }
        }

        public void KeyDefault(IEnumerable<Transform> which, TangentPreset tangent)
        {
            foreach (var t in which.ToList()) Key(new[] { t }, DefaultChannels(t).ToList(), tangent);
        }

        public SortedSet<float> KeyTimes(Transform t)
        {
            var set = new SortedSet<float>();
            foreach (var c in AllChannels)
            {
                var curve = GetCurve(t, c);
                if (curve == null) continue;
                foreach (var k in curve.keys) set.Add(Mathf.Round(k.time * 10000f) / 10000f);
            }
            return set;
        }

        public SortedSet<float> KeyTimes(IEnumerable<Transform> which)
        {
            var set = new SortedSet<float>();
            foreach (var t in which) set.UnionWith(KeyTimes(t));
            return set;
        }

        public void DeleteKeysAt(Transform t, float tm)
        {
            foreach (var c in AllChannels)
            {
                var curve = GetCurve(t, c);
                int i = KeyIndexAt(curve, tm);
                if (i < 0) continue;
                curve.RemoveKey(i);
                SetCurve(t, c, curve);
            }
        }

        /// <summary>Moves all channel keys of bone t at time 'from' to 'to' (replacing keys already there).</summary>
        public void MoveKeys(Transform t, float from, float to)
        {
            if (Mathf.Abs(from - to) < 1e-5f) return;
            foreach (var c in AllChannels)
            {
                var curve = GetCurve(t, c);
                int i = KeyIndexAt(curve, from);
                if (i < 0) continue;
                var k = curve[i];
                curve.RemoveKey(i);
                int j = KeyIndexAt(curve, to);
                if (j >= 0) curve.RemoveKey(j);
                k.time = to;
                curve.AddKey(k);
                SetCurve(t, c, curve);
            }
        }

        public float ClipEnd => clip != null ? Mathf.Max(clip.length, 1f / FrameRate) : 1f;
    }
}
