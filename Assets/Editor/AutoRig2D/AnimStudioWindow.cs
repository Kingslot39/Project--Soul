using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.U2D.Animation;

namespace AutoRig2D
{
    /// <summary>
    /// Maya-style animation editor for rigged 2D characters.
    /// Layout: toolbar · outliner | viewport | channel box · dope sheet / graph editor · time slider.
    /// Hotkeys (viewport/panels focused): Q select, W move, E rotate, T IK, S set key, F frame,
    /// , / . previous / next key, Alt+, / Alt+. previous / next frame, Space play, Delete delete keys.
    /// </summary>
    public partial class AnimStudioWindow : EditorWindow
    {
        enum VTool { Select, Move, Rotate, IK }
        enum BottomTab { DopeSheet, Graph }

        [SerializeField] AnimSession session = new AnimSession();
        [SerializeField] VTool vtool = VTool.Rotate;
        [SerializeField] BottomTab bottomTab = BottomTab.DopeSheet;
        [SerializeField] bool autoKey = true;
        [SerializeField] TangentPreset defaultTangent = TangentPreset.Auto;
        [SerializeField] int ikChain = 2;
        [SerializeField] bool ghosts;
        [SerializeField] int ghostCount = 2, ghostStep = 3;
        [SerializeField] float bottomHeight = 250f;
        [SerializeField] int playStart, playEnd = 30;
        [SerializeField] float viewStart, viewEnd = 1.1f;   // seconds, shared by dope sheet / graph / time slider

        readonly HashSet<Transform> sel = new HashSet<Transform>();
        Transform primary;
        readonly CharacterRenderer drawer = new CharacterRenderer();
        CharacterRenderer.Snapshot liveSnap;
        readonly List<(CharacterRenderer.Snapshot snap, int offset)> ghostSnaps = new List<(CharacterRenderer.Snapshot, int)>();
        int ghostVersion = -1; float ghostTime = -1;

        // viewport camera
        Vector2 camCenter;
        float camPPU = 200f;
        bool framedOnce;

        // playback
        bool playing;
        double lastTick;

        // interaction
        enum VDrag { None, Pan, Box, Rotate, MoveFree, MoveX, MoveY, IK, Splitter, Scrub }
        VDrag vdrag;
        Vector2 dragStartMouse, lastMouse;
        Vector3 dragLastWorld;
        readonly HashSet<Transform> touched = new HashSet<Transform>();
        float rotateAccum;
        Vector2 outlinerScroll, channelScroll;

        const float ToolbarH = 26f, TimeSliderH = 50f, OutlinerW = 180f, ChannelW = 240f, TabsH = 22f, SplitterH = 5f;

        [MenuItem("Tools/Auto Rig 2D Animation Studio")]
        public static AnimStudioWindow Open()
        {
            var w = GetWindow<AnimStudioWindow>("Animation Studio");
            w.minSize = new Vector2(900, 560);
            if (!w.session.Valid && Selection.activeGameObject != null && !EditorUtility.IsPersistent(Selection.activeGameObject))
                w.BindRoot(PickRoot(Selection.activeGameObject));
            return w;
        }

        public static void OpenFor(GameObject root)
        {
            var w = Open();
            if (root != null) w.BindRoot(root);
        }

        static GameObject PickRoot(GameObject go)
        {
            var anim = go.GetComponentInParent<Animator>();
            if (anim != null) return anim.gameObject;
            if (go.GetComponentsInChildren<SpriteSkin>(true).Length > 0) return go;
            var skin = go.GetComponentInParent<SpriteSkin>();
            return skin != null ? skin.transform.root.gameObject : go;
        }

        void OnEnable()
        {
            wantsMouseMove = true;
            Undo.undoRedoPerformed += OnUndoRedo;
            EditorApplication.update += Tick;
            if (session.root != null) BindRoot(session.root, keepClip: true);
        }

        void OnDisable()
        {
            Undo.undoRedoPerformed -= OnUndoRedo;
            EditorApplication.update -= Tick;
            session.RestoreRest();
            drawer.Dispose();
            SceneView.RepaintAll();
        }

        void OnUndoRedo()
        {
            if (!session.Valid) return;
            session.version++;
            session.Sample();
            RefreshLive(true);
            Repaint();
        }

        void BindRoot(GameObject root, bool keepClip = false)
        {
            var keep = session.clip;
            session.Bind(root);
            if (keepClip && keep != null && session.Clips().Contains(keep)) session.clip = keep;
            drawer.Bind(root);
            sel.Clear(); primary = null;
            framedOnce = false;
            if (session.clip != null) ResetRanges();
            session.Sample();
            RefreshLive(true);
            Repaint();
        }

        /// <summary>
        /// Rebuilds the rig mesh of every sprite asset used by the character with bone-region splitting
        /// (parts that touch in the drawing stop dragging each other), keeping bones and animation.
        /// </summary>
        void FixStuckMesh()
        {
            var assets = session.root.GetComponentsInChildren<SpriteRenderer>(true)
                .Where(r => r.sprite != null)
                .Select(r =>
                {
                    string path = AssetDatabase.GetAssetPath(r.sprite);
                    return (path, name: AutoRig2DCore.IsPsd(path) ? null : r.sprite.name);
                })
                .Where(a => !string.IsNullOrEmpty(a.path))
                .Distinct().ToList();
            if (assets.Count == 0) { ShowNotification(new GUIContent("Không tìm thấy sprite asset")); return; }

            if (!EditorUtility.DisplayDialog("Sửa dính",
                    "Tạo lại lưới và trọng số cho " + string.Join(", ", assets.Select(a => a.name ?? System.IO.Path.GetFileName(a.path))) +
                    ".\n\nMỗi xương sẽ có vùng lưới riêng, chỉ nối nhau quanh khớp. Xương và animation giữ nguyên; trọng số tô tay (nếu có) sẽ bị thay.",
                    "Tạo lại", "Huỷ"))
                return;

            var settings = new RigSettings { splitByBones = true };
            var report = new List<string>();
            var root = session.root;
            session.RestoreRest();
            try
            {
                for (int i = 0; i < assets.Count; i++)
                {
                    var (path, sprName) = assets[i];
                    EditorUtility.DisplayProgressBar("Sửa dính", sprName ?? path, (float)i / assets.Count);
                    var target = AutoRig2DCore.Load(path, sprName, settings.alphaThreshold, out string err);
                    if (target == null) { report.Add($"{sprName ?? path}: {err}"); continue; }
                    if (!AutoRig2DCore.LoadExisting(target, out var bones, out _)) { report.Add($"{sprName ?? path}: chưa có xương"); continue; }
                    if (!target.isCharacter)
                    {
                        // The scene object's SpriteSkin maps bones by index: the order must not change.
                        var spr = AssetDatabase.LoadAllAssetsAtPath(path).OfType<Sprite>().FirstOrDefault(s => s.name == sprName);
                        var stored = spr != null ? UnityEngine.U2D.SpriteDataAccessExtensions.GetBones(spr).Select(b => b.name).ToList() : null;
                        if (stored != null && !stored.SequenceEqual(bones.Select(b => b.name)))
                        { report.Add($"{sprName}: thứ tự xương khác — hãy dùng \"Tạo lại lưới\" ở tab Rig"); continue; }
                    }
                    var parts = AutoRig2DCore.BuildParts(target, settings, bones);
                    AutoRig2DCore.AutoWeights(parts, bones, settings, target.isCharacter);
                    AutoRig2DCore.Apply(target, bones, parts, out string msg);
                    report.Add(msg);
                }
            }
            finally { EditorUtility.ClearProgressBar(); }

            BindRoot(root, keepClip: true);   // re-read the re-imported sprite meshes
            Debug.Log("[Auto Rig 2D] Sửa dính:\n" + string.Join("\n", report));
            ShowNotification(new GUIContent("Đã tạo lại lưới tách vùng"));
        }

