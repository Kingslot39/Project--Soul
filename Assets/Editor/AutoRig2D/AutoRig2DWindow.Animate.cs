using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.U2D;
using UnityEngine.U2D.Animation;

namespace AutoRig2D
{
    /// <summary>Animate mode: pose bones in the Scene view, key them on a dope sheet, manage clips.</summary>
    public partial class AutoRig2DWindow
    {
        enum AnimTool { Rotate, Move, IK }
        enum Ease { Smooth, Linear, EaseInOut, Constant }

        [SerializeField] GameObject animRoot;
        [SerializeField] AnimationClip clip;
        [SerializeField] float animTime;
        [SerializeField] float timelineLength = 1f;
        [SerializeField] bool autoKey = true;
        [SerializeField] AnimTool animTool = AnimTool.Rotate;
        [SerializeField] int ikChain = 2;
        [SerializeField] Ease defaultEase = Ease.Smooth;

        readonly List<Transform> animBones = new List<Transform>();
        readonly Dictionary<Transform, float> boneLength = new Dictionary<Transform, float>();
        readonly Dictionary<Transform, (Vector3 pos, Quaternion rot)> restPose = new Dictionary<Transform, (Vector3, Quaternion)>();
        readonly HashSet<Transform> animSel = new HashSet<Transform>();
        readonly HashSet<Transform> touched = new HashSet<Transform>();
        Dictionary<string, (Vector3 pos, float rotZ)> copiedPose;
        bool animActive, playing;
        double lastTick;
        Transform sceneDragBone;
        Vector3 sceneDragLast;
        Vector2 dopeScroll;

        // dope sheet drag
        Transform dopeDragBone;
        float dopeDragFrom = -1f, dopeDragTo;
        bool scrubbing;

        const string RotZ = "localEulerAnglesRaw.z", RotX = "localEulerAnglesRaw.x", RotY = "localEulerAnglesRaw.y";
        const string PosX = "m_LocalPosition.x", PosY = "m_LocalPosition.y", PosZ = "m_LocalPosition.z";

        void OnEnableAnimate()
        {
            if (mode == Mode.Animate) EnterAnimate();
        }

        void OnDisableAnimate()
        {
            if (animActive) ExitAnimate();
        }

        void OnSelectionChangeAnimate()
        {
            var t = Selection.activeTransform;
            if (t != null && animBones.Contains(t)) { animSel.Clear(); animSel.Add(t); Repaint(); SceneView.RepaintAll(); }
        }

        // ------------------------------------------------------------------ setup

        void EnterAnimate()
        {
            if (animActive) return;
            animActive = true;
            SceneView.duringSceneGui += OnSceneGUI;
            EditorApplication.update += AnimUpdate;
            if (animRoot != null) BindRoot(animRoot);
        }

        void ExitAnimate()
        {
            if (!animActive) return;
            animActive = false;
            playing = false;
            SceneView.duringSceneGui -= OnSceneGUI;
            EditorApplication.update -= AnimUpdate;
            RestoreRest();
            SceneView.RepaintAll();
        }

        void BindRoot(GameObject root)
        {
            RestoreRest();
            animRoot = root;
            animBones.Clear(); boneLength.Clear(); restPose.Clear(); animSel.Clear();
            if (root == null) return;

            var skins = root.GetComponentsInChildren<SpriteSkin>(true);
            var spriteRest = new Dictionary<Transform, (Vector3, Quaternion)>();
            foreach (var skin in skins)
            {
                var tr = skin.boneTransforms;
                Sprite spr = skin.GetComponent<SpriteRenderer>() ? skin.GetComponent<SpriteRenderer>().sprite : null;
                SpriteBone[] sb = spr != null ? spr.GetBones() : new SpriteBone[0];
                if (tr == null) continue;
                for (int i = 0; i < tr.Length; i++)
                {
                    var t = tr[i];
                    if (t == null) continue;
                    if (!animBones.Contains(t)) animBones.Add(t);
                    if (i < sb.Length && !boneLength.ContainsKey(t)) boneLength[t] = sb[i].length;
                    // Sprite bind pose is exact when the bone hangs from its stored parent (or from the skin root).
                    bool alignedParent = i < sb.Length && (sb[i].parentId >= 0 ? sb[i].parentId < tr.Length && tr[sb[i].parentId] == t.parent : t.parent == skin.transform);
                    if (alignedParent && !spriteRest.ContainsKey(t)) spriteRest[t] = (sb[i].position, sb[i].rotation);
                }
            }
            // Hierarchy order (parents first) for display.
            animBones.Sort((a, b) => string.CompareOrdinal(Path(a), Path(b)));

            foreach (var t in animBones)
            {
                if (!boneLength.ContainsKey(t))
                {
                    var child = animBones.FirstOrDefault(c => c.parent == t);
                    boneLength[t] = child != null ? Mathf.Max(0.05f, child.localPosition.magnitude) : 0.3f;
                }
                restPose[t] = PrefabUtility.GetCorrespondingObjectFromSource(t) == null && spriteRest.TryGetValue(t, out var sr) ? sr : RestOf(t);
            }

            if (clip == null || !ClipsOf(root).Contains(clip)) clip = ClipsOf(root).FirstOrDefault();
            if (clip != null) timelineLength = Mathf.Max(timelineLength, clip.length);
            SampleAt(animTime);
        }

