using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace AutoRig2D
{
    /// <summary>
    /// Tools > Auto Rig 2D.
    /// Rig mode: build/edit the skeleton freely (or start from the humanoid template), generate the mesh,
    /// paint weights, test poses, then save into the Sprite / PSB.
    /// Animate mode: pose the rigged character in the Scene view (FK / move / IK), key it on a dope sheet,
    /// manage clips, easing, copy / paste / mirror poses.
    /// </summary>
    public partial class AutoRig2DWindow : EditorWindow
    {
        enum Mode { Rig, Animate }
        enum RigTool { Skeleton, CreateBone, Weights, Pose }
        enum BrushMode { Add, Subtract, Smooth }

        [SerializeField] Mode mode = Mode.Rig;
        [SerializeField] RigTool tool = RigTool.Skeleton;
        [SerializeField] string assetPath;
        [SerializeField] string spriteName;
        [SerializeField] List<EditBone> bones = new List<EditBone>();
        [SerializeField] List<PartRig> parts = new List<PartRig>();
        [SerializeField] int selected = -1;
        [SerializeField] float[] pose = new float[0];
        [SerializeField] bool weightsStale = true;    // weights must be recomputed before use
        [SerializeField] bool weightsPainted;         // user painted: keep weights when the skeleton changes
        [SerializeField] bool dirty;                  // unsaved changes

        readonly RigSettings settings = new RigSettings();
        AutoRig2DCore.RigTarget target;
        readonly Dictionary<string, Sprite> partSprites = new Dictionary<string, Sprite>();
        Vector2 canvasSize = new Vector2(1, 1);

        bool symmetric = true, showMesh, showBones = true, showImage = true;
        float imageAlpha = 1f;
        BrushMode brushMode = BrushMode.Add;
        float brushRadius = 30f, brushStrength = 0.3f;
        string status = "";
        MessageType statusType = MessageType.None;
        Vector2 sideScroll, boneListScroll;

        // viewport navigation
        float zoom = 1f;
        Vector2 pan;

        // interaction state
        enum Drag { None, Head, Tail, Body, Create, Paint, Rotate, Pan }
        Drag drag;
        int dragBone = -1;
        Vector2 lastCanvasMouse, mouseScreen;
        bool mouseInView;

        Material texMat, colMat;
        Dictionary<string, List<(int, float)>[]> adjacencyCache = new Dictionary<string, List<(int, float)>[]>();

        const float SideWidth = 310f;
        const float HandleRadius = 6f;

        bool IsCharacter => !string.IsNullOrEmpty(assetPath) && AutoRig2DCore.IsPsd(assetPath);
        bool HasTarget => target != null;

        [MenuItem("Tools/Auto Rig 2D")]
        public static void Open()
        {
            var w = GetWindow<AutoRig2DWindow>("Auto Rig 2D");
            w.minSize = new Vector2(760, 540);
            if (!w.HasTarget) w.TryTakeSelection();
        }

        [MenuItem("Assets/Auto Rig 2D", false, 2000)]
        static void OpenFromAssets()
        {
            var w = GetWindow<AutoRig2DWindow>("Auto Rig 2D");
            w.TryTakeSelection(true);
        }

        void OnEnable()
        {
            wantsMouseMove = true;
            Undo.undoRedoPerformed += OnUndoRedo;
            if (!string.IsNullOrEmpty(assetPath)) RefreshTarget(false);
            OnEnableAnimate();
        }

        void OnDisable()
        {
            Undo.undoRedoPerformed -= OnUndoRedo;
            OnDisableAnimate();
            if (texMat) DestroyImmediate(texMat);
            if (colMat) DestroyImmediate(colMat);
        }

        void OnUndoRedo()
        {
            adjacencyCache.Clear();
            if (pose == null || pose.Length != bones.Count) pose = new float[bones.Count];
            Repaint();
        }

        void OnSelectionChange()
        {
            if (mode == Mode.Animate) { OnSelectionChangeAnimate(); return; }
            if (!dirty && TryTakeSelection()) Repaint();
        }

        bool TryTakeSelection(bool force = false)
        {
            Object o = Selection.activeObject;
            if (o == null) return false;
            string path = AssetDatabase.GetAssetPath(o);
            if (string.IsNullOrEmpty(path)) return false;
            if (AutoRig2DCore.IsPsd(path))
            {
                if (path == assetPath && !force) return false;
                SetAsset(path, null);
                return true;
            }
            Sprite s = o as Sprite;
            if (s == null && o is Texture2D)
                s = AssetDatabase.LoadAllAssetsAtPath(path).OfType<Sprite>().FirstOrDefault();
            if (s == null || (path == assetPath && s.name == spriteName && !force)) return false;
            SetAsset(path, s.name);
            return true;
        }

        void SetAsset(string path, string sprName)
        {
            if (dirty && !string.IsNullOrEmpty(assetPath) &&
                !EditorUtility.DisplayDialog("Auto Rig 2D", "Rig hiện tại có thay đổi chưa lưu. Bỏ các thay đổi đó?", "Bỏ", "Huỷ"))
                return;
            Undo.RecordObject(this, "Select Asset");
            assetPath = path;
            spriteName = sprName;
            bones = new List<EditBone>();
            parts = new List<PartRig>();
            selected = -1;
            dirty = false;
            adjacencyCache.Clear();
            zoom = 1f; pan = Vector2.zero;
            status = "";
            if (string.IsNullOrEmpty(path)) { target = null; return; }
            if (!RefreshTarget(true)) return;

            if (AutoRig2DCore.LoadExisting(target, out var b, out var p))
            {
                bones = b; parts = p;
                weightsStale = false; weightsPainted = true;
                SetStatus($"Đã nạp rig có sẵn: {bones.Count} xương. Sửa xong bấm \"Lưu rig\".", MessageType.Info);
            }
            else
            {
                bones = RigModel.FromHumanoid(AutoRig2DCore.EstimateJoints(target, settings.alphaThreshold), settings.includeHandsFeet);
                weightsStale = true; weightsPainted = false;
                SetStatus("Đã đặt khung người mẫu theo silhouette. Kéo/sửa xương cho khớp, hoặc xoá hết để tự vẽ.", MessageType.Info);
                dirty = true;
            }
            pose = new float[bones.Count];
        }

        /// <summary>Reloads importer data and the sprites used for drawing.</summary>
        bool RefreshTarget(bool reportErrors)
        {
            target = AutoRig2DCore.Load(assetPath, spriteName, settings.alphaThreshold, out string err);
            partSprites.Clear();
            if (target == null)
            {
                if (reportErrors) SetStatus(err, MessageType.Error);
                return false;
            }
            canvasSize = target.canvasSize;
            foreach (var spr in AssetDatabase.LoadAllAssetsAtPath(assetPath).OfType<Sprite>())
                partSprites[spr.name] = spr;
            return true;
        }

        void SetStatus(string msg, MessageType type) { status = msg; statusType = type; }

        void Record(string what) { Undo.RecordObject(this, what); dirty = true; }

        // ------------------------------------------------------------------ rig state helpers

        void SkeletonChanged()
        {
            RigModel.SyncConnected(bones);
            if (pose == null || pose.Length != bones.Count) pose = new float[bones.Count];
            if (!weightsPainted)
            {
                weightsStale = true;
                // Split meshes are cut along bone regions: they must follow the skeleton.
                if (settings.splitByBones && !settings.keepExistingMesh && parts.Count > 0) { parts = new List<PartRig>(); adjacencyCache.Clear(); }
            }
        }

        bool EnsureParts()
        {
            if (parts.Count > 0 && parts.Any(p => p.vertices.Length > 0)) return true;
            if (target == null && !RefreshTarget(true)) return false;
            parts = AutoRig2DCore.BuildParts(target, settings, bones);
            adjacencyCache.Clear();
            weightsStale = true;
            return parts.Any(p => p.vertices.Length > 0);
        }

        bool EnsureWeights()
        {
            if (bones.Count == 0 || !EnsureParts()) return false;
            bool mismatch = parts.Any(p => p.weights == null || p.weights.Length != p.vertices.Length * bones.Count);
            if (weightsStale || mismatch)
            {
                AutoRig2DCore.AutoWeights(parts, bones, settings, IsCharacter);
                weightsStale = false;
                weightsPainted = false;
            }
            return true;
        }

        // ------------------------------------------------------------------ GUI

        void OnGUI()
        {
            var side = new Rect(0, 0, SideWidth, position.height);
            var view = new Rect(SideWidth, 0, position.width - SideWidth, position.height);

            if (mode == Mode.Rig) DrawRigViewport(view);
            else DrawAnimateViewport(view);

            EditorGUI.DrawRect(side, EditorGUIUtility.isProSkin ? new Color(0.22f, 0.22f, 0.22f) : new Color(0.76f, 0.76f, 0.76f));
            GUILayout.BeginArea(new Rect(side.x + 8, side.y + 6, side.width - 16, side.height - 12));
            sideScroll = GUILayout.BeginScrollView(sideScroll);

            EditorGUI.BeginChangeCheck();
            var newMode = (Mode)GUILayout.Toolbar((int)mode, new[] { "Rig (xương + trọng số)", "Animation" }, GUILayout.Height(24));
            if (EditorGUI.EndChangeCheck() && newMode != mode) SwitchMode(newMode);
            GUILayout.Space(6);

            if (mode == Mode.Rig) DrawRigPanel();
            else DrawAnimatePanel();

            if (!string.IsNullOrEmpty(status))
            {
                GUILayout.Space(6);
                EditorGUILayout.HelpBox(status, statusType);
            }
            GUILayout.EndScrollView();
            GUILayout.EndArea();
        }

        void SwitchMode(Mode m)
        {
            if (m == Mode.Animate && dirty &&
                EditorUtility.DisplayDialog("Auto Rig 2D", "Rig có thay đổi chưa lưu vào asset. Lưu trước khi làm animation?", "Lưu", "Bỏ qua"))
                SaveRig();
            if (mode == Mode.Animate) ExitAnimate();
            mode = m;
            if (mode == Mode.Animate) EnterAnimate();
            status = "";
        }

        // ------------------------------------------------------------------ rig panel

        void DrawRigPanel()
        {
            Object current = string.IsNullOrEmpty(assetPath) ? null
                : IsCharacter ? AssetDatabase.LoadMainAssetAtPath(assetPath)
                : partSprites.TryGetValue(spriteName ?? "", out var cs) ? cs : null;
            EditorGUI.BeginChangeCheck();
            var picked = EditorGUILayout.ObjectField("Sprite / PSB", current, typeof(Object), false);
            if (EditorGUI.EndChangeCheck())
            {
                string p = picked ? AssetDatabase.GetAssetPath(picked) : null;
                if (p == null) SetAsset(null, null);
                else if (AutoRig2DCore.IsPsd(p)) SetAsset(p, null);
                else
                {
                    Sprite s = picked as Sprite ?? AssetDatabase.LoadAllAssetsAtPath(p).OfType<Sprite>().FirstOrDefault();
                    if (s != null) SetAsset(p, s.name);
                    else SetStatus("Hãy chọn một Sprite hoặc file .psb.", MessageType.Warning);
                }
            }
            if (!HasTarget)
            {
                EditorGUILayout.HelpBox("Chọn một Sprite (Texture Type = Sprite (2D and UI)) hoặc một file .psb đã bật \"Use as Rig\".", MessageType.Info);
                return;
            }
            EditorGUILayout.LabelField(IsCharacter ? $"PSB nhân vật · {target.parts.Count} layer" : "Sprite đơn", EditorStyles.miniLabel);

            // ---- tools
            GUILayout.Space(4);
            EditorGUI.BeginChangeCheck();
            var newTool = (RigTool)GUILayout.Toolbar((int)tool, new[] { "Sửa xương", "Vẽ xương", "Tô trọng số", "Thử pose" });
            if (EditorGUI.EndChangeCheck())
            {
                tool = newTool;
                if (tool == RigTool.Weights || tool == RigTool.Pose)
                {
                    if (!EnsureWeights()) SetStatus("Không tạo được lưới/trọng số (sprite trong suốt?).", MessageType.Warning);
                    if (tool == RigTool.Weights) showMesh = true;
                }
            }
            EditorGUILayout.HelpBox(ToolHelp(), MessageType.None);

            switch (tool)
            {
                case RigTool.Skeleton:
                case RigTool.CreateBone:
                    DrawSkeletonSection();
                    break;
                case RigTool.Weights:
                    DrawWeightsSection();
                    break;
                case RigTool.Pose:
                    if (GUILayout.Button("Về tư thế gốc")) { Undo.RecordObject(this, "Reset Pose"); pose = new float[bones.Count]; }
                    EditorGUILayout.HelpBox("Pose ở đây chỉ để thử trọng số, không lưu vào asset. Làm animation thật ở tab Animation.", MessageType.None);
                    break;
            }

            DrawBoneList();

            // ---- geometry
            GUILayout.Space(6);
            EditorGUILayout.LabelField("Lưới (Geometry)", EditorStyles.boldLabel);
            settings.keepExistingMesh = EditorGUILayout.ToggleLeft("Giữ lưới đang có trong asset", settings.keepExistingMesh);
            using (new EditorGUI.DisabledScope(settings.keepExistingMesh))
            {
                EditorGUI.BeginChangeCheck();
                settings.splitByBones = EditorGUILayout.ToggleLeft(new GUIContent("Tách vùng theo xương (chống dính)",
                    "Mỗi xương có vùng lưới riêng, chỉ nối nhau ở khớp. Hai chân, tay và thân không kéo nhau nữa. Bấm \"Tạo lại lưới\" sau khi đổi."),
                    settings.splitByBones);
                if (EditorGUI.EndChangeCheck() && !weightsPainted) { parts = new List<PartRig>(); weightsStale = true; adjacencyCache.Clear(); }
            }
            using (new EditorGUI.DisabledScope(settings.keepExistingMesh))
            {
                settings.meshDetail = EditorGUILayout.Slider(new GUIContent("Độ chi tiết", "Số ô lưới theo chiều dài nhất của mỗi sprite/layer"), settings.meshDetail, 10, 100);
                settings.alphaThreshold = EditorGUILayout.Slider(new GUIContent("Ngưỡng alpha"), settings.alphaThreshold, 0.01f, 0.9f);
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Tạo lại lưới"))
                {
                    if (!weightsPainted || EditorUtility.DisplayDialog("Auto Rig 2D", "Tạo lại lưới sẽ xoá trọng số đã tô. Tiếp tục?", "Tiếp tục", "Huỷ"))
                    {
                        Record("Rebuild Mesh");
                        RefreshTarget(true);
                        parts = new List<PartRig>();
                        EnsureWeights();
                        showMesh = true;
                        SetStatus($"Lưới: {parts.Sum(p => p.vertices.Length)} đỉnh, {parts.Sum(p => p.indices.Length / 3)} tam giác.", MessageType.Info);
                    }
                }
                showMesh = GUILayout.Toggle(showMesh, "Hiện lưới", "Button");
                showBones = GUILayout.Toggle(showBones, "Hiện xương", "Button");
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                showImage = GUILayout.Toggle(showImage, "Hiện ảnh sprite", "Button", GUILayout.Width(110));
                using (new EditorGUI.DisabledScope(!showImage))
                    imageAlpha = EditorGUILayout.Slider(imageAlpha, 0.1f, 1f);
            }

            // ---- save
            GUILayout.Space(10);
            GUI.backgroundColor = dirty ? new Color(0.45f, 0.85f, 0.45f) : Color.white;
            if (GUILayout.Button(dirty ? "Lưu rig vào asset *" : "Lưu rig vào asset", GUILayout.Height(30))) SaveRig();
            GUI.backgroundColor = Color.white;
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Nạp lại từ asset"))
                {
                    dirty = false;
                    SetAsset(assetPath, spriteName);
                }
                if (GUILayout.Button("Skinning Editor"))
                {
                    Selection.activeObject = IsCharacter ? AssetDatabase.LoadMainAssetAtPath(assetPath) : (partSprites.TryGetValue(spriteName ?? "", out var ss) ? ss : null);
                    EditorApplication.ExecuteMenuItem("Window/2D/Sprite Editor");
                }
            }
        }

        string ToolHelp()
        {
            switch (tool)
            {
                case RigTool.Skeleton:
                    return "Kéo chấm ở đầu/đuôi xương để chỉnh. Kéo thân xương để dời cả nhánh. Delete: xoá xương đang chọn. Chuột giữa/Alt+kéo: pan · cuộn: zoom.";
                case RigTool.CreateBone:
                    return "Nhấn-kéo để vẽ xương mới (con của xương đang chọn). Bắt đầu ngay đuôi xương đang chọn để nối liền. Vẽ liên tiếp để tạo chuỗi.";
                case RigTool.Weights:
                    return "Chọn xương (Shift+click lên xương hoặc trong danh sách), rồi tô lên lưới. Đỏ = ảnh hưởng mạnh, xanh = yếu.";
                default:
                    return "Kéo xương để xoay và xem lưới uốn theo trọng số.";
            }
        }

        void DrawSkeletonSection()
        {
            EditorGUILayout.LabelField("Khung xương", EditorStyles.boldLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Khung người mẫu"))
                {
                    if (bones.Count == 0 || EditorUtility.DisplayDialog("Auto Rig 2D", "Thay toàn bộ xương bằng khung người đặt theo silhouette?", "Thay", "Huỷ"))
                    {
                        Record("Humanoid Template");
                        RefreshTarget(true);
                        bones = RigModel.FromHumanoid(AutoRig2DCore.EstimateJoints(target, settings.alphaThreshold), settings.includeHandsFeet);
                        weightsPainted = false; weightsStale = true; selected = -1;
                        SkeletonChanged();
                    }
                }
                if (GUILayout.Button("Xoá hết xương"))
                {
                    if (EditorUtility.DisplayDialog("Auto Rig 2D", "Xoá toàn bộ xương?", "Xoá", "Huỷ"))
                    {
                        Record("Clear Bones");
                        bones = new List<EditBone>();
                        weightsPainted = false; weightsStale = true; selected = -1;
                        SkeletonChanged();
                        tool = RigTool.CreateBone;
                    }
                }
            }
            settings.includeHandsFeet = EditorGUILayout.ToggleLeft("Khung mẫu có bàn tay / bàn chân", settings.includeHandsFeet);
            using (new EditorGUILayout.HorizontalScope())
            {
                float axis = RigModel.MirrorAxis(bones, canvasSize.x * 0.5f);
                if (GUILayout.Button("Mirror L → R")) { Record("Mirror"); RigModel.MirrorSide(bones, true, axis); SkeletonChanged(); }
                if (GUILayout.Button("Mirror R → L")) { Record("Mirror"); RigModel.MirrorSide(bones, false, axis); SkeletonChanged(); }
            }
            symmetric = EditorGUILayout.ToggleLeft("Sửa đối xứng (theo tên L_/R_)", symmetric);

            if (selected >= 0 && selected < bones.Count)
            {
                var b = bones[selected];
                GUILayout.Space(4);
                EditorGUILayout.LabelField("Xương đang chọn", EditorStyles.boldLabel);
                EditorGUI.BeginChangeCheck();
                string newName = EditorGUILayout.DelayedTextField("Tên", b.name);
                if (EditorGUI.EndChangeCheck() && !string.IsNullOrWhiteSpace(newName) && newName != b.name)
                { Record("Rename Bone"); b.name = RigModel.UniqueName(bones, newName.Trim()); }

                // Parent popup: exclude self and descendants.
                var options = new List<int> { -1 };
                for (int i = 0; i < bones.Count; i++)
                    if (i != selected && !RigModel.IsAncestor(bones, selected, i)) options.Add(i);
                var labels = options.Select(i => i < 0 ? "(không có — xương gốc)" : bones[i].name).ToArray();
                int cur = Mathf.Max(0, options.IndexOf(b.parent));
                EditorGUI.BeginChangeCheck();
                int pick = EditorGUILayout.Popup("Xương cha", cur, labels);
                if (EditorGUI.EndChangeCheck() && pick != cur)
                {
                    Record("Reparent Bone");
                    string g = b.guid;
                    b.parent = options[pick];
                    b.connected = false;
                    RigModel.Reorder(bones, parts);
                    selected = bones.FindIndex(x => x.guid == g);
                    SkeletonChanged();
                }
                using (new EditorGUI.DisabledScope(b.parent < 0))
                {
                    EditorGUI.BeginChangeCheck();
                    bool con = EditorGUILayout.Toggle("Nối liền với cha", b.connected);
                    if (EditorGUI.EndChangeCheck()) { Record("Connect Bone"); b.connected = con; SkeletonChanged(); }
                }
                EditorGUI.BeginChangeCheck();
                Color32 col = EditorGUILayout.ColorField("Màu", b.color);
                if (EditorGUI.EndChangeCheck()) { Record("Bone Color"); b.color = col; }
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("Xoá xương")) DeleteSelected();
                    if (GUILayout.Button("Tạo cặp đối xứng")) CreateMirrorOfSelected();
                }
            }
        }

        void DeleteSelected()
        {
            if (selected < 0 || selected >= bones.Count) return;
            Record("Delete Bone");
            RigModel.DeleteBone(bones, parts, selected);
            selected = -1;
            SkeletonChanged();
        }

        void CreateMirrorOfSelected()
        {
            if (selected < 0) return;
            var b = bones[selected];
            string mname = RigModel.MirrorName(b.name);
            if (mname == null) { SetStatus("Đặt tên có L_ hoặc R_ (vd L_Arm) để tạo cặp đối xứng.", MessageType.Warning); return; }
            if (bones.Any(x => x.name == mname)) { SetStatus($"Đã có xương '{mname}'.", MessageType.Info); return; }
            Record("Mirror Bone");
            float axis = RigModel.MirrorAxis(bones, canvasSize.x * 0.5f);
            int parent = b.parent;
            if (parent >= 0)
            {
                int mp = RigModel.MirrorIndex(bones, parent);
                if (mp >= 0) parent = mp;
            }
            var nb = new EditBone
            {
                name = mname, guid = GUID.Generate().ToString(),
                head = new Vector2(2 * axis - b.head.x, b.head.y), tail = new Vector2(2 * axis - b.tail.x, b.tail.y),
                parent = parent, connected = b.connected && parent != b.parent, color = RigModel.NextColor(bones.Count),
            };
            if (nb.parent == b.parent) nb.connected = false;
            RigModel.AddBone(bones, parts, nb);
            RigModel.Reorder(bones, parts);
            selected = bones.FindIndex(x => x.guid == nb.guid);
            SkeletonChanged();
        }

        void DrawBoneList()
        {
            GUILayout.Space(6);
            EditorGUILayout.LabelField($"Danh sách xương ({bones.Count})", EditorStyles.boldLabel);
            boneListScroll = EditorGUILayout.BeginScrollView(boneListScroll, GUILayout.Height(Mathf.Clamp(bones.Count * 19 + 6, 40, 200)));
            for (int i = 0; i < bones.Count; i++)
            {
                int depth = 0, p = bones[i].parent;
                while (p >= 0 && depth < 20) { depth++; p = bones[p].parent; }
                var r = EditorGUILayout.GetControlRect(false, 17);
                if (i == selected) EditorGUI.DrawRect(r, new Color(0.24f, 0.48f, 0.9f, 0.5f));
                EditorGUI.DrawRect(new Rect(r.x + depth * 12 + 2, r.y + 4, 9, 9), bones[i].color);
                if (GUI.Button(new Rect(r.x + depth * 12 + 16, r.y, r.width - depth * 12 - 16, r.height), bones[i].name, EditorStyles.label))
                    selected = i;
            }
            EditorGUILayout.EndScrollView();
        }

        void DrawWeightsSection()
        {
            EditorGUILayout.LabelField("Trọng số", EditorStyles.boldLabel);
            if (IsCharacter)
                settings.rigidLayers = EditorGUILayout.ToggleLeft(new GUIContent("Mỗi layer gắn cứng 1 xương", "Kiểu cut-out"), settings.rigidLayers);
            using (new EditorGUI.DisabledScope(IsCharacter && settings.rigidLayers))
                settings.weightFalloff = EditorGUILayout.Slider(new GUIContent("Độ cứng khớp", "Cao = khớp gập sắc; thấp = uốn mềm"), settings.weightFalloff, 1f, 8f);
            if (GUILayout.Button("Tự tính trọng số (ghi đè)"))
            {
                Record("Auto Weights");
                weightsStale = true;
                EnsureWeights();
                SetStatus("Đã tính lại trọng số.", MessageType.Info);
            }
            if (weightsPainted && weightsStale == false)
                EditorGUILayout.LabelField("Trọng số đã tô tay — sẽ được giữ khi sửa xương.", EditorStyles.miniLabel);

            GUILayout.Space(4);
            EditorGUILayout.LabelField("Cọ", EditorStyles.boldLabel);
            brushMode = (BrushMode)GUILayout.Toolbar((int)brushMode, new[] { "Thêm", "Bớt", "Làm mượt" });
            brushRadius = EditorGUILayout.Slider("Bán kính (px)", brushRadius, 4f, 200f);
            brushStrength = EditorGUILayout.Slider("Lực", brushStrength, 0.01f, 1f);
            if (selected < 0 && brushMode != BrushMode.Smooth)
                EditorGUILayout.HelpBox("Chọn một xương để tô.", MessageType.Warning);
        }

        // ------------------------------------------------------------------ save

        void SaveRig()
        {
            if (!RefreshTarget(true)) return;
            if (bones.Count == 0) { SetStatus("Chưa có xương nào để lưu.", MessageType.Warning); return; }
            // Parts must match the current importer layout.
            bool layoutOk = parts.Count == target.parts.Count &&
                            parts.All(p => target.parts.Any(tp => tp.guid.ToString() == p.guid));
            if (!layoutOk) { parts = new List<PartRig>(); weightsStale = true; }
            if (!EnsureWeights()) { SetStatus("Không tạo được lưới/trọng số.", MessageType.Error); return; }
            bool ok = AutoRig2DCore.Apply(target, bones, parts, out string msg);
            if (ok)
            {
                dirty = false;
                RefreshTarget(false);
            }
            SetStatus(msg, ok ? MessageType.Info : MessageType.Error);
        }

        // ------------------------------------------------------------------ viewport (rig)

        Rect ImageRect(Rect view)
        {
            float pad = 20f;
            float fit = Mathf.Min((view.width - 2 * pad) / canvasSize.x, (view.height - 2 * pad) / canvasSize.y);
            float scale = fit * zoom;
            float w = canvasSize.x * scale, h = canvasSize.y * scale;
            return new Rect(view.x + (view.width - w) * 0.5f + pan.x, view.y + (view.height - h) * 0.5f + pan.y, w, h);
        }

        Vector2 ToScreen(Rect img, Vector2 p)
            => new Vector2(img.x + p.x / canvasSize.x * img.width, img.yMax - p.y / canvasSize.y * img.height);

        Vector2 ToCanvas(Rect img, Vector2 s)
            => new Vector2((s.x - img.x) / img.width * canvasSize.x, (img.yMax - s.y) / img.height * canvasSize.y);

        float PixelsPerCanvas(Rect img) => img.width / canvasSize.x;

        void EnsureMaterials()
        {
            if (!texMat)
            {
                // UI/Default respects the GUI z-test override, so it draws reliably inside an EditorWindow.
                texMat = new Material(Shader.Find("UI/Default") ?? Shader.Find("Sprites/Default")) { hideFlags = HideFlags.HideAndDontSave };
                texMat.SetInt("unity_GUIZTestMode", (int)UnityEngine.Rendering.CompareFunction.Always);
            }
            if (!colMat)
            {
                colMat = new Material(Shader.Find("Hidden/Internal-Colored")) { hideFlags = HideFlags.HideAndDontSave };
                colMat.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                colMat.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                colMat.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);
                colMat.SetInt("_ZWrite", 0);
                colMat.SetInt("_ZTest", (int)UnityEngine.Rendering.CompareFunction.Always);
            }
        }

        bool PoseActive => tool == RigTool.Pose && pose != null && pose.Length == bones.Count;

        void DrawRigViewport(Rect view)
        {
            EditorGUI.DrawRect(view, new Color(0.16f, 0.16f, 0.16f));
            if (!HasTarget || canvasSize.x <= 0 || canvasSize.y <= 0) return;
            Rect img = ImageRect(view);
            Event e = Event.current;

            if (e.type == EventType.Repaint)
            {
                DrawChecker(img, view);
                EnsureMaterials();
                Vector2[] posedHead = null; float[] posedAngle = null;
                bool usePose = PoseActive && parts.Count > 0 && !weightsStale;
                if (usePose) RigModel.Evaluate(bones, pose, out posedHead, out posedAngle);

                bool meshes = parts.Count > 0 && parts.Any(p => p.vertices.Length > 0);
                // The sprite image is always the backdrop the skeleton sits on. Only the pose test
                // needs the deformed (mesh-textured) version.
                if (showImage)
                {
                    if (usePose && meshes) DrawTexturedParts(img, true, posedHead, posedAngle);
                    else DrawSpriteImages(img);
                }

                if (tool == RigTool.Weights && meshes && !weightsStale) DrawWeightOverlay(img);
                if (showMesh && meshes) DrawWireframe(img, usePose, posedHead, posedAngle);
                if (showBones || tool != RigTool.Weights) DrawEditBones(img, usePose ? posedHead : null, usePose ? posedAngle : null);
                if (tool == RigTool.Weights && mouseInView)
                {
                    Handles.BeginGUI();
                    Handles.color = brushMode == BrushMode.Subtract ? new Color(1, 0.4f, 0.4f) : brushMode == BrushMode.Smooth ? new Color(0.5f, 0.8f, 1f) : Color.white;
                    Handles.DrawWireDisc(mouseScreen, Vector3.forward, brushRadius);
                    Handles.EndGUI();
                }
            }
            HandleRigInput(view, img);
        }

        static void DrawChecker(Rect r, Rect clip)
        {
            r = Rect.MinMaxRect(Mathf.Max(r.xMin, clip.xMin), Mathf.Max(r.yMin, clip.yMin), Mathf.Min(r.xMax, clip.xMax), Mathf.Min(r.yMax, clip.yMax));
            if (r.width <= 0 || r.height <= 0) return;
            EditorGUI.DrawRect(r, new Color(0.30f, 0.30f, 0.30f));
            float s = 16f;
            for (float y = r.y; y < r.yMax; y += s)
                for (float x = r.x + (((int)((y - r.y) / s) & 1) == 0 ? 0 : s); x < r.xMax; x += 2 * s)
                    EditorGUI.DrawRect(new Rect(x, y, Mathf.Min(s, r.xMax - x), Mathf.Min(s, r.yMax - y)), new Color(0.36f, 0.36f, 0.36f));
        }

        /// <summary>
        /// UV rect of a sprite inside its imported texture. Uses the sprite's own rect against the imported
        /// texture size, which stays correct when Unity downsizes the texture (Max Size smaller than the image).
        /// </summary>
        static Rect SpriteUV(Sprite spr)
        {
            Texture2D tex = spr.texture;
            Rect r;
            try { r = spr.textureRect; } catch { r = spr.rect; }
            return new Rect(r.x / tex.width, r.y / tex.height, r.width / tex.width, r.height / tex.height);
        }

        /// <summary>Source-pixel size of a part (the space vertices and offsets live in).</summary>
        Vector2 PartSize(string partName, Sprite fallback)
        {
            var tp = target.parts.FirstOrDefault(x => x.name == partName);
            return tp != null ? new Vector2(tp.alpha.width, tp.alpha.height) : fallback.rect.size;
        }

        void DrawSpriteImages(Rect img)
        {
            foreach (var part in target.parts.AsEnumerable().Reverse())
            {
                if (!partSprites.TryGetValue(part.name, out var spr) || spr == null) continue;
                Vector2 size = new Vector2(part.alpha.width, part.alpha.height);
                Vector2 a = ToScreen(img, part.offset), b = ToScreen(img, part.offset + size);
                var prev = GUI.color;
                GUI.color = new Color(1, 1, 1, imageAlpha);
                GUI.DrawTextureWithTexCoords(Rect.MinMaxRect(a.x, b.y, b.x, a.y), spr.texture, SpriteUV(spr));
                GUI.color = prev;
            }
        }

        Vector2 PartVertexScreen(Rect img, PartRig p, int v, bool usePose, Vector2[] ph, float[] pa)
        {
            Vector2 c = p.vertices[v] + (Vector2)p.offset;
            if (usePose) c = RigModel.Skin(c, p.weights, v, bones.Count, bones, ph, pa);
            return ToScreen(img, c);
        }

        void DrawTexturedParts(Rect img, bool usePose, Vector2[] ph, float[] pa)
        {
            for (int pi = parts.Count - 1; pi >= 0; pi--)
            {
                var p = parts[pi];
                if (!partSprites.TryGetValue(p.name, out var spr) || spr == null) continue;
                Rect uv = SpriteUV(spr);
                Vector2 size = PartSize(p.name, spr);
                texMat.mainTexture = spr.texture;
                texMat.SetPass(0);
                GL.PushMatrix();
                GL.Begin(GL.TRIANGLES);
                GL.Color(new Color(1, 1, 1, imageAlpha));
                var scr = new Vector2[p.vertices.Length];
                for (int v = 0; v < scr.Length; v++) scr[v] = PartVertexScreen(img, p, v, usePose, ph, pa);
                for (int t = 0; t + 2 < p.indices.Length; t += 3)
                    for (int k = 0; k < 3; k++)
                    {
                        int v = p.indices[t + k];
                        GL.TexCoord2(uv.x + p.vertices[v].x / size.x * uv.width, uv.y + p.vertices[v].y / size.y * uv.height);
                        GL.Vertex3(scr[v].x, scr[v].y, 0);
                    }
                GL.End();
                GL.PopMatrix();
            }
        }

        static Color Heat(float w)
        {
            if (w <= 0.0001f) return new Color(0.1f, 0.1f, 0.6f, 0.35f);
            // blue -> cyan -> green -> yellow -> red
            Color c = w < 0.25f ? Color.Lerp(new Color(0, 0, 1), new Color(0, 1, 1), w / 0.25f)
                    : w < 0.5f ? Color.Lerp(new Color(0, 1, 1), new Color(0, 1, 0), (w - 0.25f) / 0.25f)
                    : w < 0.75f ? Color.Lerp(new Color(0, 1, 0), new Color(1, 1, 0), (w - 0.5f) / 0.25f)
                    : Color.Lerp(new Color(1, 1, 0), new Color(1, 0, 0), (w - 0.75f) / 0.25f);
            c.a = 0.6f;
            return c;
        }

        void DrawWeightOverlay(Rect img)
        {
            int B = bones.Count;
            colMat.SetPass(0);
            GL.PushMatrix();
            GL.Begin(GL.TRIANGLES);
            foreach (var p in parts)
            {
                if (p.weights.Length != p.vertices.Length * B) continue;
                var cols = new Color[p.vertices.Length];
                for (int v = 0; v < cols.Length; v++)
                {
                    if (selected >= 0 && selected < B) cols[v] = Heat(p.weights[v * B + selected]);
                    else
                    {
                        Color c = Color.clear;
                        for (int b = 0; b < B; b++) c += (Color)bones[b].color * p.weights[v * B + b];
                        c.a = 0.55f;
                        cols[v] = c;
                    }
                }
                for (int t = 0; t + 2 < p.indices.Length; t += 3)
                    for (int k = 0; k < 3; k++)
                    {
                        int v = p.indices[t + k];
                        Vector2 s = ToScreen(img, p.vertices[v] + (Vector2)p.offset);
                        GL.Color(cols[v]);
                        GL.Vertex3(s.x, s.y, 0);
                    }
            }
            GL.End();
            GL.PopMatrix();
        }

        void DrawWireframe(Rect img, bool usePose, Vector2[] ph, float[] pa)
        {
            colMat.SetPass(0);
            GL.PushMatrix();
            GL.Begin(GL.LINES);
            foreach (var p in parts)
            {
                var scr = new Vector2[p.vertices.Length];
                for (int v = 0; v < scr.Length; v++) scr[v] = PartVertexScreen(img, p, v, usePose, ph, pa);
                GL.Color(new Color(1, 1, 1, 0.16f));
                for (int t = 0; t + 2 < p.indices.Length; t += 3)
                {
                    Vector2 a = scr[p.indices[t]], b = scr[p.indices[t + 1]], c = scr[p.indices[t + 2]];
                    GL.Vertex(a); GL.Vertex(b); GL.Vertex(b); GL.Vertex(c); GL.Vertex(c); GL.Vertex(a);
                }
                GL.Color(new Color(1f, 0.85f, 0.2f, 0.7f));
                foreach (var ed in p.edges)
                {
                    if (ed.x >= scr.Length || ed.y >= scr.Length) continue;
                    GL.Vertex(scr[ed.x]); GL.Vertex(scr[ed.y]);
                }
            }
            GL.End();
            GL.PopMatrix();
        }

        void BoneScreen(Rect img, int i, Vector2[] ph, float[] pa, out Vector2 a, out Vector2 c)
        {
            var b = bones[i];
            if (ph == null) { a = ToScreen(img, b.head); c = ToScreen(img, b.tail); return; }
            float len = (b.tail - b.head).magnitude;
            Vector2 tail = ph[i] + (Vector2)(Quaternion.Euler(0, 0, pa[i]) * Vector2.right) * len;
            a = ToScreen(img, ph[i]); c = ToScreen(img, tail);
        }

        void DrawEditBones(Rect img, Vector2[] ph, float[] pa)
        {
            Handles.BeginGUI();
            for (int i = 0; i < bones.Count; i++)
            {
                var b = bones[i];
                BoneScreen(img, i, ph, pa, out Vector2 a, out Vector2 c);
                Vector2 dir = c - a;
                float len = dir.magnitude;
                Color col = b.color;
                bool sel = i == selected;
                if (len >= 1f)
                {
                    Vector2 n = new Vector2(-dir.y, dir.x) / len;
                    float w = Mathf.Clamp(len * 0.12f, 3f, 9f);
                    Vector2 mid = a + dir * 0.2f;
                    Handles.color = new Color(col.r, col.g, col.b, sel ? 1f : 0.75f);
                    Handles.DrawAAConvexPolygon(a, mid + n * w, c, mid - n * w);
                    Handles.color = sel ? Color.white : new Color(0, 0, 0, 0.6f);
                    Handles.DrawAAPolyLine(sel ? 2.5f : 1.5f, a, mid + n * w, c, mid - n * w, a);
                }
                // parent link for disconnected bones
                if (b.parent >= 0 && !b.connected)
                {
                    BoneScreen(img, b.parent, ph, pa, out _, out Vector2 pt);
                    Handles.color = new Color(1, 1, 1, 0.35f);
                    Handles.DrawDottedLine(pt, a, 3f);
                }
                if (tool == RigTool.Skeleton || tool == RigTool.CreateBone)
                {
                    if (!b.connected) DrawHandle(a, sel, dragBone == i && drag == Drag.Head);
                    DrawHandle(c, sel, dragBone == i && drag == Drag.Tail);
                }
                if (sel || mouseInView && Vector2.Distance(mouseScreen, (a + c) * 0.5f) < 40f)
                {
                    var style = new GUIStyle(EditorStyles.miniBoldLabel) { normal = { textColor = Color.white } };
                    GUI.Label(new Rect((a.x + c.x) * 0.5f + 8, (a.y + c.y) * 0.5f - 8, 140, 16), b.name, style);
                }
            }
            Handles.EndGUI();
        }

        static void DrawHandle(Vector2 p, bool selectedBone, bool hot)
        {
            Handles.color = Color.black;
            Handles.DrawSolidDisc(p, Vector3.forward, HandleRadius * 0.75f + 1.5f);
            Handles.color = hot ? Color.yellow : selectedBone ? new Color(1f, 0.85f, 0.3f) : Color.white;
            Handles.DrawSolidDisc(p, Vector3.forward, HandleRadius * 0.75f);
        }

        // ------------------------------------------------------------------ picking

        static float DistToSegment(Vector2 p, Vector2 a, Vector2 b)
        {
            Vector2 ab = b - a;
            float t = ab.sqrMagnitude < 1e-6f ? 0f : Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude);
            return Vector2.Distance(p, a + ab * t);
        }

        /// <summary>Returns bone index and which part was hit (Head/Tail/Body).</summary>
        int PickBone(Rect img, Vector2 mouse, bool handles, out Drag part, Vector2[] ph = null, float[] pa = null)
        {
            part = Drag.None;
            int best = -1; float bestD = float.MaxValue;
            if (handles)
            {
                for (int i = 0; i < bones.Count; i++)
                {
                    BoneScreen(img, i, ph, pa, out Vector2 a, out Vector2 c);
                    float dt = Vector2.Distance(mouse, c);
                    if (dt < HandleRadius + 3 && dt < bestD) { bestD = dt; best = i; part = Drag.Tail; }
                    if (!bones[i].connected)
                    {
                        float dh = Vector2.Distance(mouse, a);
                        if (dh < HandleRadius + 3 && dh < bestD) { bestD = dh; best = i; part = Drag.Head; }
                    }
                }
                if (best >= 0) return best;
            }
            for (int i = 0; i < bones.Count; i++)
            {
                BoneScreen(img, i, ph, pa, out Vector2 a, out Vector2 c);
                float d = DistToSegment(mouse, a, c);
                if (d < 7f && d < bestD) { bestD = d; best = i; part = Drag.Body; }
            }
            return best;
        }

        // ------------------------------------------------------------------ input

        void HandleRigInput(Rect view, Rect img)
        {
            Event e = Event.current;
            bool inside = view.Contains(e.mousePosition);
            if (e.type == EventType.MouseMove || e.type == EventType.MouseDrag)
            {
                bool was = mouseInView;
                mouseInView = inside;
                mouseScreen = e.mousePosition;
                if (tool == RigTool.Weights || was != inside || tool == RigTool.Skeleton) Repaint();
            }
            if (e.type == EventType.MouseLeaveWindow) { mouseInView = false; Repaint(); }
            if (!inside && drag == Drag.None) return;

            // navigation
            if (e.type == EventType.ScrollWheel && inside)
            {
                float old = zoom;
                zoom = Mathf.Clamp(zoom * (e.delta.y > 0 ? 0.9f : 1.1f), 0.2f, 12f);
                // keep the point under the mouse fixed
                Vector2 centre = view.center + pan;
                pan += (e.mousePosition - centre) * (1 - zoom / old);
                e.Use(); Repaint();
                return;
            }
            if (e.type == EventType.MouseDown && (e.button == 2 || (e.button == 0 && e.alt)))
            { drag = Drag.Pan; e.Use(); return; }
            if (drag == Drag.Pan)
            {
                if (e.type == EventType.MouseDrag) { pan += e.delta; e.Use(); Repaint(); }
                if (e.type == EventType.MouseUp) { drag = Drag.None; e.Use(); }
                return;
            }

            if (e.type == EventType.KeyDown && (e.keyCode == KeyCode.Delete || e.keyCode == KeyCode.Backspace) &&
                (tool == RigTool.Skeleton || tool == RigTool.CreateBone) && selected >= 0)
            { DeleteSelected(); e.Use(); return; }

            Vector2 cm = ToCanvas(img, e.mousePosition);
            switch (tool)
            {
                case RigTool.Skeleton: SkeletonInput(e, img, cm); break;
                case RigTool.CreateBone: CreateInput(e, img, cm); break;
                case RigTool.Weights: WeightsInput(e, img, cm); break;
                case RigTool.Pose: PoseInput(e, img, cm); break;
            }
        }

        void SkeletonInput(Event e, Rect img, Vector2 cm)
        {
            switch (e.type)
            {
                case EventType.MouseDown when e.button == 0:
                    int hit = PickBone(img, e.mousePosition, true, out Drag part);
                    if (hit < 0) { selected = -1; e.Use(); Repaint(); return; }
                    selected = hit;
                    dragBone = hit; drag = part; lastCanvasMouse = cm;
                    Record("Edit Bone");
                    e.Use(); Repaint();
                    break;
                case EventType.MouseDrag when drag != Drag.None && dragBone >= 0:
                    Vector2 delta = cm - lastCanvasMouse;
                    lastCanvasMouse = cm;
                    int mirror = symmetric ? RigModel.MirrorIndex(bones, dragBone) : -1;
                    float axis = RigModel.MirrorAxis(bones, canvasSize.x * 0.5f);
                    var b = bones[dragBone];
                    if (drag == Drag.Tail)
                    {
                        b.tail = cm;
                        if (mirror >= 0) bones[mirror].tail = new Vector2(2 * axis - cm.x, cm.y);
                    }
                    else if (drag == Drag.Head)
                    {
                        b.head = cm;
                        if (mirror >= 0 && !bones[mirror].connected) bones[mirror].head = new Vector2(2 * axis - cm.x, cm.y);
                    }
                    else if (drag == Drag.Body)
                    {
                        if (b.connected) b.connected = false;
                        foreach (int i in RigModel.Descendants(bones, dragBone)) { bones[i].head += delta; bones[i].tail += delta; }
                        if (mirror >= 0 && !RigModel.IsAncestor(bones, dragBone, mirror) && !RigModel.IsAncestor(bones, mirror, dragBone))
                        {
                            bones[mirror].connected = false;
                            var md = new Vector2(-delta.x, delta.y);
                            foreach (int i in RigModel.Descendants(bones, mirror)) { bones[i].head += md; bones[i].tail += md; }
                        }
                    }
                    SkeletonChanged();
                    e.Use(); Repaint();
                    break;
                case EventType.MouseUp when drag != Drag.None:
                    drag = Drag.None; dragBone = -1;
                    e.Use(); Repaint();
                    break;
            }
        }

        void CreateInput(Event e, Rect img, Vector2 cm)
        {
            switch (e.type)
            {
                case EventType.MouseDown when e.button == 0:
                    Record("Create Bone");
                    int parent = selected >= 0 && selected < bones.Count ? selected : -1;
                    bool connected = parent >= 0 && Vector2.Distance(e.mousePosition, ToScreen(img, bones[parent].tail)) < HandleRadius + 4;
                    var nb = new EditBone
                    {
                        name = RigModel.UniqueName(bones, "Bone"),
                        guid = GUID.Generate().ToString(),
                        head = connected ? bones[parent].tail : cm,
                        tail = cm,
                        parent = parent,
                        connected = connected,
                        color = RigModel.NextColor(bones.Count),
                    };
                    RigModel.AddBone(bones, parts, nb);
                    selected = bones.Count - 1;
                    dragBone = selected; drag = Drag.Create;
                    SkeletonChanged();
                    e.Use(); Repaint();
                    break;
                case EventType.MouseDrag when drag == Drag.Create:
                    bones[dragBone].tail = cm;
                    e.Use(); Repaint();
                    break;
                case EventType.MouseUp when drag == Drag.Create:
                    var cb = bones[dragBone];
                    if ((ToScreen(img, cb.tail) - ToScreen(img, cb.head)).magnitude < 4f)
                    {
                        // Click without drag: just select instead of creating.
                        RigModel.DeleteBone(bones, parts, dragBone);
                        int hit = PickBone(img, e.mousePosition, false, out _);
                        selected = hit;
                    }
                    drag = Drag.None; dragBone = -1;
                    SkeletonChanged();
                    e.Use(); Repaint();
                    break;
            }
        }

        // ---- weight brush

        List<(int, float)>[] Adjacency(PartRig p)
        {
            if (!adjacencyCache.TryGetValue(p.guid, out var adj) || adj.Length != p.vertices.Length)
            {
                adj = AutoRig2DCore.BuildAdjacency(p.vertices, p.indices, out _);
                adjacencyCache[p.guid] = adj;
            }
            return adj;
        }

        void WeightsInput(Event e, Rect img, Vector2 cm)
        {
            if (e.type == EventType.MouseDown && e.button == 0 && e.shift)
            {
                int hit = PickBone(img, e.mousePosition, false, out _);
                if (hit >= 0) selected = hit;
                e.Use(); Repaint();
                return;
            }
            if (e.type == EventType.MouseDown && e.button == 0)
            {
                if (!EnsureWeights()) return;
                if (selected < 0 && brushMode != BrushMode.Smooth) { SetStatus("Chọn xương trước khi tô (Shift+click lên xương).", MessageType.Warning); e.Use(); return; }
                Record("Paint Weights");
                drag = Drag.Paint;
                Paint(cm, PixelsPerCanvas(img));
                e.Use(); Repaint();
            }
            else if (e.type == EventType.MouseDrag && drag == Drag.Paint)
            {
                Paint(cm, PixelsPerCanvas(img));
                e.Use(); Repaint();
            }
            else if (e.type == EventType.MouseUp && drag == Drag.Paint)
            {
                drag = Drag.None;
                weightsPainted = true;
                e.Use();
            }
        }

        void Paint(Vector2 centre, float pxPerCanvas)
        {
            int B = bones.Count;
            float r = brushRadius / Mathf.Max(1e-4f, pxPerCanvas);
            foreach (var p in parts)
            {
                if (p.weights.Length != p.vertices.Length * B) continue;
                List<(int, float)>[] adj = brushMode == BrushMode.Smooth ? Adjacency(p) : null;
                float[] src = brushMode == BrushMode.Smooth ? (float[])p.weights.Clone() : null;
                for (int v = 0; v < p.vertices.Length; v++)
                {
                    float d = Vector2.Distance(p.vertices[v] + (Vector2)p.offset, centre);
                    if (d > r) continue;
                    float f = 1f - Mathf.SmoothStep(0f, 1f, d / r);
                    float amt = brushStrength * f;
                    int o = v * B;
                    if (brushMode == BrushMode.Smooth)
                    {
                        if (adj[v].Count == 0) continue;
                        for (int b = 0; b < B; b++)
                        {
                            float avg = 0;
                            foreach (var (n, _) in adj[v]) avg += src[n * B + b];
                            avg /= adj[v].Count;
                            p.weights[o + b] = Mathf.Lerp(src[o + b], avg, amt);
                        }
                        Normalize(p.weights, o, B, -1);
                        continue;
                    }
                    float old = p.weights[o + selected];
                    float nw = brushMode == BrushMode.Add ? old + amt * (1f - old) : old - amt * old;
                    SetWeight(p.weights, o, B, selected, Mathf.Clamp01(nw));
                }
            }
            weightsStale = false;
            dirty = true;
        }

        /// <summary>Sets one bone's weight and rescales the others so the vertex still sums to 1.</summary>
        void SetWeight(float[] w, int o, int B, int bone, float value)
        {
            float others = 0;
            for (int b = 0; b < B; b++) if (b != bone) others += w[o + b];
            w[o + bone] = value;
            float rest = 1f - value;
            if (others > 1e-6f)
            {
                for (int b = 0; b < B; b++) if (b != bone) w[o + b] *= rest / others;
            }
            else if (rest > 1e-6f)
            {
                // Nothing else influences this vertex: hand the remainder to the parent bone (or any other bone).
                int fallback = bones[bone].parent >= 0 ? bones[bone].parent : (bone == 0 && B > 1 ? 1 : 0);
                if (fallback == bone) { w[o + bone] = 1f; return; }
                w[o + fallback] = rest;
            }
        }

        static void Normalize(float[] w, int o, int B, int _)
        {
            float s = 0;
            for (int b = 0; b < B; b++) s += w[o + b];
            if (s <= 0) return;
            for (int b = 0; b < B; b++) w[o + b] /= s;
        }

        // ---- pose test

        void PoseInput(Event e, Rect img, Vector2 cm)
        {
            if (!PoseActive) return;
            RigModel.Evaluate(bones, pose, out var ph, out var pa);
            switch (e.type)
            {
                case EventType.MouseDown when e.button == 0:
                    int hit = PickBone(img, e.mousePosition, false, out _, ph, pa);
                    selected = hit;
                    if (hit >= 0) { Undo.RecordObject(this, "Pose"); dragBone = hit; drag = Drag.Rotate; lastCanvasMouse = cm; }
                    e.Use(); Repaint();
                    break;
                case EventType.MouseDrag when drag == Drag.Rotate:
                    Vector2 pivot = ph[dragBone];
                    float a0 = Mathf.Atan2(lastCanvasMouse.y - pivot.y, lastCanvasMouse.x - pivot.x) * Mathf.Rad2Deg;
                    float a1 = Mathf.Atan2(cm.y - pivot.y, cm.x - pivot.x) * Mathf.Rad2Deg;
                    pose[dragBone] += Mathf.DeltaAngle(a0, a1);
                    lastCanvasMouse = cm;
                    e.Use(); Repaint();
                    break;
                case EventType.MouseUp when drag == Drag.Rotate:
                    drag = Drag.None; dragBone = -1;
                    e.Use();
                    break;
            }
        }
    }
}