        void ResetRanges()
        {
            playStart = 0;
            playEnd = Mathf.Max(1, Mathf.RoundToInt(session.ClipEnd * session.FrameRate));
            viewStart = -2f / session.FrameRate;
            viewEnd = Mathf.Max(session.ClipEnd, 1f) + 4f / session.FrameRate;
        }

        // ------------------------------------------------------------------ time

        void SetTime(float t, bool snap = true)
        {
            session.time = snap ? session.SnapTime(t) : Mathf.Max(0, t);
            session.Sample();
            RefreshLive(true);
            Repaint();
            SceneView.RepaintAll();
        }

        void Tick()
        {
            if (!playing || !session.Valid) { lastTick = EditorApplication.timeSinceStartup; return; }
            double now = EditorApplication.timeSinceStartup;
            float dt = (float)(now - lastTick);
            lastTick = now;
            float start = playStart / session.FrameRate, end = Mathf.Max(playEnd / session.FrameRate, start + 1f / session.FrameRate);
            float t = session.time + dt;
            if (t > end) t = start + (t - end) % (end - start);
            if (t < start) t = start;
            session.time = t;
            session.Sample();
            RefreshLive(false);
            Repaint();
        }

        /// <summary>Recomputes the deformed character (and ghosts when needed) from the current transforms.</summary>
        void RefreshLive(bool ghostsToo)
        {
            if (!session.Valid) { liveSnap = null; return; }
            liveSnap = drawer.Capture();
            if (ghostsToo && ghosts && !playing) RebuildGhosts();
        }

        void RebuildGhosts()
        {
            if (ghostVersion == session.version && Mathf.Approximately(ghostTime, session.time) && ghostSnaps.Count == ghostCount * 2) return;
            ghostSnaps.Clear();
            if (session.clip == null) return;
            // Save the live pose (may contain un-keyed edits) and restore it afterwards.
            var saved = session.bones.ToDictionary(b => b, b => (b.localPosition, b.localRotation));
            for (int k = -ghostCount; k <= ghostCount; k++)
            {
                if (k == 0) continue;
                float gt = session.time + k * ghostStep / session.FrameRate;
                if (gt < 0) continue;
                session.Sample(gt);
                ghostSnaps.Add((drawer.Capture(), k));
            }
            foreach (var kv in saved) { kv.Key.localPosition = kv.Value.localPosition; kv.Key.localRotation = kv.Value.localRotation; }
            ghostVersion = session.version; ghostTime = session.time;
        }

        void AfterClipEdit()
        {
            session.version++;
            RefreshLive(true);
            Repaint();
        }

        // ------------------------------------------------------------------ selection

        void Select(Transform t, bool additive)
        {
            if (!additive) sel.Clear();
            if (t == null) { primary = null; return; }
            if (additive && sel.Contains(t)) { sel.Remove(t); if (primary == t) primary = sel.FirstOrDefault(); }
            else { sel.Add(t); primary = t; }
        }

        IEnumerable<Transform> SelOrAll => sel.Count > 0 ? sel : (IEnumerable<Transform>)session.bones;

        void SetKeySelected()
        {
            if (session.clip == null) { ShowNotification(new GUIContent("Chưa có clip — bấm \"+ Clip\"")); return; }
            session.KeyDefault(SelOrAll, defaultTangent);
            AfterClipEdit();
        }

        // ------------------------------------------------------------------ GUI root

        void OnGUI()
        {
            Rect full = new Rect(0, 0, position.width, position.height);
            Rect toolbar = new Rect(0, 0, full.width, ToolbarH);
            float bottomTop = full.height - TimeSliderH - bottomHeight;
            Rect middle = new Rect(0, ToolbarH, full.width, bottomTop - ToolbarH - SplitterH);
            Rect splitter = new Rect(0, middle.yMax, full.width, SplitterH);
            Rect bottom = new Rect(0, splitter.yMax, full.width, bottomHeight);
            Rect timeSlider = new Rect(0, bottom.yMax, full.width, TimeSliderH);

            if (!session.Valid)
            {
                DrawToolbar(toolbar);
                DrawEmpty(new Rect(0, ToolbarH, full.width, full.height - ToolbarH));
                return;
            }

            Rect outliner = new Rect(0, middle.y, OutlinerW, middle.height);
            Rect channel = new Rect(middle.xMax - ChannelW, middle.y, ChannelW, middle.height);
            Rect viewport = new Rect(outliner.xMax, middle.y, channel.x - outliner.xMax, middle.height);

            HandleHotkeys();
            DrawViewport(viewport);   // first, so panels drawn later cover any GL overflow
            DrawOutliner(outliner);
            DrawChannelBox(channel);
            DrawSplitter(splitter);
            DrawBottom(bottom);
            DrawTimeSlider(timeSlider);
            DrawToolbar(toolbar);
        }