        static int Depth(Transform t) { int d = 0; while (t.parent != null) { d++; t = t.parent; } return d; }
        string Path(Transform t) => animRoot ? AnimationUtility.CalculateTransformPath(t, animRoot.transform) : t.name;

        /// <summary>Rest pose: prefab source if this is a prefab instance, else the current transform.</summary>
        static (Vector3, Quaternion) RestOf(Transform t)
        {
            var src = PrefabUtility.GetCorrespondingObjectFromSource(t);
            if (src != null) return (src.localPosition, src.localRotation);
            return (t.localPosition, t.localRotation);
        }

        void RestoreRest()
        {
            foreach (var kv in restPose)
                if (kv.Key != null) { kv.Key.localPosition = kv.Value.pos; kv.Key.localRotation = kv.Value.rot; }
        }

        static List<AnimationClip> ClipsOf(GameObject root)
        {
            var anim = root ? root.GetComponent<Animator>() : null;
            if (anim == null || anim.runtimeAnimatorController == null) return new List<AnimationClip>();
            return anim.runtimeAnimatorController.animationClips.Where(c => c != null).Distinct().ToList();
        }

        void CreateClip()
        {
            if (animRoot == null) return;
            string folder = "Assets";
            var anim = animRoot.GetComponent<Animator>();
            if (anim != null && anim.runtimeAnimatorController != null)
                folder = System.IO.Path.GetDirectoryName(AssetDatabase.GetAssetPath(anim.runtimeAnimatorController)).Replace('\\', '/');
            else if (!string.IsNullOrEmpty(assetPath))
                folder = System.IO.Path.GetDirectoryName(assetPath).Replace('\\', '/');

            string path = EditorUtility.SaveFilePanelInProject("Clip mới", animRoot.name + "_Idle", "anim", "Lưu animation clip", folder);
            if (string.IsNullOrEmpty(path)) return;

            var newClip = new AnimationClip { frameRate = 30f };
            var settingsClip = AnimationUtility.GetAnimationClipSettings(newClip);
            settingsClip.loopTime = true;
            AnimationUtility.SetAnimationClipSettings(newClip, settingsClip);
            AssetDatabase.CreateAsset(newClip, path);

            if (anim == null) anim = Undo.AddComponent<Animator>(animRoot);
            var ctrl = anim.runtimeAnimatorController as AnimatorController;
            if (ctrl == null)
            {
                string ctrlPath = AssetDatabase.GenerateUniqueAssetPath(System.IO.Path.GetDirectoryName(path).Replace('\\', '/') + "/" + animRoot.name + ".controller");
                ctrl = AnimatorController.CreateAnimatorControllerAtPath(ctrlPath);
                Undo.RecordObject(anim, "Assign Controller");
                anim.runtimeAnimatorController = ctrl;
            }
            ctrl.AddMotion(newClip);
            AssetDatabase.SaveAssets();
            clip = newClip;
            animTime = 0;
            timelineLength = 1f;
            RestoreRest();
            SetStatus($"Đã tạo clip '{newClip.name}' và thêm vào Animator Controller.", MessageType.Info);
        }

        // ------------------------------------------------------------------ sampling / playback

        void SampleAt(float t)
        {
            if (animRoot == null) return;
            RestoreRest();
            if (clip != null) clip.SampleAnimation(animRoot, t);
            touched.Clear();
            SceneView.RepaintAll();
        }

        float FrameRate => clip != null && clip.frameRate > 0 ? clip.frameRate : 30f;
        float Snap(float t) => Mathf.Max(0f, Mathf.Round(t * FrameRate) / FrameRate);

        void AnimUpdate()
        {
            if (!playing || clip == null || animRoot == null) { lastTick = EditorApplication.timeSinceStartup; return; }
            double now = EditorApplication.timeSinceStartup;
            float dt = (float)(now - lastTick);
            lastTick = now;
            float len = Mathf.Max(clip.length, 1f / FrameRate);
            animTime += dt;
            if (animTime > len) animTime = AnimationUtility.GetAnimationClipSettings(clip).loopTime ? animTime % len : len;
            if (animTime >= len && !AnimationUtility.GetAnimationClipSettings(clip).loopTime) playing = false;
            SampleAt(animTime);
            Repaint();
        }

        // ------------------------------------------------------------------ keys

        EditorCurveBinding Bind(Transform t, string prop) => EditorCurveBinding.FloatCurve(Path(t), typeof(Transform), prop);

        static int KeyIndexAt(AnimationCurve c, float time)
        {
            for (int i = 0; i < c.length; i++) if (Mathf.Abs(c[i].time - time) < 1e-4f) return i;
            return -1;
        }

        void SetKey(AnimationCurve c, float time, float value)
        {
            int i = KeyIndexAt(c, time);
            var k = new Keyframe(time, value);
            if (i >= 0) c.MoveKey(i, k);
            else i = c.AddKey(k);
            if (i >= 0) ApplyEase(c, i, defaultEase);
        }