        void DrawEmpty(Rect r)
        {
            EditorGUI.DrawRect(r, new Color(0.18f, 0.18f, 0.18f));
            GUILayout.BeginArea(new Rect(r.center.x - 230, r.center.y - 70, 460, 160));
            GUILayout.Label("Animation Studio", EditorStyles.boldLabel);
            GUILayout.Label("Chọn một nhân vật đã rig trong Scene (có SpriteSkin) rồi bấm nút dưới, hoặc kéo nó vào ô \"Nhân vật\" trên thanh công cụ.", EditorStyles.wordWrappedLabel);
            GUILayout.Space(8);
            if (GUILayout.Button("Dùng object đang chọn trong Scene", GUILayout.Height(28)))
            {
                var go = Selection.activeGameObject;
                if (go == null || EditorUtility.IsPersistent(go)) ShowNotification(new GUIContent("Chọn nhân vật trong Scene/Hierarchy trước"));
                else BindRoot(PickRoot(go));
            }
            GUILayout.EndArea();
        }

        // ------------------------------------------------------------------ toolbar

        void DrawToolbar(Rect r)
        {
            GUILayout.BeginArea(r, EditorStyles.toolbar);
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUI.BeginChangeCheck();
                var go = (GameObject)EditorGUILayout.ObjectField(session.root, typeof(GameObject), true, GUILayout.Width(150));
                if (EditorGUI.EndChangeCheck())
                {
                    if (go != null && EditorUtility.IsPersistent(go)) ShowNotification(new GUIContent("Hãy chọn object trong Scene, không phải asset"));
                    else BindRoot(go);
                }
                if (session.Valid) DrawToolbarControls();
                GUILayout.FlexibleSpace();
                if (session.Valid && GUILayout.Button(new GUIContent("Sửa dính", "Tạo lại lưới tách vùng theo xương cho nhân vật này (giữ xương và animation)"), EditorStyles.toolbarButton))
                {
                    FixStuckMesh();
                    GUIUtility.ExitGUI();
                }
                if (session.Valid && GUILayout.Button(new GUIContent("Animation window", "Mở cửa sổ Animation gốc của Unity"), EditorStyles.toolbarButton))
                {
                    Selection.activeGameObject = session.root;
                    EditorApplication.ExecuteMenuItem("Window/Animation/Animation");
                }
            }
            GUILayout.EndArea();
        }

        void DrawToolbarControls()
        {
            {

                // clip
                var clips = session.Clips();
                int ci = clips.IndexOf(session.clip);
                int ni = EditorGUILayout.Popup(ci, clips.Select(c => c.name).ToArray(), EditorStyles.toolbarPopup, GUILayout.Width(130));
                if (ni != ci && ni >= 0)
                {
                    session.clip = clips[ni]; session.time = 0; playing = false;
                    session.version++;
                    ResetRanges(); session.Sample(); RefreshLive(true);
                }
                if (GUILayout.Button("+ Clip", EditorStyles.toolbarButton, GUILayout.Width(48)))
                {
                    if (session.CreateClip(null) != null) { ResetRanges(); RefreshLive(true); }
                }
                if (session.clip != null)
                {
                    EditorGUI.BeginChangeCheck();
                    bool loop = GUILayout.Toggle(session.Loop, "Loop", EditorStyles.toolbarButton, GUILayout.Width(40));
                    if (EditorGUI.EndChangeCheck()) session.Loop = loop;
                    GUILayout.Label("FPS", GUILayout.Width(26));
                    EditorGUI.BeginChangeCheck();
                    float fps = EditorGUILayout.DelayedFloatField(session.clip.frameRate, EditorStyles.toolbarTextField, GUILayout.Width(32));
                    if (EditorGUI.EndChangeCheck()) { Undo.RecordObject(session.clip, "FPS"); session.clip.frameRate = Mathf.Clamp(fps, 1, 120); EditorUtility.SetDirty(session.clip); }
                }

                GUILayout.Space(8);
                vtool = (VTool)GUILayout.Toolbar((int)vtool, new[]
                {
                    new GUIContent("Q Chọn", "Chọn xương (click / kéo khung)"),
                    new GUIContent("W Dời", "Di chuyển xương (mũi tên đỏ = X, xanh = Y)"),
                    new GUIContent("E Xoay", "Xoay xương quanh khớp"),
                    new GUIContent("T IK", "Kéo đầu mút: các xương phía trên tự gập theo"),
                }, EditorStyles.toolbarButton, GUILayout.Width(240));
                if (vtool == VTool.IK)
                {
                    GUILayout.Label("chuỗi", GUILayout.Width(34));
                    ikChain = EditorGUILayout.IntSlider(ikChain, 2, 4, GUILayout.Width(90));
                }

                GUILayout.Space(8);
                var prevBg = GUI.backgroundColor;
                if (autoKey) GUI.backgroundColor = new Color(1f, 0.4f, 0.4f);
                autoKey = GUILayout.Toggle(autoKey, new GUIContent("● Auto-key", "Tự đặt key khi thả chuột sau khi chỉnh"), EditorStyles.toolbarButton, GUILayout.Width(76));
                GUI.backgroundColor = prevBg;
                defaultTangent = (TangentPreset)EditorGUILayout.Popup((int)defaultTangent, new[] { "Key: Auto", "Key: Spline", "Key: Linear", "Key: Flat", "Key: Stepped" }, EditorStyles.toolbarPopup, GUILayout.Width(92));

                GUILayout.Space(8);
                EditorGUI.BeginChangeCheck();
                ghosts = GUILayout.Toggle(ghosts, new GUIContent("Ghost", "Hiện bóng mờ các frame trước (đỏ) và sau (xanh)"), EditorStyles.toolbarButton, GUILayout.Width(46));
                if (ghosts)
                {
                    ghostCount = EditorGUILayout.IntPopup(ghostCount, new[] { "1", "2", "3" }, new[] { 1, 2, 3 }, EditorStyles.toolbarPopup, GUILayout.Width(32));
                    GUILayout.Label("cách", GUILayout.Width(28));
                    ghostStep = Mathf.Clamp(EditorGUILayout.IntField(ghostStep, EditorStyles.toolbarTextField, GUILayout.Width(26)), 1, 30);
                }
                if (EditorGUI.EndChangeCheck()) { ghostVersion = -1; RefreshLive(true); }

            }
        }

        // ------------------------------------------------------------------ outliner

        void DrawOutliner(Rect r)
        {
            EditorGUI.DrawRect(r, new Color(0.2f, 0.2f, 0.2f));
            GUI.Label(new Rect(r.x + 6, r.y + 2, r.width, 18), "Outliner", EditorStyles.boldLabel);
            var list = new Rect(r.x, r.y + 20, r.width, r.height - 20);
            const float rowH = 18f;
            outlinerScroll = GUI.BeginScrollView(list, outlinerScroll, new Rect(0, 0, r.width - 16, session.bones.Count * rowH + 4));
            var e = Event.current;
            float tKey = session.SnapTime(session.time);
            for (int i = 0; i < session.bones.Count; i++)
            {
                var t = session.bones[i];
                var row = new Rect(0, i * rowH, r.width, rowH);
                if (sel.Contains(t)) EditorGUI.DrawRect(row, t == primary ? new Color(0.3f, 0.5f, 0.85f, 0.8f) : new Color(0.25f, 0.4f, 0.65f, 0.6f));
                int depth = Mathf.Max(0, session.Depth(t) - 1);
                bool keyed = session.AnyKeyAt(t, tKey);
                if (keyed) EditorGUI.DrawRect(new Rect(4 + depth * 10, row.y + 6, 6, 6), new Color(1f, 0.35f, 0.35f));
                GUI.Label(new Rect(14 + depth * 10, row.y, row.width - 14 - depth * 10, rowH), t.name);
                if (e.type == EventType.MouseDown && e.button == 0 && row.Contains(e.mousePosition))
                {
                    Select(t, e.shift || e.control || e.command);
                    e.Use(); Repaint();
                }
            }
            GUI.EndScrollView();
        }

        // ------------------------------------------------------------------ channel box