        static void ApplyEase(AnimationCurve c, int i, Ease ease)
        {
            switch (ease)
            {
                case Ease.Smooth:
                    AnimationUtility.SetKeyLeftTangentMode(c, i, AnimationUtility.TangentMode.ClampedAuto);
                    AnimationUtility.SetKeyRightTangentMode(c, i, AnimationUtility.TangentMode.ClampedAuto);
                    break;
                case Ease.Linear:
                    AnimationUtility.SetKeyLeftTangentMode(c, i, AnimationUtility.TangentMode.Linear);
                    AnimationUtility.SetKeyRightTangentMode(c, i, AnimationUtility.TangentMode.Linear);
                    break;
                case Ease.Constant:
                    AnimationUtility.SetKeyLeftTangentMode(c, i, AnimationUtility.TangentMode.Constant);
                    AnimationUtility.SetKeyRightTangentMode(c, i, AnimationUtility.TangentMode.Constant);
                    break;
                case Ease.EaseInOut:
                    AnimationUtility.SetKeyLeftTangentMode(c, i, AnimationUtility.TangentMode.Free);
                    AnimationUtility.SetKeyRightTangentMode(c, i, AnimationUtility.TangentMode.Free);
                    var k = c[i]; k.inTangent = 0; k.outTangent = 0; c.MoveKey(i, k);
                    break;
            }
        }

        void KeyBones(IEnumerable<Transform> which)
        {
            if (clip == null) { SetStatus("Chưa có clip — bấm \"+ Clip mới\".", MessageType.Warning); return; }
            Undo.RecordObject(clip, "Key Bones");
            float time = Snap(animTime);
            foreach (var t in which.ToList())
            {
                if (t == null) continue;
                var bz = Bind(t, RotZ);
                var cz = AnimationUtility.GetEditorCurve(clip, bz);
                bool isNew = cz == null;
                cz = cz ?? new AnimationCurve();
                float z = t.localEulerAngles.z;
                float reference = cz.length > 0 ? cz.Evaluate(time) : z;
                z += 360f * Mathf.Round((reference - z) / 360f);   // shortest path, no 359°→0° spins
                SetKey(cz, time, z);
                AnimationUtility.SetEditorCurve(clip, bz, cz);
                if (isNew)
                {
                    // Euler curves are evaluated as a triple: give X/Y a constant key too.
                    foreach (var (prop, v) in new[] { (RotX, t.localEulerAngles.x), (RotY, t.localEulerAngles.y) })
                    {
                        var b = Bind(t, prop);
                        if (AnimationUtility.GetEditorCurve(clip, b) != null) continue;
                        var c = new AnimationCurve(); SetKey(c, time, v);
                        AnimationUtility.SetEditorCurve(clip, b, c);
                    }
                }

                // Position: only for bones that were moved or already animate position.
                var bx = Bind(t, PosX);
                var cx = AnimationUtility.GetEditorCurve(clip, bx);
                bool moved = restPose.TryGetValue(t, out var rest) && (t.localPosition - rest.pos).sqrMagnitude > 1e-8f;
                if (cx != null || moved)
                {
                    foreach (var (prop, v) in new[] { (PosX, t.localPosition.x), (PosY, t.localPosition.y), (PosZ, t.localPosition.z) })
                    {
                        var b = Bind(t, prop);
                        var c = AnimationUtility.GetEditorCurve(clip, b) ?? new AnimationCurve();
                        SetKey(c, time, v);
                        AnimationUtility.SetEditorCurve(clip, b, c);
                    }
                }
            }
            timelineLength = Mathf.Max(timelineLength, clip.length);
            EditorUtility.SetDirty(clip);
            touched.Clear();
        }

        IEnumerable<EditorCurveBinding> CurvesOf(Transform t)
        {
            if (clip == null) yield break;
            string p = Path(t);
            foreach (var b in AnimationUtility.GetCurveBindings(clip))
                if (b.path == p && b.type == typeof(Transform)) yield return b;
        }

        List<float> KeyTimes(Transform t)
        {
            var set = new SortedSet<float>();
            foreach (var b in CurvesOf(t))
                foreach (var k in AnimationUtility.GetEditorCurve(clip, b).keys) set.Add(Mathf.Round(k.time * 10000f) / 10000f);
            return set.ToList();
        }

        List<float> AllKeyTimes()
        {
            var set = new SortedSet<float>();
            if (clip == null) return set.ToList();
            foreach (var b in AnimationUtility.GetCurveBindings(clip))
                foreach (var k in AnimationUtility.GetEditorCurve(clip, b).keys) set.Add(Mathf.Round(k.time * 10000f) / 10000f);
            return set.ToList();
        }

        IEnumerable<Transform> TargetBones => animSel.Count > 0 ? animSel : (IEnumerable<Transform>)animBones;

        void DeleteKeysAt(float time, IEnumerable<Transform> which)
        {
            if (clip == null) return;
            Undo.RecordObject(clip, "Delete Keys");
            foreach (var t in which)
                foreach (var b in CurvesOf(t).ToList())
                {
                    var c = AnimationUtility.GetEditorCurve(clip, b);
                    int i = KeyIndexAt(c, time);
                    if (i < 0) continue;
                    c.RemoveKey(i);
                    AnimationUtility.SetEditorCurve(clip, b, c.length > 0 ? c : null);
                }
            EditorUtility.SetDirty(clip);
            SampleAt(animTime);
        }

        void MoveKeys(Transform t, float from, float to)
        {
            if (clip == null || Mathf.Abs(from - to) < 1e-5f) return;
            Undo.RecordObject(clip, "Move Keys");
            foreach (var b in CurvesOf(t).ToList())
            {
                var c = AnimationUtility.GetEditorCurve(clip, b);
                int i = KeyIndexAt(c, from);
                if (i < 0) continue;
                var k = c[i];
                int existing = KeyIndexAt(c, to);
                if (existing >= 0 && existing != i) c.RemoveKey(existing);
                i = KeyIndexAt(c, from);
                k.time = to;
                c.MoveKey(i, k);
                AnimationUtility.SetEditorCurve(clip, b, c);
            }
            EditorUtility.SetDirty(clip);
            animTime = to;
            SampleAt(animTime);
        }

        void EaseKeysAt(float time, Ease ease)
        {
            if (clip == null) return;
            Undo.RecordObject(clip, "Ease Keys");
            foreach (var t in TargetBones)
                foreach (var b in CurvesOf(t).ToList())
                {
                    var c = AnimationUtility.GetEditorCurve(clip, b);
                    int i = KeyIndexAt(c, time);
                    if (i < 0) continue;
                    ApplyEase(c, i, ease);
                    AnimationUtility.SetEditorCurve(clip, b, c);
                }
            EditorUtility.SetDirty(clip);
            SampleAt(animTime);
        }

        // ------------------------------------------------------------------ pose tools

        void CopyPose()
        {
            copiedPose = new Dictionary<string, (Vector3, float)>();
            foreach (var t in TargetBones) copiedPose[t.name] = (t.localPosition, t.localEulerAngles.z);
            SetStatus($"Đã copy pose của {copiedPose.Count} xương.", MessageType.Info);
        }

        void PastePose(bool mirrored)
        {
            if (copiedPose == null) return;
            foreach (var t in animBones)
            {
                string src = mirrored ? (RigModel.MirrorName(t.name) ?? t.name) : t.name;
                if (!copiedPose.TryGetValue(src, out var p)) continue;
                var srcT = animBones.FirstOrDefault(x => x.name == src);
                Undo.RecordObject(t, "Paste Pose");
                if (!mirrored) { t.localPosition = p.pos; t.localEulerAngles = new Vector3(0, 0, p.rotZ); }
                else if (srcT != null && restPose.TryGetValue(srcT, out var srcRest) && restPose.TryGetValue(t, out var rest))
                {
                    // Mirror the deviation from rest: rotation flips sign, x offset flips.
                    float delta = Mathf.DeltaAngle(srcRest.rot.eulerAngles.z, p.rotZ);
                    t.localEulerAngles = new Vector3(0, 0, rest.rot.eulerAngles.z - delta);
                    Vector3 dp = p.pos - srcRest.pos;
                    t.localPosition = rest.pos + new Vector3(-dp.x, dp.y, dp.z);
                }
                touched.Add(t);
            }
            if (autoKey) KeyBones(touched.ToList());
            SceneView.RepaintAll();
        }

        void ResetToRest(IEnumerable<Transform> which)
        {
            foreach (var t in which)
            {
                if (!restPose.TryGetValue(t, out var r)) continue;
                Undo.RecordObject(t, "Reset Pose");
                t.localPosition = r.pos; t.localRotation = r.rot;
                touched.Add(t);
            }
            if (autoKey) KeyBones(touched.ToList());
            SceneView.RepaintAll();
        }

        // ------------------------------------------------------------------ panel