        void DrawChannelBox(Rect r)
        {
            EditorGUI.DrawRect(r, new Color(0.2f, 0.2f, 0.2f));
            GUILayout.BeginArea(new Rect(r.x + 6, r.y + 2, r.width - 12, r.height - 4));
            channelScroll = GUILayout.BeginScrollView(channelScroll);
            GUILayout.Label("Channel Box", EditorStyles.boldLabel);
            if (primary == null)
            {
                EditorGUILayout.HelpBox("Chọn một xương (click trong khung xem hoặc Outliner).", MessageType.None);
            }
            else
            {
                GUILayout.Label(primary.name + (sel.Count > 1 ? $"  (+{sel.Count - 1})" : ""), EditorStyles.miniBoldLabel);
                float tKey = session.SnapTime(session.time);
                foreach (var c in AnimSession.AllChannels)
                {
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        bool keyedNow = session.HasKeyAt(primary, c, tKey);
                        bool animated = session.HasCurve(primary, c);
                        var lr = GUILayoutUtility.GetRect(new GUIContent(AnimSession.Label(c)), EditorStyles.label, GUILayout.Width(80));
                        GUI.Label(lr, AnimSession.Label(c));
                        if (Event.current.type == EventType.ContextClick && lr.Contains(Event.current.mousePosition))
                        { ChannelMenu(c); Event.current.Use(); }

                        var prev = GUI.backgroundColor;
                        if (keyedNow) GUI.backgroundColor = new Color(1f, 0.35f, 0.35f);
                        else if (animated) GUI.backgroundColor = new Color(1f, 0.7f, 0.7f);
                        EditorGUI.BeginChangeCheck();
                        float v = EditorGUILayout.FloatField(session.GetValue(primary, c));
                        GUI.backgroundColor = prev;
                        if (EditorGUI.EndChangeCheck())
                        {
                            foreach (var t in sel) session.SetValue(t, c, v);
                            if (autoKey && session.clip != null) { session.Key(sel, new[] { c }, defaultTangent); AfterClipEdit(); }
                            else RefreshLive(false);
                        }
                        if (GUILayout.Button(new GUIContent("◆", "Key kênh này"), EditorStyles.miniButton, GUILayout.Width(22)))
                        { session.Key(sel, new[] { c }, defaultTangent); AfterClipEdit(); }
                    }
                }
                GUILayout.Label("Đỏ = có key ở frame này · hồng = kênh có animation", EditorStyles.miniLabel);

                GUILayout.Space(6);
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button(new GUIContent("Set Key (S)", "Key xoay + (vị trí nếu đã dời)"))) SetKeySelected();
                    if (GUILayout.Button("Xoá key")) { DeleteKeysAtCurrent(sel); }
                }
                if (GUILayout.Button("Về tư thế gốc"))
                {
                    foreach (var t in sel)
                    {
                        if (!session.rest.TryGetValue(t, out var rp)) continue;
                        Undo.RecordObject(t, "Reset Pose");
                        t.localPosition = rp.pos; t.localRotation = rp.rot;
                        touched.Add(t);
                    }
                    CommitTouched();
                }
            }

            GUILayout.Space(10);
            GUILayout.Label("Phím tắt", EditorStyles.boldLabel);
            GUILayout.Label("Q/W/E/T: chọn · dời · xoay · IK\nS: set key   Delete: xoá key chọn\n, / . : key trước / sau\nAlt+, / Alt+. : frame trước / sau\nSpace: phát / dừng   F: khung vừa\nChuột giữa: pan · cuộn: zoom", EditorStyles.wordWrappedMiniLabel);
            GUILayout.EndScrollView();
            GUILayout.EndArea();
        }

        void ChannelMenu(Channel c)
        {
            var m = new GenericMenu();
            m.AddItem(new GUIContent("Key kênh đã chọn"), false, () => { session.Key(sel, new[] { c }, defaultTangent); AfterClipEdit(); });
            m.AddItem(new GUIContent("Xoá key ở frame này"), false, () =>
            {
                Undo.RecordObject(session.clip, "Delete Key");
                foreach (var t in sel)
                {
                    var curve = session.GetCurve(t, c);
                    int i = AnimSession.KeyIndexAt(curve, session.SnapTime(session.time));
                    if (i >= 0) { curve.RemoveKey(i); session.SetCurve(t, c, curve); }
                }
                session.Sample(); AfterClipEdit();
            });
            m.AddItem(new GUIContent("Xoá toàn bộ animation của kênh"), false, () =>
            {
                Undo.RecordObject(session.clip, "Break Connection");
                foreach (var t in sel) session.SetCurve(t, c, null);
                session.Sample(); AfterClipEdit();
            });
            m.ShowAsContext();
        }

        void DeleteKeysAtCurrent(IEnumerable<Transform> which)
        {
            if (session.clip == null) return;
            Undo.RecordObject(session.clip, "Delete Keys");
            float tm = session.SnapTime(session.time);
            foreach (var t in which.ToList()) session.DeleteKeysAt(t, tm);
            session.Sample();
            AfterClipEdit();
        }

        void CommitTouched()
        {
            if (autoKey && session.clip != null && touched.Count > 0)
            {
                session.KeyDefault(touched.ToList(), defaultTangent);
                session.version++;
            }
            touched.Clear();
            RefreshLive(true);
            Repaint();
        }

        // ------------------------------------------------------------------ splitter

        void DrawSplitter(Rect r)
        {
            EditorGUI.DrawRect(r, new Color(0.1f, 0.1f, 0.1f));
            EditorGUIUtility.AddCursorRect(r, MouseCursor.ResizeVertical);
            var e = Event.current;
            if (e.type == EventType.MouseDown && r.Contains(e.mousePosition)) { vdrag = VDrag.Splitter; e.Use(); }
            if (vdrag == VDrag.Splitter)
            {
                if (e.type == EventType.MouseDrag)
                {
                    bottomHeight = Mathf.Clamp(bottomHeight - e.delta.y, 120f, position.height - ToolbarH - TimeSliderH - 160f);
                    e.Use(); Repaint();
                }
                if (e.type == EventType.MouseUp) { vdrag = VDrag.None; e.Use(); }
            }
        }

        // ------------------------------------------------------------------ hotkeys

        void HandleHotkeys()
        {
            var e = Event.current;
            if (e.type != EventType.KeyDown || EditorGUIUtility.editingTextField) return;
            switch (e.keyCode)
            {
                case KeyCode.Q: vtool = VTool.Select; break;
                case KeyCode.W: vtool = VTool.Move; break;
                case KeyCode.E: vtool = VTool.Rotate; break;
                case KeyCode.T: vtool = VTool.IK; break;
                case KeyCode.S: SetKeySelected(); break;
                case KeyCode.Space:
                    playing = !playing && session.clip != null;
                    lastTick = EditorApplication.timeSinceStartup;
                    if (!playing) SetTime(session.time);
                    break;
                case KeyCode.Comma:
                    if (e.alt) StepFrame(-1); else JumpKey(-1);
                    break;
                case KeyCode.Period:
                    if (e.alt) StepFrame(1); else JumpKey(1);
                    break;
                case KeyCode.F: FrameFocused(); break;
                case KeyCode.Delete:
                case KeyCode.Backspace:
                    DeleteSelectedKeys(); break;
                default: return;
            }
            e.Use();
            Repaint();
        }

        void StepFrame(int d)
        {
            playing = false;
            SetTime(session.time + d / session.FrameRate);
        }

        void JumpKey(int dir)
        {
            var times = session.KeyTimes(SelOrAll).ToList();
            if (times.Count == 0) return;
            float cur = session.time;
            var next = dir > 0 ? times.Where(t => t > cur + 1e-4f).Cast<float?>().FirstOrDefault()
                               : times.Where(t => t < cur - 1e-4f).Cast<float?>().LastOrDefault();
            if (next == null) return;
            playing = false;
            SetTime(next.Value);
        }

        void FrameFocused()
        {
            if (focusedPanel == Panel.Graph) FrameGraph();
            else if (focusedPanel == Panel.Dope) FrameTime();
            else FrameViewport(sel.Count > 0);
        }

        enum Panel { Viewport, Dope, Graph }
        Panel focusedPanel = Panel.Viewport;

        // ------------------------------------------------------------------ viewport

        Rect vpRect;
        Vector2 W2S(Vector2 w) => new Vector2(vpRect.center.x + (w.x - camCenter.x) * camPPU, vpRect.center.y - (w.y - camCenter.y) * camPPU);
        Vector2 S2W(Vector2 s) => new Vector2(camCenter.x + (s.x - vpRect.center.x) / camPPU, camCenter.y - (s.y - vpRect.center.y) / camPPU);

        void FrameViewport(bool selectedOnly)
        {
            Bounds b;
            if (selectedOnly && sel.Count > 0)
            {
                b = new Bounds(sel.First().position, Vector3.zero);
                foreach (var t in sel) { b.Encapsulate(t.position); b.Encapsulate(session.Tip(t)); }
                b.Expand(0.5f);
            }
            else b = drawer.WorldBounds();
            if (b.size.sqrMagnitude < 1e-6f) return;
            camCenter = b.center;
            camPPU = Mathf.Min(vpRect.width / Mathf.Max(0.01f, b.size.x), vpRect.height / Mathf.Max(0.01f, b.size.y)) * 0.85f;
        }

        void DrawViewport(Rect r)
        {
            vpRect = r;
            var e = Event.current;
            if (!framedOnce && r.width > 10 && e.type == EventType.Repaint) { FrameViewport(false); framedOnce = true; }
            if (e.type == EventType.MouseDown && r.Contains(e.mousePosition)) focusedPanel = Panel.Viewport;

            if (e.type == EventType.Repaint)
            {
                EditorGUI.DrawRect(r, new Color(0.27f, 0.29f, 0.32f));
                DrawGrid(r);
                if (ghosts)
                    foreach (var (snap, off) in ghostSnaps)
                    {
                        float a = 0.32f / Mathf.Abs(off);
                        drawer.Draw(snap, W2S, off < 0 ? new Color(1f, 0.45f, 0.45f, a) : new Color(0.45f, 1f, 0.55f, a));
                    }
                if (liveSnap == null) RefreshLive(false);
                drawer.Draw(liveSnap, W2S, Color.white);
                DrawBones();
                DrawGizmo();
                if (vdrag == VDrag.Box) DrawBox(dragStartMouse, e.mousePosition);
                var info = $"{session.root.name} · frame {session.Frame}" + (session.clip == null ? " · (chưa có clip — bấm + Clip)" : "") + (playing ? " · ▶" : "");
                GUI.Label(new Rect(r.x + 8, r.y + 6, r.width - 16, 18), info, EditorStyles.whiteBoldLabel);
            }
            ViewportInput(r);
        }

        void DrawGrid(Rect r)
        {
            Handles.BeginGUI();
            Vector2 w0 = S2W(new Vector2(r.xMin, r.yMax)), w1 = S2W(new Vector2(r.xMax, r.yMin));
            float step = 1f;
            while (step * camPPU < 40f) step *= 2f;
            while (step * camPPU > 160f) step *= 0.5f;
            Handles.color = new Color(1, 1, 1, 0.06f);
            for (float x = Mathf.Floor(w0.x / step) * step; x <= w1.x; x += step)
            {
                var a = W2S(new Vector2(x, 0));
                Handles.DrawLine(new Vector3(a.x, r.yMin), new Vector3(a.x, r.yMax));
            }
            for (float y = Mathf.Floor(w0.y / step) * step; y <= w1.y; y += step)
            {
                var a = W2S(new Vector2(0, y));
                Handles.DrawLine(new Vector3(r.xMin, a.y), new Vector3(r.xMax, a.y));
            }
            Handles.color = new Color(1, 1, 1, 0.18f);
            var o = W2S(Vector2.zero);
            if (o.y > r.yMin && o.y < r.yMax) Handles.DrawLine(new Vector3(r.xMin, o.y), new Vector3(r.xMax, o.y));
            Handles.EndGUI();
        }

        void DrawBones()
        {
            Handles.BeginGUI();
            foreach (var t in session.bones)
            {
                Vector2 a = W2S(t.position), c = W2S(session.Tip(t));
                Vector2 dir = c - a;
                float len = dir.magnitude;
                if (len < 1f) continue;
                Vector2 n = new Vector2(-dir.y, dir.x) / len;
                float w = Mathf.Clamp(len * 0.12f, 3f, 10f);
                Vector2 mid = a + dir * 0.2f;
                bool s = sel.Contains(t);
                Handles.color = s ? (t == primary ? new Color(1f, 0.85f, 0.2f, 0.95f) : new Color(1f, 0.65f, 0.2f, 0.9f)) : new Color(0.35f, 0.75f, 1f, 0.6f);
                Handles.DrawAAConvexPolygon(a, mid + n * w, c, mid - n * w);
                Handles.color = new Color(0, 0, 0, 0.7f);
                Handles.DrawAAPolyLine(1.5f, a, mid + n * w, c, mid - n * w, a);
                if (vtool == VTool.IK && s)
                {
                    Handles.color = Color.yellow;
                    Handles.DrawWireDisc(c, Vector3.forward, 7f);
                }
            }
            Handles.EndGUI();
        }

        const float GizmoR = 60f, ArrowLen = 70f;

        void DrawGizmo()
        {
            if (primary == null) return;
            Vector2 p = W2S(primary.position);
            Handles.BeginGUI();
            if (vtool == VTool.Rotate)
            {
                Handles.color = new Color(0.3f, 0.6f, 1f, vdrag == VDrag.Rotate ? 1f : 0.8f);
                Handles.DrawWireDisc(p, Vector3.forward, GizmoR, 2.5f);
                if (vdrag == VDrag.Rotate)
                {
                    Handles.color = new Color(1f, 0.85f, 0.2f, 0.25f);
                    Vector2 from = (dragStartMouse - p).normalized;
                    Handles.DrawSolidArc(p, Vector3.back, from, rotateAccum, GizmoR);
                    GUI.Label(new Rect(p.x + GizmoR + 6, p.y - 10, 80, 18), $"{rotateAccum:0.0}°", EditorStyles.whiteBoldLabel);
                }
            }
            else if (vtool == VTool.Move)
            {
                Handles.color = vdrag == VDrag.MoveX ? Color.yellow : new Color(1f, 0.3f, 0.3f);
                Handles.DrawAAPolyLine(3f, p, p + new Vector2(ArrowLen, 0));
                Handles.DrawAAConvexPolygon(p + new Vector2(ArrowLen + 12, 0), p + new Vector2(ArrowLen, -6), p + new Vector2(ArrowLen, 6));
                Handles.color = vdrag == VDrag.MoveY ? Color.yellow : new Color(0.35f, 0.95f, 0.35f);
                Handles.DrawAAPolyLine(3f, p, p + new Vector2(0, -ArrowLen));
                Handles.DrawAAConvexPolygon(p + new Vector2(0, -ArrowLen - 12), p + new Vector2(-6, -ArrowLen), p + new Vector2(6, -ArrowLen));
                Handles.color = vdrag == VDrag.MoveFree ? Color.yellow : new Color(1f, 1f, 0.6f, 0.9f);
                Handles.DrawAAConvexPolygon(p + new Vector2(-6, -6), p + new Vector2(6, -6), p + new Vector2(6, 6), p + new Vector2(-6, 6));
            }
            Handles.EndGUI();
        }

        static void DrawBox(Vector2 a, Vector2 b)
        {
            var r = Rect.MinMaxRect(Mathf.Min(a.x, b.x), Mathf.Min(a.y, b.y), Mathf.Max(a.x, b.x), Mathf.Max(a.y, b.y));
            EditorGUI.DrawRect(r, new Color(0.4f, 0.6f, 1f, 0.15f));
            Handles.BeginGUI();
            Handles.color = new Color(0.5f, 0.7f, 1f, 0.9f);
            Handles.DrawPolyLine(new Vector3(r.xMin, r.yMin), new Vector3(r.xMax, r.yMin), new Vector3(r.xMax, r.yMax), new Vector3(r.xMin, r.yMax), new Vector3(r.xMin, r.yMin));
            Handles.EndGUI();
        }

        static float DistToSegment(Vector2 p, Vector2 a, Vector2 b)
        {
            Vector2 ab = b - a;
            float t = ab.sqrMagnitude < 1e-6f ? 0f : Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude);
            return Vector2.Distance(p, a + ab * t);
        }

        Transform PickBone(Vector2 mouse, bool preferTips)
        {
            Transform best = null; float bd = 9f;
            foreach (var t in session.bones)
            {
                Vector2 a = W2S(t.position), c = W2S(session.Tip(t));
                float d = DistToSegment(mouse, a, c);
                if (preferTips) d = Mathf.Min(d, Vector2.Distance(mouse, c) - 3f);
                if (d < bd) { bd = d; best = t; }
            }
            return best;
        }

        void ViewportInput(Rect r)
        {
            var e = Event.current;
            bool inside = r.Contains(e.mousePosition);
            bool ours = vdrag != VDrag.None && vdrag != VDrag.Splitter && vdrag != VDrag.Scrub;
            if (!inside && !ours) return;

            switch (e.type)
            {
                case EventType.ScrollWheel when inside:
                {
                    Vector2 before = S2W(e.mousePosition);
                    camPPU = Mathf.Clamp(camPPU * (e.delta.y > 0 ? 0.9f : 1.1f), 5f, 20000f);
                    Vector2 after = S2W(e.mousePosition);
                    camCenter += before - after;
                    e.Use(); Repaint();
                    break;
                }
                case EventType.MouseDown when inside:
                {
                    playing = false;
                    lastMouse = dragStartMouse = e.mousePosition;
                    if (e.button == 2 || (e.button == 0 && e.alt)) { vdrag = VDrag.Pan; e.Use(); break; }
                    if (e.button != 0) break;

                    // gizmo first
                    if (primary != null && vtool == VTool.Move)
                    {
                        Vector2 p = W2S(primary.position);
                        if (Rect.MinMaxRect(p.x - 8, p.y - 8, p.x + 8, p.y + 8).Contains(e.mousePosition)) vdrag = VDrag.MoveFree;
                        else if (DistToSegment(e.mousePosition, p, p + new Vector2(ArrowLen + 12, 0)) < 7) vdrag = VDrag.MoveX;
                        else if (DistToSegment(e.mousePosition, p, p + new Vector2(0, -ArrowLen - 12)) < 7) vdrag = VDrag.MoveY;
                    }
                    if (primary != null && vtool == VTool.Rotate && Mathf.Abs(Vector2.Distance(e.mousePosition, W2S(primary.position)) - GizmoR) < 7)
                        vdrag = VDrag.Rotate;

                    if (vdrag == VDrag.None)
                    {
                        var hit = PickBone(e.mousePosition, vtool == VTool.IK);
                        if (hit == null)
                        {
                            if (!e.shift) Select(null, false);
                            vdrag = VDrag.Box;
                        }
                        else
                        {
                            if (e.shift || e.control) Select(hit, true);
                            else if (!sel.Contains(hit)) Select(hit, false);
                            else primary = hit;
                            vdrag = vtool == VTool.Rotate ? VDrag.Rotate : vtool == VTool.Move ? VDrag.MoveFree : vtool == VTool.IK ? VDrag.IK : VDrag.None;
                        }
                    }
                    if (vdrag == VDrag.Rotate || vdrag == VDrag.MoveFree || vdrag == VDrag.MoveX || vdrag == VDrag.MoveY || vdrag == VDrag.IK)
                    {
                        rotateAccum = 0;
                        dragLastWorld = S2W(e.mousePosition);
                        foreach (var t in sel) Undo.RecordObject(t, "Pose");
                    }
                    e.Use(); Repaint();
                    break;
                }
                case EventType.MouseDrag when vdrag != VDrag.None:
                {
                    Vector3 wNow = S2W(e.mousePosition);
                    switch (vdrag)
                    {
                        case VDrag.Pan:
                            camCenter -= new Vector2(e.delta.x, -e.delta.y) / camPPU;
                            break;
                        case VDrag.Rotate when primary != null:
                        {
                            Vector2 pv = primary.position;
                            float a0 = Mathf.Atan2(dragLastWorld.y - pv.y, dragLastWorld.x - pv.x) * Mathf.Rad2Deg;
                            float a1 = Mathf.Atan2(wNow.y - pv.y, wNow.x - pv.x) * Mathf.Rad2Deg;
                            float d = Mathf.DeltaAngle(a0, a1);
                            if (e.control) d = Mathf.Round((rotateAccum + d) / 15f) * 15f - rotateAccum;   // Ctrl: snap 15°
                            rotateAccum += d;
                            foreach (var t in sel) { Undo.RecordObject(t, "Rotate"); t.Rotate(0, 0, d, Space.World); touched.Add(t); }
                            break;
                        }
                        case VDrag.MoveFree:
                        case VDrag.MoveX:
                        case VDrag.MoveY:
                        {
                            Vector3 d = wNow - dragLastWorld;
                            if (vdrag == VDrag.MoveX) d.y = 0;
                            if (vdrag == VDrag.MoveY) d.x = 0;
                            d.z = 0;
                            foreach (var t in sel) { Undo.RecordObject(t, "Move"); t.position += d; touched.Add(t); }
                            break;
                        }
                        case VDrag.IK when primary != null:
                            SolveIK(primary, new Vector3(wNow.x, wNow.y, primary.position.z));
                            break;
                    }
                    dragLastWorld = wNow;
                    lastMouse = e.mousePosition;
                    if (vdrag != VDrag.Pan && vdrag != VDrag.Box) RefreshLive(false);
                    e.Use(); Repaint();
                    break;
                }
                case EventType.MouseUp when vdrag != VDrag.None && vdrag != VDrag.Splitter && vdrag != VDrag.Scrub:
                {
                    if (vdrag == VDrag.Box)
                    {
                        var box = Rect.MinMaxRect(Mathf.Min(dragStartMouse.x, e.mousePosition.x), Mathf.Min(dragStartMouse.y, e.mousePosition.y),
                                                  Mathf.Max(dragStartMouse.x, e.mousePosition.x), Mathf.Max(dragStartMouse.y, e.mousePosition.y));
                        if (box.width > 3 || box.height > 3)
                            foreach (var t in session.bones)
                                if (box.Contains((W2S(t.position) + W2S(session.Tip(t))) * 0.5f)) { sel.Add(t); primary = t; }
                    }
                    bool posed = vdrag == VDrag.Rotate || vdrag == VDrag.MoveFree || vdrag == VDrag.MoveX || vdrag == VDrag.MoveY || vdrag == VDrag.IK;
                    vdrag = VDrag.None;
                    if (posed) CommitTouched();
                    e.Use(); Repaint();
                    break;
                }
            }
        }

        /// <summary>CCD IK: the chain is the end bone plus up to (ikChain-1) parent bones.</summary>
        void SolveIK(Transform end, Vector3 target)
        {
            var chain = new List<Transform> { end };
            var p = end.parent;
            while (chain.Count < ikChain && p != null && session.bones.Contains(p)) { chain.Add(p); p = p.parent; }
            foreach (var t in chain) Undo.RecordObject(t, "IK");
            for (int iter = 0; iter < 20; iter++)
            {
                foreach (var j in chain)
                {
                    Vector3 eff = session.Tip(end);
                    Vector3 pivot = j.position;
                    float a0 = Mathf.Atan2(eff.y - pivot.y, eff.x - pivot.x) * Mathf.Rad2Deg;
                    float a1 = Mathf.Atan2(target.y - pivot.y, target.x - pivot.x) * Mathf.Rad2Deg;
                    j.Rotate(0, 0, Mathf.DeltaAngle(a0, a1), Space.World);
                }
                if ((session.Tip(end) - target).sqrMagnitude < 1e-6f) break;
            }
            foreach (var t in chain) touched.Add(t);
        }

        // ------------------------------------------------------------------ time slider

        float TimeToX(Rect r, float t) => r.x + (t - viewStart) / Mathf.Max(1e-4f, viewEnd - viewStart) * r.width;
        float XToTime(Rect r, float x) => viewStart + (x - r.x) / Mathf.Max(1f, r.width) * (viewEnd - viewStart);

        void DrawTimeRuler(Rect r, bool drawKeys)
        {
            EditorGUI.DrawRect(r, new Color(0.22f, 0.22f, 0.22f));
            float fps = session.FrameRate;
            int f0 = Mathf.FloorToInt(viewStart * fps), f1 = Mathf.CeilToInt(viewEnd * fps);
            float pxPerFrame = r.width / Mathf.Max(1, (viewEnd - viewStart) * fps);
            int step = 1;
            foreach (int s in new[] { 1, 2, 5, 10, 20, 50, 100, 200, 500 }) { step = s; if (s * pxPerFrame >= 40) break; }
            var style = new GUIStyle(EditorStyles.miniLabel) { normal = { textColor = new Color(0.8f, 0.8f, 0.8f) } };
            // playback range shading
            float ps = TimeToX(r, playStart / fps), pe = TimeToX(r, playEnd / fps);
            EditorGUI.DrawRect(Rect.MinMaxRect(Mathf.Max(r.x, ps), r.y, Mathf.Min(r.xMax, pe), r.yMax), new Color(1, 1, 1, 0.05f));
            for (int f = f0; f <= f1; f++)
            {
                float x = TimeToX(r, f / fps);
                if (x < r.x || x > r.xMax) continue;
                bool major = f % step == 0;
                if (!major && pxPerFrame < 4) continue;
                EditorGUI.DrawRect(new Rect(x, r.yMax - (major ? 9 : 4), 1, major ? 9 : 4), new Color(0.6f, 0.6f, 0.6f));
                if (major) GUI.Label(new Rect(x + 2, r.y, 40, 14), f.ToString(), style);
            }
            if (drawKeys && session.clip != null)
                foreach (float kt in session.KeyTimes(SelOrAll))
                {
                    float x = TimeToX(r, kt);
                    if (x >= r.x && x <= r.xMax) EditorGUI.DrawRect(new Rect(x - 1, r.y + 12, 3, r.height - 12), new Color(1f, 0.3f, 0.3f, 0.9f));
                }
        }

        void DrawPlayhead(Rect r)
        {
            float x = TimeToX(r, session.time);
            if (x >= r.x && x <= r.xMax) EditorGUI.DrawRect(new Rect(x - 0.5f, r.y, 2, r.height), new Color(1f, 0.25f, 0.25f, 0.9f));
        }

        void DrawTimeSlider(Rect r)
        {
            var ruler = new Rect(r.x + OutlinerW, r.y, r.width - OutlinerW - 10, 24);
            EditorGUI.DrawRect(r, new Color(0.17f, 0.17f, 0.17f));
            DrawTimeRuler(ruler, true);
            DrawPlayhead(ruler);
            GUI.Label(new Rect(r.x + 6, r.y + 3, OutlinerW - 10, 18), "Time Slider", EditorStyles.miniBoldLabel);

            var e = Event.current;
            if (e.type == EventType.MouseDown && e.button == 0 && ruler.Contains(e.mousePosition)) { vdrag = VDrag.Scrub; playing = false; }
            if (vdrag == VDrag.Scrub)
            {
                if (e.type == EventType.MouseDown || e.type == EventType.MouseDrag) { SetTime(XToTime(ruler, e.mousePosition.x)); e.Use(); }
                if (e.type == EventType.MouseUp) { vdrag = VDrag.None; e.Use(); }
            }

            GUILayout.BeginArea(new Rect(r.x + 6, ruler.yMax + 2, r.width - 12, 22));
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label("Phát từ", GUILayout.Width(44));
                playStart = Mathf.Max(0, EditorGUILayout.IntField(playStart, GUILayout.Width(40)));
                GUILayout.Label("đến", GUILayout.Width(26));
                playEnd = Mathf.Max(playStart + 1, EditorGUILayout.IntField(playEnd, GUILayout.Width(40)));
                GUILayout.Space(16);
                if (GUILayout.Button("|◀", EditorStyles.miniButtonLeft, GUILayout.Width(30))) { playing = false; SetTime(playStart / session.FrameRate); }
                if (GUILayout.Button("◀◆", EditorStyles.miniButtonMid, GUILayout.Width(32))) JumpKey(-1);
                if (GUILayout.Button("◀|", EditorStyles.miniButtonMid, GUILayout.Width(30))) StepFrame(-1);
                if (GUILayout.Button(playing ? "❚❚" : "▶", EditorStyles.miniButtonMid, GUILayout.Width(34)))
                {
                    playing = !playing && session.clip != null;
                    lastTick = EditorApplication.timeSinceStartup;
                    if (!playing) SetTime(session.time);
                }
                if (GUILayout.Button("|▶", EditorStyles.miniButtonMid, GUILayout.Width(30))) StepFrame(1);
                if (GUILayout.Button("◆▶", EditorStyles.miniButtonMid, GUILayout.Width(32))) JumpKey(1);
                if (GUILayout.Button("▶|", EditorStyles.miniButtonRight, GUILayout.Width(30))) { playing = false; SetTime(playEnd / session.FrameRate); }
                GUILayout.Space(16);
                GUILayout.Label("Frame", GUILayout.Width(40));
                EditorGUI.BeginChangeCheck();
                int f = EditorGUILayout.DelayedIntField(session.Frame, GUILayout.Width(46));
                if (EditorGUI.EndChangeCheck()) { playing = false; SetTime(f / session.FrameRate); }
                GUILayout.FlexibleSpace();
                if (GUILayout.Button(new GUIContent("Khớp clip", "Đặt khoảng phát và khung nhìn theo độ dài clip"), EditorStyles.miniButton)) { ResetRanges(); }
            }
            GUILayout.EndArea();
        }

        void FrameTime()
        {
            float end = Mathf.Max(session.ClipEnd, playEnd / session.FrameRate);
            viewStart = -2f / session.FrameRate;
            viewEnd = end + 4f / session.FrameRate;
        }
    }
}