        void DrawAnimatePanel()
        {
            GUI.backgroundColor = new Color(0.55f, 0.75f, 1f);
            if (GUILayout.Button(new GUIContent("Mở Animation Studio (kiểu Maya)", "Cửa sổ riêng: viewport, Outliner, Channel Box, Dope Sheet, Graph Editor"), GUILayout.Height(28)))
            {
                var r = animRoot;
                if (r == null && !string.IsNullOrEmpty(assetPath))
                {
                    if (dirty) SaveRig();
                    Sprite spr = !IsCharacter && partSprites.TryGetValue(spriteName ?? "", out var s0) ? s0 : null;
                    if (IsCharacter || (spr != null && spr.GetBones().Length > 0)) r = AutoRig2DCore.CreateRiggedObject(assetPath, spr);
                }
                // Only one editor should drive the bones at a time.
                SwitchMode(Mode.Rig);
                AnimStudioWindow.OpenFor(r);
                GUI.backgroundColor = Color.white;
                GUIUtility.ExitGUI();   // layout changed mid-event (mode switch + new window)
            }
            GUI.backgroundColor = Color.white;
            GUILayout.Space(6);

            EditorGUI.BeginChangeCheck();
            var root = (GameObject)EditorGUILayout.ObjectField("Nhân vật (Scene)", animRoot, typeof(GameObject), true);
            if (EditorGUI.EndChangeCheck())
            {
                if (root != null && EditorUtility.IsPersistent(root)) SetStatus("Hãy kéo đối tượng trong Scene/Hierarchy, không phải asset.", MessageType.Warning);
                else BindRoot(root);
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Dùng object đang chọn") && Selection.activeGameObject != null)
                {
                    var go = Selection.activeGameObject;
                    var top = go.GetComponentInParent<Animator>() ? go.GetComponentInParent<Animator>().gameObject : go.transform.root.gameObject;
                    BindRoot(go.GetComponentsInChildren<SpriteSkin>(true).Length > 0 ? go : top);
                }
                using (new EditorGUI.DisabledScope(string.IsNullOrEmpty(assetPath)))
                    if (GUILayout.Button("Tạo từ asset đang rig"))
                    {
                        if (dirty) SaveRig();
                        Sprite spr = !IsCharacter && partSprites.TryGetValue(spriteName ?? "", out var s0) ? s0 : null;
                        if (!IsCharacter && (spr == null || spr.GetBones().Length == 0))
                            SetStatus("Sprite chưa có rig — lưu rig ở tab Rig trước.", MessageType.Warning);
                        else BindRoot(AutoRig2DCore.CreateRiggedObject(assetPath, spr));
                    }
            }
            if (animRoot == null)
            {
                EditorGUILayout.HelpBox("Chọn nhân vật đã rig trong Scene (có SpriteSkin), hoặc bấm \"Tạo từ asset đang rig\".", MessageType.Info);
                return;
            }
            if (animBones.Count == 0)
            {
                EditorGUILayout.HelpBox("Không tìm thấy xương (SpriteSkin) trên object này.", MessageType.Warning);
                return;
            }

            // ---- clip
            GUILayout.Space(6);
            EditorGUILayout.LabelField("Clip", EditorStyles.boldLabel);
            var clips = ClipsOf(animRoot);
            using (new EditorGUILayout.HorizontalScope())
            {
                int ci = clips.IndexOf(clip);
                int ni = EditorGUILayout.Popup(ci, clips.Select(c => c.name).ToArray());
                if (ni != ci && ni >= 0)
                {
                    clip = clips[ni]; animTime = 0; playing = false;
                    timelineLength = Mathf.Max(1f, clip.length);
                    SampleAt(0);
                }
                if (GUILayout.Button("+ Clip mới", GUILayout.Width(80))) CreateClip();
            }
            if (clip != null)
            {
                var cs = AnimationUtility.GetAnimationClipSettings(clip);
                EditorGUI.BeginChangeCheck();
                bool loop = EditorGUILayout.Toggle("Lặp (loop)", cs.loopTime);
                float fps = EditorGUILayout.FloatField("FPS", clip.frameRate);
                float len = EditorGUILayout.FloatField("Độ dài timeline (giây)", timelineLength);
                if (EditorGUI.EndChangeCheck())
                {
                    Undo.RecordObject(clip, "Clip Settings");
                    cs.loopTime = loop;
                    AnimationUtility.SetAnimationClipSettings(clip, cs);
                    clip.frameRate = Mathf.Clamp(fps, 1f, 120f);
                    timelineLength = Mathf.Max(1f / clip.frameRate, len);
                    EditorUtility.SetDirty(clip);
                }
            }

            // ---- tools
            GUILayout.Space(6);
            EditorGUILayout.LabelField("Công cụ (trong Scene view)", EditorStyles.boldLabel);
            animTool = (AnimTool)GUILayout.Toolbar((int)animTool, new[] { "Xoay", "Di chuyển", "IK" });
            if (animTool == AnimTool.IK)
                ikChain = EditorGUILayout.IntSlider(new GUIContent("Độ dài chuỗi IK", "2 = cẳng + bắp (tay/chân)"), ikChain, 2, 4);
            EditorGUILayout.HelpBox(
                animTool == AnimTool.Rotate ? "Click chọn xương trong Scene, kéo để xoay. Shift+click: chọn nhiều."
                : animTool == AnimTool.Move ? "Kéo xương để dời (thường dùng cho Hips/xương gốc)."
                : "Kéo đầu mút của xương (vd bàn tay, bàn chân) — các xương phía trên tự gập theo.",
                MessageType.None);
            autoKey = EditorGUILayout.ToggleLeft("Auto-key (tự đặt key khi thả chuột)", autoKey);
            defaultEase = (Ease)EditorGUILayout.Popup("Kiểu key mới", (int)defaultEase, new[] { "Mượt (Smooth)", "Tuyến tính", "Ease in/out", "Giật (Constant)" });

            // ---- keys
            GUILayout.Space(6);
            EditorGUILayout.LabelField($"Key @ frame {Mathf.RoundToInt(animTime * FrameRate)}", EditorStyles.boldLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button(animSel.Count > 0 ? "Key xương chọn" : "Key tất cả")) KeyBones(TargetBones);
                if (GUILayout.Button("Xoá key")) DeleteKeysAt(Snap(animTime), TargetBones);
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField("Easing key này", GUILayout.Width(100));
                if (GUILayout.Button("Mượt")) EaseKeysAt(Snap(animTime), Ease.Smooth);
                if (GUILayout.Button("Thẳng")) EaseKeysAt(Snap(animTime), Ease.Linear);
                if (GUILayout.Button("In/Out")) EaseKeysAt(Snap(animTime), Ease.EaseInOut);
                if (GUILayout.Button("Giật")) EaseKeysAt(Snap(animTime), Ease.Constant);
            }

            // ---- pose
            GUILayout.Space(6);
            EditorGUILayout.LabelField("Pose", EditorStyles.boldLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Copy")) CopyPose();
                using (new EditorGUI.DisabledScope(copiedPose == null))
                {
                    if (GUILayout.Button("Paste")) PastePose(false);
                    if (GUILayout.Button("Paste lật L↔R")) PastePose(true);
                }
            }
            if (GUILayout.Button(animSel.Count > 0 ? "Đưa xương chọn về tư thế gốc" : "Đưa tất cả về tư thế gốc")) ResetToRest(TargetBones.ToList());

            GUILayout.Space(6);
            if (GUILayout.Button("Mở Animation window (chỉnh đường cong)"))
            {
                Selection.activeGameObject = animRoot;
                EditorApplication.ExecuteMenuItem("Window/Animation/Animation");
            }
        }

        // ------------------------------------------------------------------ dope sheet (right side of the window)

        void DrawAnimateViewport(Rect view)
        {
            EditorGUI.DrawRect(view, new Color(0.17f, 0.17f, 0.17f));
            if (animRoot == null || animBones.Count == 0)
            {
                GUI.Label(new Rect(view.x + 20, view.y + 20, view.width - 40, 40),
                    "Chọn nhân vật đã rig ở bảng bên trái. Tư thế được chỉnh trực tiếp trong Scene view.", EditorStyles.wordWrappedLabel);
                return;
            }

            const float nameW = 150f, rowH = 18f, rulerH = 24f, toolbarH = 28f;
            Event e = Event.current;

            // transport bar
            var bar = new Rect(view.x, view.y, view.width, toolbarH);
            EditorGUI.DrawRect(bar, new Color(0.13f, 0.13f, 0.13f));
            GUILayout.BeginArea(new Rect(bar.x + 6, bar.y + 4, bar.width - 12, bar.height - 6));
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("|◀", GUILayout.Width(32))) { playing = false; animTime = 0; SampleAt(0); }
                if (GUILayout.Button("◀◆", GUILayout.Width(36))) JumpKey(-1);
                if (GUILayout.Button(playing ? "❚❚" : "▶", GUILayout.Width(36)))
                {
                    playing = !playing && clip != null;
                    lastTick = EditorApplication.timeSinceStartup;
                }
                if (GUILayout.Button("◆▶", GUILayout.Width(36))) JumpKey(1);
                GUILayout.Space(10);
                GUILayout.Label(clip != null ? $"{clip.name} · frame {Mathf.RoundToInt(animTime * FrameRate)} · {animTime:0.00}s" : "(chưa có clip)", EditorStyles.boldLabel);
                GUILayout.FlexibleSpace();
                GUILayout.Label($"{animBones.Count} xương", EditorStyles.miniLabel);
            }
            GUILayout.EndArea();

            float total = Mathf.Max(timelineLength, clip != null ? clip.length : 0f, 1f / FrameRate);
            var ruler = new Rect(view.x + nameW, view.y + toolbarH, view.width - nameW - 10, rulerH);
            float TimeToX(float t) => ruler.x + t / total * ruler.width;
            float XToTime(float x) => Mathf.Clamp01((x - ruler.x) / ruler.width) * total;

            // ruler
            EditorGUI.DrawRect(new Rect(view.x, ruler.y, view.width, rulerH), new Color(0.2f, 0.2f, 0.2f));
            int frames = Mathf.CeilToInt(total * FrameRate);
            int step = Mathf.Max(1, Mathf.CeilToInt(frames / (ruler.width / 40f)));
            var mini = new GUIStyle(EditorStyles.miniLabel) { normal = { textColor = new Color(0.8f, 0.8f, 0.8f) } };
            for (int f = 0; f <= frames; f++)
            {
                float x = TimeToX(f / FrameRate);
                bool major = f % step == 0;
                EditorGUI.DrawRect(new Rect(x, ruler.yMax - (major ? 10 : 4), 1, major ? 10 : 4), new Color(0.6f, 0.6f, 0.6f));
                if (major) GUI.Label(new Rect(x + 2, ruler.y, 40, 14), f.ToString(), mini);
            }

            // rows
            var rowsRect = new Rect(view.x, ruler.yMax, view.width, view.height - toolbarH - rulerH);
            float contentH = animBones.Count * rowH;
            dopeScroll = GUI.BeginScrollView(rowsRect, dopeScroll, new Rect(0, 0, rowsRect.width - 16, contentH));
            for (int i = 0; i < animBones.Count; i++)
            {
                var t = animBones[i];
                var row = new Rect(0, i * rowH, rowsRect.width, rowH);
                bool sel = animSel.Contains(t);
                EditorGUI.DrawRect(row, sel ? new Color(0.24f, 0.37f, 0.6f, 0.6f) : (i % 2 == 0 ? new Color(0.19f, 0.19f, 0.19f) : new Color(0.21f, 0.21f, 0.21f)));
                int depth = Depth(t) - Depth(animRoot.transform) - 1;
                var nameRect = new Rect(4 + Mathf.Max(0, depth) * 8, row.y, nameW - 8 - Mathf.Max(0, depth) * 8, rowH);
                if (GUI.Button(nameRect, t.name, EditorStyles.label))
                {
                    if (!e.shift) animSel.Clear();
                    if (!animSel.Add(t)) animSel.Remove(t);
                    SceneView.RepaintAll();
                }
                foreach (float kt in KeyTimes(t))
                {
                    float x = TimeToX(kt) - view.x;
                    var kr = new Rect(x - 5, row.y + 3, 10, 12);
                    bool dragging = dopeDragBone == t && Mathf.Abs(dopeDragFrom - kt) < 1e-4f;
                    if (dragging) x = TimeToX(dopeDragTo) - view.x;
                    DrawDiamond(new Vector2(x, row.y + rowH * 0.5f), dragging ? Color.yellow : Mathf.Abs(kt - animTime) < 0.5f / FrameRate ? new Color(1f, 0.75f, 0.2f) : new Color(0.85f, 0.85f, 0.85f));
                    if (e.type == EventType.MouseDown && e.button == 0 && kr.Contains(e.mousePosition))
                    {
                        dopeDragBone = t; dopeDragFrom = kt; dopeDragTo = kt;
                        animTime = kt; SampleAt(kt);
                        e.Use();
                    }
                    if (e.type == EventType.ContextClick && kr.Contains(e.mousePosition))
                    {
                        var menu = new GenericMenu();
                        Transform tt = t; float time = kt;
                        menu.AddItem(new GUIContent("Xoá key"), false, () => DeleteKeysAt(time, new[] { tt }));
                        menu.AddItem(new GUIContent("Easing/Mượt"), false, () => { animTime = time; animSel.Clear(); animSel.Add(tt); EaseKeysAt(time, Ease.Smooth); });
                        menu.AddItem(new GUIContent("Easing/Tuyến tính"), false, () => { animTime = time; animSel.Clear(); animSel.Add(tt); EaseKeysAt(time, Ease.Linear); });
                        menu.AddItem(new GUIContent("Easing/Ease in-out"), false, () => { animTime = time; animSel.Clear(); animSel.Add(tt); EaseKeysAt(time, Ease.EaseInOut); });
                        menu.AddItem(new GUIContent("Easing/Giật (Constant)"), false, () => { animTime = time; animSel.Clear(); animSel.Add(tt); EaseKeysAt(time, Ease.Constant); });
                        menu.ShowAsContext();
                        e.Use();
                    }
                }
            }
            GUI.EndScrollView();

            // key drag (outside the scroll view so it keeps working when the mouse leaves the row)
            if (dopeDragBone != null)
            {
                if (e.type == EventType.MouseDrag) { dopeDragTo = Snap(XToTime(e.mousePosition.x)); e.Use(); Repaint(); }
                if (e.type == EventType.MouseUp)
                {
                    MoveKeys(dopeDragBone, dopeDragFrom, dopeDragTo);
                    dopeDragBone = null; dopeDragFrom = -1;
                    e.Use();
                }
            }

            // playhead + scrubbing on the ruler
            float px = TimeToX(animTime);
            EditorGUI.DrawRect(new Rect(px, ruler.y, 1.5f, view.yMax - ruler.y), new Color(1f, 0.3f, 0.3f));
            if (e.type == EventType.MouseDown && e.button == 0 && ruler.Contains(e.mousePosition)) { scrubbing = true; playing = false; }
            if (scrubbing && (e.type == EventType.MouseDown || e.type == EventType.MouseDrag))
            {
                animTime = Snap(XToTime(e.mousePosition.x));
                SampleAt(animTime);
                e.Use(); Repaint();
            }
            if (scrubbing && e.type == EventType.MouseUp) { scrubbing = false; e.Use(); }

            if (e.type == EventType.KeyDown && e.keyCode == KeyCode.K) { KeyBones(TargetBones); e.Use(); Repaint(); }
        }

        static void DrawDiamond(Vector2 c, Color col)
        {
            Handles.BeginGUI();
            Handles.color = new Color(0, 0, 0, 0.8f);
            Handles.DrawAAConvexPolygon(c + new Vector2(0, -6.5f), c + new Vector2(6.5f, 0), c + new Vector2(0, 6.5f), c + new Vector2(-6.5f, 0));
            Handles.color = col;
            Handles.DrawAAConvexPolygon(c + new Vector2(0, -5), c + new Vector2(5, 0), c + new Vector2(0, 5), c + new Vector2(-5, 0));
            Handles.EndGUI();
        }

        void JumpKey(int dir)
        {
            var times = AllKeyTimes();
            if (times.Count == 0) return;
            float cur = animTime;
            float? next = dir > 0 ? times.Where(t => t > cur + 1e-4f).Cast<float?>().FirstOrDefault()
                                  : times.Where(t => t < cur - 1e-4f).Cast<float?>().LastOrDefault();
            if (next == null) return;
            playing = false;
            animTime = next.Value;
            SampleAt(animTime);
        }

        // ------------------------------------------------------------------ scene view

        Vector3 Tip(Transform t)
        {
            float len = boneLength.TryGetValue(t, out var l) ? l : 0.3f;
            return t.position + t.right * len * Mathf.Abs(t.lossyScale.x);
        }

        static Vector3 MouseWorld(Vector2 guiPos, float z)
        {
            Ray r = HandleUtility.GUIPointToWorldRay(guiPos);
            var plane = new Plane(Vector3.forward, new Vector3(0, 0, z));
            return plane.Raycast(r, out float d) ? r.GetPoint(d) : r.origin;
        }

        void OnSceneGUI(SceneView sv)
        {
            if (mode != Mode.Animate || animRoot == null || animBones.Count == 0) return;
            if (animBones.Any(b => b == null)) { BindRoot(animRoot); return; }
            int id = GUIUtility.GetControlID(FocusType.Passive);
            Event e = Event.current;

            // draw
            if (e.type == EventType.Repaint)
            {
                foreach (var t in animBones)
                {
                    Vector3 a = t.position, c = Tip(t);
                    Vector3 dir = c - a;
                    float len = dir.magnitude;
                    if (len < 1e-5f) continue;
                    Vector3 n = Vector3.Cross(dir, Vector3.forward).normalized * Mathf.Min(len * 0.12f, HandleUtility.GetHandleSize(a) * 0.08f);
                    Vector3 mid = a + dir * 0.2f;
                    bool sel = animSel.Contains(t);
                    Handles.color = sel ? new Color(1f, 0.75f, 0.2f, 0.95f) : new Color(0.3f, 0.8f, 1f, 0.7f);
                    Handles.DrawAAConvexPolygon(a, mid + n, c, mid - n);
                    Handles.color = new Color(0, 0, 0, 0.7f);
                    Handles.DrawAAPolyLine(2f, a, mid + n, c, mid - n, a);
                    if (animTool == AnimTool.IK && sel)
                    {
                        Handles.color = Color.yellow;
                        Handles.DrawWireDisc(c, Vector3.forward, HandleUtility.GetHandleSize(c) * 0.08f);
                    }
                }
            }

            // picking: register our distance so clicks near bones come to us, not to scene selection.
            if (e.type == EventType.Layout)
            {
                float best = float.MaxValue;
                foreach (var t in animBones)
                    best = Mathf.Min(best, HandleUtility.DistanceToLine(t.position, Tip(t)));
                HandleUtility.AddControl(id, best);
            }

            switch (e.GetTypeForControl(id))
            {
                case EventType.MouseDown when e.button == 0 && !e.alt && HandleUtility.nearestControl == id:
                {
                    Transform hit = null; float bd = float.MaxValue;
                    foreach (var t in animBones)
                    {
                        float d = HandleUtility.DistanceToLine(t.position, Tip(t));
                        if (animTool == AnimTool.IK) d = Mathf.Min(d, HandleUtility.DistanceToCircle(Tip(t), 0f) - 2f);
                        if (d < bd) { bd = d; hit = t; }
                    }
                    if (hit == null) break;
                    if (e.shift) { if (!animSel.Add(hit)) animSel.Remove(hit); }
                    else if (!animSel.Contains(hit)) { animSel.Clear(); animSel.Add(hit); }
                    sceneDragBone = hit;
                    sceneDragLast = MouseWorld(e.mousePosition, hit.position.z);
                    playing = false;
                    GUIUtility.hotControl = id;
                    e.Use();
                    Repaint();
                    break;
                }
                case EventType.MouseDrag when GUIUtility.hotControl == id && sceneDragBone != null:
                {
                    Vector3 m = MouseWorld(e.mousePosition, sceneDragBone.position.z);
                    switch (animTool)
                    {
                        case AnimTool.Rotate:
                            foreach (var t in animSel.Count > 0 ? animSel.ToList() : new List<Transform> { sceneDragBone })
                            {
                                Vector3 pivot = sceneDragBone.position;
                                float a0 = Mathf.Atan2(sceneDragLast.y - pivot.y, sceneDragLast.x - pivot.x) * Mathf.Rad2Deg;
                                float a1 = Mathf.Atan2(m.y - pivot.y, m.x - pivot.x) * Mathf.Rad2Deg;
                                Undo.RecordObject(t, "Rotate Bone");
                                t.Rotate(0, 0, Mathf.DeltaAngle(a0, a1), Space.World);
                                touched.Add(t);
                            }
                            break;
                        case AnimTool.Move:
                            foreach (var t in animSel.Count > 0 ? animSel.ToList() : new List<Transform> { sceneDragBone })
                            {
                                Undo.RecordObject(t, "Move Bone");
                                t.position += m - sceneDragLast;
                                touched.Add(t);
                            }
                            break;
                        case AnimTool.IK:
                            SolveIK(sceneDragBone, m);
                            break;
                    }
                    sceneDragLast = m;
                    e.Use();
                    Repaint();
                    break;
                }
                case EventType.MouseUp when GUIUtility.hotControl == id:
                    GUIUtility.hotControl = 0;
                    sceneDragBone = null;
                    if (autoKey && touched.Count > 0) KeyBones(touched.ToList());
                    e.Use();
                    Repaint();
                    break;
            }
        }

        /// <summary>CCD IK: the chain is the end bone plus up to (ikChain-1) parents that are bones.</summary>
        void SolveIK(Transform end, Vector3 target)
        {
            var chain = new List<Transform> { end };
            var p = end.parent;
            while (chain.Count < ikChain && p != null && animBones.Contains(p)) { chain.Add(p); p = p.parent; }
            foreach (var t in chain) Undo.RecordObject(t, "IK");
            for (int iter = 0; iter < 20; iter++)
            {
                foreach (var j in chain)
                {
                    Vector3 eff = Tip(end);
                    Vector3 pivot = j.position;
                    float a0 = Mathf.Atan2(eff.y - pivot.y, eff.x - pivot.x) * Mathf.Rad2Deg;
                    float a1 = Mathf.Atan2(target.y - pivot.y, target.x - pivot.x) * Mathf.Rad2Deg;
                    j.Rotate(0, 0, Mathf.DeltaAngle(a0, a1), Space.World);
                }
                if ((Tip(end) - target).sqrMagnitude < 1e-6f) break;
            }
            foreach (var t in chain) touched.Add(t);
        }
    }
}
