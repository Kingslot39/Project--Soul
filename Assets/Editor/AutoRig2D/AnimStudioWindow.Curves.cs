using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace AutoRig2D
{
    /// <summary>Bottom panel of the Animation Studio: Dope Sheet and Graph Editor.</summary>
    public partial class AnimStudioWindow
    {
        // ---- dope sheet state
        [SerializeField] bool dopeOnlySelected;
        readonly HashSet<(Transform bone, float time)> dopeSel = new HashSet<(Transform, float)>();
        bool dopeDragging, dopeBoxing, dopePanning;
        int dopeDragFrames;
        Vector2 dopeDownMouse, dopeScroll;

        // ---- graph editor state
        [SerializeField] float gMin = -10f, gMax = 10f;
        [SerializeField] bool graphNormalize;
        readonly HashSet<(Transform bone, Channel ch)> hiddenCurves = new HashSet<(Transform, Channel)>();
        readonly HashSet<(Transform bone, Channel ch, float time)> graphSel = new HashSet<(Transform, Channel, float)>();
        enum GDrag { None, Keys, Tangent, Box, Pan }
        GDrag gdrag;
        Vector2 gDownMouse;
        Dictionary<(Transform, Channel), AnimationCurve> gOriginal;
        List<(Transform bone, Channel ch, float time, float value)> gDragKeys;
        (Transform bone, Channel ch, float time, bool outSide) gTangent;
        Vector2 graphListScroll;
        Rect graphArea;

        const float BottomListW = OutlinerW;

        // ------------------------------------------------------------------ container

        void DrawBottom(Rect r)
        {
            EditorGUI.DrawRect(r, new Color(0.19f, 0.19f, 0.19f));
            var tabs = new Rect(r.x, r.y, r.width, TabsH);
            GUILayout.BeginArea(tabs, EditorStyles.toolbar);
            using (new EditorGUILayout.HorizontalScope())
            {
                bottomTab = (BottomTab)GUILayout.Toolbar((int)bottomTab, new[] { "Dope Sheet", "Graph Editor" }, EditorStyles.toolbarButton, GUILayout.Width(200));
                GUILayout.Space(10);
                if (bottomTab == BottomTab.DopeSheet) DopeToolbar(); else GraphToolbar();
                GUILayout.FlexibleSpace();
            }
            GUILayout.EndArea();
            var content = new Rect(r.x, tabs.yMax, r.width, r.height - TabsH);
            if (session.clip == null)
            {
                GUI.Label(new Rect(content.x + 10, content.y + 10, content.width - 20, 40), "Chưa có clip. Bấm \"+ Clip\" trên thanh công cụ để tạo.", EditorStyles.wordWrappedLabel);
                return;
            }
            if (bottomTab == BottomTab.DopeSheet) DrawDopeSheet(content); else DrawGraph(content);
        }

        void TangentButtons(System.Action<TangentPreset> apply)
        {
            if (GUILayout.Button(new GUIContent("Auto", "Mượt, không vượt quá giá trị key"), EditorStyles.toolbarButton)) apply(TangentPreset.Auto);
            if (GUILayout.Button(new GUIContent("Spline", "Mượt tự do"), EditorStyles.toolbarButton)) apply(TangentPreset.Spline);
            if (GUILayout.Button(new GUIContent("Linear", "Tốc độ đều"), EditorStyles.toolbarButton)) apply(TangentPreset.Linear);
            if (GUILayout.Button(new GUIContent("Flat", "Chậm dần vào/ra key (ease in-out)"), EditorStyles.toolbarButton)) apply(TangentPreset.Flat);
            if (GUILayout.Button(new GUIContent("Stepped", "Giữ nguyên rồi nhảy (blocking)"), EditorStyles.toolbarButton)) apply(TangentPreset.Stepped);
        }

        // ------------------------------------------------------------------ dope sheet

        void DopeToolbar()
        {
            dopeOnlySelected = GUILayout.Toggle(dopeOnlySelected, "Chỉ xương đang chọn", EditorStyles.toolbarButton);
            GUILayout.Space(10);
            GUILayout.Label("Tangent:", EditorStyles.miniLabel);
            TangentButtons(ApplyTangentDope);
            GUILayout.Space(10);
            if (GUILayout.Button(new GUIContent("Xoá key chọn", "Delete"), EditorStyles.toolbarButton)) DeleteSelectedKeys();
        }

        List<Transform> DopeRows() => dopeOnlySelected && sel.Count > 0 ? session.bones.Where(sel.Contains).ToList() : session.bones;

        /// <summary>(bone,time) pairs a dope selection stands for (summary row = null bone = every bone).</summary>
        IEnumerable<(Transform, float)> ExpandDopeSel()
        {
            foreach (var (b, t) in dopeSel)
            {
                if (b != null) { yield return (b, t); continue; }
                foreach (var bone in DopeRows())
                    if (session.KeyTimes(bone).Any(k => Mathf.Abs(k - t) < 1e-4f)) yield return (bone, t);
            }
        }

        void ApplyTangentDope(TangentPreset p)
        {
            Undo.RecordObject(session.clip, "Tangent");
            var targets = dopeSel.Count > 0 ? ExpandDopeSel().Distinct().ToList()
                : SelOrAll.Select(b => (b, session.SnapTime(session.time))).ToList();
            foreach (var (b, t) in targets)
                foreach (var c in AnimSession.AllChannels)
                {
                    var curve = session.GetCurve(b, c);
                    int i = AnimSession.KeyIndexAt(curve, t);
                    if (i < 0) continue;
                    AnimSession.ApplyTangent(curve, i, p);
                    session.SetCurve(b, c, curve);
                }
            session.Sample(); AfterClipEdit();
        }

        void DrawDopeSheet(Rect r)
        {
            var e = Event.current;
            if (e.type == EventType.MouseDown && r.Contains(e.mousePosition)) focusedPanel = Panel.Dope;
            const float rowH = 18f;
            var ruler = new Rect(r.x + BottomListW, r.y, r.width - BottomListW - 10, 20);
            DrawTimeRuler(ruler, false);
            var rows = DopeRows();
            var body = new Rect(r.x, ruler.yMax, r.width, r.height - 20);
            var keysArea = new Rect(ruler.x, body.y, ruler.width, body.height);
            float fps = session.FrameRate;

            // rows (summary first)
            int count = rows.Count + 1;
            dopeScroll.y = Mathf.Clamp(dopeScroll.y, 0, Mathf.Max(0, count * rowH - body.height));
            GUI.BeginClip(body);
            for (int i = 0; i < count; i++)
            {
                float y = i * rowH - dopeScroll.y;
                if (y + rowH < 0 || y > body.height) continue;
                var row = new Rect(0, y, body.width, rowH);
                Transform bone = i == 0 ? null : rows[i - 1];
                bool selRow = bone != null && sel.Contains(bone);
                EditorGUI.DrawRect(row, i == 0 ? new Color(0.24f, 0.24f, 0.28f) : selRow ? new Color(0.25f, 0.36f, 0.55f, 0.7f) : (i % 2 == 0 ? new Color(0.2f, 0.2f, 0.2f) : new Color(0.22f, 0.22f, 0.22f)));
                string label = bone == null ? "Tổng (Summary)" : bone.name;
                int depth = bone == null ? 0 : Mathf.Max(0, session.Depth(bone) - 1);
                var nameR = new Rect(6 + depth * 8, y, BottomListW - 10 - depth * 8, rowH);
                GUI.Label(nameR, label, bone == null ? EditorStyles.miniBoldLabel : EditorStyles.label);
                if (bone != null && e.type == EventType.MouseDown && e.button == 0 && nameR.Contains(e.mousePosition))
                { Select(bone, e.shift || e.control); e.Use(); }

                var times = bone == null ? session.KeyTimes(rows) : session.KeyTimes(bone);
                foreach (float kt in times)
                {
                    bool isSel = dopeSel.Contains((bone, kt)) || (bone != null && dopeSel.Contains((null, kt)));
                    float shownT = isSel && dopeDragging ? kt + dopeDragFrames / fps : kt;
                    float x = TimeToX(keysArea, shownT) - body.x;
                    if (x < BottomListW - 4 || x > body.width) continue;
                    DrawDiamond(new Vector2(x, y + rowH * 0.5f), isSel ? new Color(1f, 0.85f, 0.2f) : bone == null ? new Color(0.7f, 0.7f, 0.75f) : new Color(0.9f, 0.9f, 0.9f), bone == null ? 6f : 5f);
                }
            }
            // playhead
            float px = TimeToX(keysArea, session.time) - body.x;
            if (px >= BottomListW) EditorGUI.DrawRect(new Rect(px, 0, 2, body.height), new Color(1f, 0.25f, 0.25f, 0.8f));
            if (dopeBoxing)
            {
                Vector2 a = dopeDownMouse - body.position, b = e.mousePosition;
                EditorGUI.DrawRect(Rect.MinMaxRect(Mathf.Min(a.x, b.x), Mathf.Min(a.y, b.y), Mathf.Max(a.x, b.x), Mathf.Max(a.y, b.y)), new Color(0.4f, 0.6f, 1f, 0.18f));
            }
            GUI.EndClip();

            DopeInput(keysArea, body, rows, rowH);
            DrawPlayhead(ruler);
        }

        static void DrawDiamond(Vector2 c, Color col, float s)
        {
            Handles.BeginGUI();
            Handles.color = new Color(0, 0, 0, 0.85f);
            Handles.DrawAAConvexPolygon(c + new Vector2(0, -s - 1.5f), c + new Vector2(s + 1.5f, 0), c + new Vector2(0, s + 1.5f), c + new Vector2(-s - 1.5f, 0));
            Handles.color = col;
            Handles.DrawAAConvexPolygon(c + new Vector2(0, -s), c + new Vector2(s, 0), c + new Vector2(0, s), c + new Vector2(-s, 0));
            Handles.EndGUI();
        }

        void DopeInput(Rect keysArea, Rect body, List<Transform> rows, float rowH)
        {
            var e = Event.current;
            bool inside = keysArea.Contains(e.mousePosition);
            float fps = session.FrameRate;

            Transform RowBone(float y, out bool valid)
            {
                int i = Mathf.FloorToInt((y - body.y + dopeScroll.y) / rowH);
                valid = i >= 0 && i <= rows.Count;
                return valid && i > 0 ? rows[i - 1] : null;
            }

            switch (e.type)
            {
                case EventType.ScrollWheel when body.Contains(e.mousePosition):
                    if (e.shift || !inside) { dopeScroll.y += e.delta.y * 10f; }
                    else ZoomTime(keysArea, e.mousePosition.x, e.delta.y > 0 ? 1.1f : 0.9f);
                    e.Use(); Repaint();
                    break;
                case EventType.MouseDown when inside && (e.button == 2 || (e.button == 0 && e.alt)):
                    dopePanning = true; e.Use();
                    break;
                case EventType.MouseDown when inside && e.button == 0:
                {
                    playing = false;
                    var bone = RowBone(e.mousePosition.y, out bool valid);
                    float? hitT = null;
                    if (valid)
                    {
                        var times = bone == null ? session.KeyTimes(rows) : session.KeyTimes(bone);
                        foreach (float kt in times)
                            if (Mathf.Abs(TimeToX(keysArea, kt) - e.mousePosition.x) < 7f) { hitT = kt; break; }
                    }
                    if (hitT != null)
                    {
                        var key = (bone, hitT.Value);
                        if (e.shift || e.control) { if (!dopeSel.Remove(key)) dopeSel.Add(key); }
                        else if (!dopeSel.Contains(key)) { dopeSel.Clear(); dopeSel.Add(key); }
                        if (bone != null && !e.shift) Select(bone, false);
                        dopeDragging = true; dopeDragFrames = 0;
                        dopeDownMouse = e.mousePosition;
                        SetTime(hitT.Value);
                    }
                    else
                    {
                        if (!e.shift) dopeSel.Clear();
                        dopeBoxing = true; dopeDownMouse = e.mousePosition;
                    }
                    e.Use(); Repaint();
                    break;
                }
                case EventType.MouseDown when inside && e.button == 1:
                {
                    var m = new GenericMenu();
                    m.AddItem(new GUIContent("Xoá key đã chọn"), false, DeleteSelectedKeys);
                    foreach (TangentPreset p in System.Enum.GetValues(typeof(TangentPreset)))
                    {
                        var pp = p;
                        m.AddItem(new GUIContent("Tangent/" + p), false, () => ApplyTangentDope(pp));
                    }
                    m.AddItem(new GUIContent("Key xương chọn ở frame hiện tại (S)"), false, SetKeySelected);
                    m.ShowAsContext();
                    e.Use();
                    break;
                }
                case EventType.MouseDrag when dopePanning:
                {
                    float dt = -e.delta.x / Mathf.Max(1f, keysArea.width) * (viewEnd - viewStart);
                    viewStart += dt; viewEnd += dt;
                    dopeScroll.y -= e.delta.y;
                    e.Use(); Repaint();
                    break;
                }
                case EventType.MouseDrag when dopeDragging:
                {
                    float pxPerFrame = keysArea.width / Mathf.Max(1e-4f, (viewEnd - viewStart) * fps);
                    dopeDragFrames = Mathf.RoundToInt((e.mousePosition.x - dopeDownMouse.x) / pxPerFrame);
                    int minFrame = dopeSel.Count == 0 ? 0 : dopeSel.Min(k => Mathf.RoundToInt(k.time * fps));
                    dopeDragFrames = Mathf.Max(dopeDragFrames, -minFrame);
                    e.Use(); Repaint();
                    break;
                }
                case EventType.MouseDrag when dopeBoxing:
                    e.Use(); Repaint();
                    break;
                case EventType.MouseUp when dopePanning:
                    dopePanning = false; e.Use();
                    break;
                case EventType.MouseUp when dopeDragging:
                {
                    dopeDragging = false;
                    if (dopeDragFrames != 0) MoveDopeKeys(dopeDragFrames, rows);
                    e.Use(); Repaint();
                    break;
                }
                case EventType.MouseUp when dopeBoxing:
                {
                    dopeBoxing = false;
                    var box = Rect.MinMaxRect(Mathf.Min(dopeDownMouse.x, e.mousePosition.x), Mathf.Min(dopeDownMouse.y, e.mousePosition.y),
                                              Mathf.Max(dopeDownMouse.x, e.mousePosition.x), Mathf.Max(dopeDownMouse.y, e.mousePosition.y));
                    if (box.width < 3 && box.height < 3)
                    {
                        // plain click on empty space: move the playhead there
                        SetTime(XToTime(keysArea, e.mousePosition.x));
                    }
                    else
                    {
                        for (int i = 0; i <= rows.Count; i++)
                        {
                            float yMid = body.y + i * rowH - dopeScroll.y + rowH * 0.5f;
                            if (yMid < box.yMin || yMid > box.yMax) continue;
                            Transform bone = i == 0 ? null : rows[i - 1];
                            var times = bone == null ? session.KeyTimes(rows) : session.KeyTimes(bone);
                            foreach (float kt in times)
                            {
                                float x = TimeToX(keysArea, kt);
                                if (x >= box.xMin && x <= box.xMax) dopeSel.Add((bone, kt));
                            }
                        }
                    }
                    e.Use(); Repaint();
                    break;
                }
            }
        }

        void MoveDopeKeys(int frames, List<Transform> rows)
        {
            float dt = frames / session.FrameRate;
            var items = ExpandDopeSel().Distinct().ToList();
            Undo.RecordObject(session.clip, "Move Keys");
            // Move in an order that never lands on a key we still have to move.
            var ordered = dt > 0 ? items.OrderByDescending(k => k.Item2) : items.OrderBy(k => k.Item2);
            foreach (var (b, t) in ordered) session.MoveKeys(b, t, session.SnapTime(t + dt));
            var newSel = dopeSel.Select(k => (k.bone, session.SnapTime(k.time + dt))).ToList();
            dopeSel.Clear();
            foreach (var k in newSel) dopeSel.Add(k);
            SetTime(session.time + dt);
            AfterClipEdit();
        }

        void ZoomTime(Rect area, float pivotX, float factor)
        {
            float pivotT = XToTime(area, pivotX);
            viewStart = pivotT + (viewStart - pivotT) * factor;
            viewEnd = pivotT + (viewEnd - pivotT) * factor;
            if (viewEnd - viewStart < 2f / session.FrameRate) viewEnd = viewStart + 2f / session.FrameRate;
        }

        void DeleteSelectedKeys()
        {
            if (session.clip == null) return;
            if (bottomTab == BottomTab.Graph && graphSel.Count > 0)
            {
                Undo.RecordObject(session.clip, "Delete Keys");
                foreach (var g in graphSel.GroupBy(k => (k.bone, k.ch)))
                {
                    var curve = session.GetCurve(g.Key.bone, g.Key.ch);
                    if (curve == null) continue;
                    foreach (var k in g)
                    {
                        int i = AnimSession.KeyIndexAt(curve, k.time);
                        if (i >= 0) curve.RemoveKey(i);
                    }
                    session.SetCurve(g.Key.bone, g.Key.ch, curve);
                }
                graphSel.Clear();
            }
            else if (dopeSel.Count > 0)
            {
                Undo.RecordObject(session.clip, "Delete Keys");
                foreach (var (b, t) in ExpandDopeSel().Distinct().ToList()) session.DeleteKeysAt(b, t);
                dopeSel.Clear();
            }
            else { DeleteKeysAtCurrent(SelOrAll); return; }
            session.Sample();
            AfterClipEdit();
        }

        // ------------------------------------------------------------------ graph editor

        void GraphToolbar()
        {
            GUILayout.Label("Tangent:", EditorStyles.miniLabel);
            TangentButtons(ApplyTangentGraph);
            if (GUILayout.Button(new GUIContent("Break", "Tách 2 tay cầm vào/ra để chỉnh riêng"), EditorStyles.toolbarButton)) SetBroken(true);
            if (GUILayout.Button(new GUIContent("Unify", "Gộp lại 2 tay cầm"), EditorStyles.toolbarButton)) SetBroken(false);
            GUILayout.Space(10);
            EditorGUI.BeginChangeCheck();
            graphNormalize = GUILayout.Toggle(graphNormalize, new GUIContent("Chuẩn hoá", "Co mọi đường cong về cùng thang -1..1 (xoay và vị trí có đơn vị rất khác nhau)"), EditorStyles.toolbarButton);
            if (EditorGUI.EndChangeCheck()) FrameGraph();
            if (GUILayout.Button(new GUIContent("Khung (F)", "Vừa khung tất cả đường cong"), EditorStyles.toolbarButton)) FrameGraph();
        }

        struct CurveRef
        {
            public Transform bone; public Channel ch; public AnimationCurve curve; public float min, max;
        }

        List<CurveRef> VisibleCurves()
        {
            var list = new List<CurveRef>();
            foreach (var b in session.bones.Where(sel.Contains))
                foreach (var c in AnimSession.AllChannels)
                {
                    if (hiddenCurves.Contains((b, c))) continue;
                    var curve = session.GetCurve(b, c);
                    if (curve == null || curve.length == 0) continue;
                    float mn = curve.keys.Min(k => k.value), mx = curve.keys.Max(k => k.value);
                    if (mx - mn < 1e-4f) { mn -= 1; mx += 1; }
                    list.Add(new CurveRef { bone = b, ch = c, curve = curve, min = mn, max = mx });
                }
            return list;
        }

        float Norm(CurveRef cr, float v) => graphNormalize ? (v - cr.min) / (cr.max - cr.min) * 2f - 1f : v;
        float Denorm(CurveRef cr, float n) => graphNormalize ? (n + 1f) * 0.5f * (cr.max - cr.min) + cr.min : n;
        float V2Y(CurveRef cr, float v) => graphArea.yMax - (Norm(cr, v) - gMin) / Mathf.Max(1e-6f, gMax - gMin) * graphArea.height;
        float Y2V(CurveRef cr, float y) => Denorm(cr, gMin + (graphArea.yMax - y) / Mathf.Max(1f, graphArea.height) * (gMax - gMin));
        float PxPerUnit(CurveRef cr) => graphArea.height / Mathf.Max(1e-6f, gMax - gMin) / (graphNormalize ? (cr.max - cr.min) * 0.5f : 1f);
        float PxPerSec => graphArea.width / Mathf.Max(1e-6f, viewEnd - viewStart);
        Vector2 KeyPt(CurveRef cr, Keyframe k) => new Vector2(TimeToX(graphArea, k.time), V2Y(cr, k.value));

        Vector2 HandleDir(CurveRef cr, float slope)
        {
            if (float.IsInfinity(slope) || float.IsNaN(slope)) return Vector2.zero;
            var d = new Vector2(PxPerSec, -slope * PxPerUnit(cr));
            return d.normalized * 40f;
        }

        void FrameGraph()
        {
            var curves = VisibleCurves();
            if (curves.Count == 0) { FrameTime(); return; }
            float mn = float.MaxValue, mx = float.MinValue, t0 = float.MaxValue, t1 = float.MinValue;
            foreach (var cr in curves)
            {
                foreach (var k in cr.curve.keys) { t0 = Mathf.Min(t0, k.time); t1 = Mathf.Max(t1, k.time); }
                float a = cr.curve.keys.First().time, b = cr.curve.keys.Last().time;
                for (int i = 0; i <= 40; i++)
                {
                    float v = Norm(cr, cr.curve.Evaluate(Mathf.Lerp(a, b, i / 40f)));
                    mn = Mathf.Min(mn, v); mx = Mathf.Max(mx, v);
                }
            }
            if (mx - mn < 1e-3f) { mn -= 1; mx += 1; }
            float pad = (mx - mn) * 0.12f;
            gMin = mn - pad; gMax = mx + pad;
            float tp = Mathf.Max(2f / session.FrameRate, (t1 - t0) * 0.08f);
            viewStart = t0 - tp; viewEnd = Mathf.Max(t1, t0 + 1f / session.FrameRate) + tp;
        }

        void DrawGraph(Rect r)
        {
            var e = Event.current;
            if (e.type == EventType.MouseDown && r.Contains(e.mousePosition)) focusedPanel = Panel.Graph;
            var listR = new Rect(r.x, r.y, BottomListW, r.height);
            graphArea = new Rect(r.x + BottomListW, r.y + 18, r.width - BottomListW - 10, r.height - 18);
            var ruler = new Rect(graphArea.x, r.y, graphArea.width, 18);
            DrawTimeRuler(ruler, false);
            DrawCurveList(listR);

            var curves = VisibleCurves();
            if (e.type == EventType.Repaint)
            {
                EditorGUI.DrawRect(graphArea, new Color(0.16f, 0.16f, 0.16f));
                DrawGraphGrid();
                GUI.BeginClip(graphArea);
                var offset = graphArea.position;
                Handles.BeginGUI();
                foreach (var cr in curves) DrawCurve(cr, offset);
                Handles.EndGUI();
                GUI.EndClip();
                if (gdrag == GDrag.Box)
                {
                    var a = gDownMouse; var b = e.mousePosition;
                    EditorGUI.DrawRect(Rect.MinMaxRect(Mathf.Min(a.x, b.x), Mathf.Min(a.y, b.y), Mathf.Max(a.x, b.x), Mathf.Max(a.y, b.y)), new Color(0.4f, 0.6f, 1f, 0.15f));
                }
                if (curves.Count == 0)
                    GUI.Label(new Rect(graphArea.x + 10, graphArea.y + 10, graphArea.width - 20, 40),
                        sel.Count == 0 ? "Chọn xương để xem đường cong của nó." : "Xương đang chọn chưa có key. Đặt key (S) trước.", EditorStyles.wordWrappedLabel);
            }
            DrawPlayhead(new Rect(graphArea.x, ruler.y, graphArea.width, ruler.height + graphArea.height));
            GraphInput(curves);
        }

        void DrawCurveList(Rect r)
        {
            EditorGUI.DrawRect(r, new Color(0.2f, 0.2f, 0.2f));
            GUILayout.BeginArea(new Rect(r.x + 4, r.y + 2, r.width - 8, r.height - 4));
            graphListScroll = GUILayout.BeginScrollView(graphListScroll);
            if (sel.Count == 0) GUILayout.Label("(chưa chọn xương)", EditorStyles.miniLabel);
            foreach (var b in session.bones.Where(sel.Contains))
            {
                GUILayout.Label(b.name, EditorStyles.miniBoldLabel);
                foreach (var c in AnimSession.AllChannels)
                {
                    bool has = session.HasCurve(b, c);
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        GUILayout.Space(8);
                        bool vis = !hiddenCurves.Contains((b, c));
                        var prev = GUI.contentColor;
                        GUI.contentColor = has ? AnimSession.ChannelColor(c) : Color.gray;
                        bool nv = GUILayout.Toggle(vis, AnimSession.Label(c) + (has ? "" : " (chưa có)"), EditorStyles.miniLabel);
                        GUI.contentColor = prev;
                        if (nv != vis) { if (nv) hiddenCurves.Remove((b, c)); else hiddenCurves.Add((b, c)); }
                    }
                }
            }
            GUILayout.EndScrollView();
            GUILayout.EndArea();
        }

        void DrawGraphGrid()
        {
            Handles.BeginGUI();
            // value lines
            float range = gMax - gMin;
            float step = Mathf.Pow(10, Mathf.Floor(Mathf.Log10(Mathf.Max(1e-6f, range / 5f))));
            if (range / step > 10) step *= 2;
            if (range / step > 10) step *= 2.5f;
            var style = new GUIStyle(EditorStyles.miniLabel) { normal = { textColor = new Color(0.6f, 0.6f, 0.6f) } };
            for (float v = Mathf.Ceil(gMin / step) * step; v <= gMax; v += step)
            {
                float y = graphArea.yMax - (v - gMin) / range * graphArea.height;
                Handles.color = Mathf.Abs(v) < step * 0.01f ? new Color(1, 1, 1, 0.25f) : new Color(1, 1, 1, 0.07f);
                Handles.DrawLine(new Vector3(graphArea.x, y), new Vector3(graphArea.xMax, y));
                GUI.Label(new Rect(graphArea.x + 2, y - 14, 60, 14), v.ToString(step < 1 ? "0.##" : "0"), style);
            }
            // frame lines
            float fps = session.FrameRate;
            float pxPerFrame = PxPerSec / fps;
            int fstep = 1;
            foreach (int s in new[] { 1, 2, 5, 10, 20, 50, 100 }) { fstep = s; if (s * pxPerFrame >= 40) break; }
            Handles.color = new Color(1, 1, 1, 0.05f);
            for (int f = Mathf.CeilToInt(viewStart * fps / fstep) * fstep; f <= viewEnd * fps; f += fstep)
            {
                float x = TimeToX(graphArea, f / fps);
                Handles.DrawLine(new Vector3(x, graphArea.y), new Vector3(x, graphArea.yMax));
            }
            Handles.EndGUI();
        }

        void DrawCurve(CurveRef cr, Vector2 off)
        {
            Color col = AnimSession.ChannelColor(cr.ch);
            var pts = new List<Vector3>();
            for (float x = graphArea.x; x <= graphArea.xMax; x += 2f)
            {
                float t = XToTime(graphArea, x);
                pts.Add(new Vector2(x, V2Y(cr, cr.curve.Evaluate(t))) - off);
            }
            Handles.color = col;
            Handles.DrawAAPolyLine(2f, pts.ToArray());

            var keys = cr.curve.keys;
            for (int i = 0; i < keys.Length; i++)
            {
                Vector2 p = KeyPt(cr, keys[i]) - off;
                bool s = graphSel.Contains((cr.bone, cr.ch, Round(keys[i].time)));
                if (s)
                {
                    Vector2 dOut = HandleDir(cr, keys[i].outTangent), dIn = HandleDir(cr, keys[i].inTangent);
                    Handles.color = new Color(0.9f, 0.9f, 0.9f, 0.8f);
                    if (i < keys.Length - 1 && dOut != Vector2.zero) { Handles.DrawLine(p, p + dOut); Handles.DrawSolidDisc(p + dOut, Vector3.forward, 3.5f); }
                    if (i > 0 && dIn != Vector2.zero) { Handles.DrawLine(p, p - dIn); Handles.DrawSolidDisc(p - dIn, Vector3.forward, 3.5f); }
                }
                Handles.color = Color.black;
                Handles.DrawAAConvexPolygon(p + new Vector2(-4.5f, -4.5f), p + new Vector2(4.5f, -4.5f), p + new Vector2(4.5f, 4.5f), p + new Vector2(-4.5f, 4.5f));
                Handles.color = s ? new Color(1f, 0.85f, 0.2f) : col;
                Handles.DrawAAConvexPolygon(p + new Vector2(-3, -3), p + new Vector2(3, -3), p + new Vector2(3, 3), p + new Vector2(-3, 3));
            }
        }

        static float Round(float t) => Mathf.Round(t * 10000f) / 10000f;

        void GraphInput(List<CurveRef> curves)
        {
            var e = Event.current;
            bool inside = graphArea.Contains(e.mousePosition);
            if (!inside && gdrag == GDrag.None) return;

            switch (e.type)
            {
                case EventType.ScrollWheel when inside:
                {
                    float f = e.delta.y > 0 ? 1.1f : 0.9f;
                    if (!e.shift) ZoomTime(graphArea, e.mousePosition.x, f);
                    if (!e.control && !e.command)
                    {
                        float pv = gMin + (graphArea.yMax - e.mousePosition.y) / graphArea.height * (gMax - gMin);
                        gMin = pv + (gMin - pv) * f; gMax = pv + (gMax - pv) * f;
                    }
                    e.Use(); Repaint();
                    break;
                }
                case EventType.MouseDown when inside && (e.button == 2 || (e.button == 0 && e.alt)):
                    gdrag = GDrag.Pan; e.Use();
                    break;
                case EventType.MouseDown when inside && e.button == 0:
                {
                    playing = false;
                    gDownMouse = e.mousePosition;
                    if (TryHitTangent(curves, e.mousePosition)) { gdrag = GDrag.Tangent; Undo.RecordObject(session.clip, "Tangent"); e.Use(); break; }
                    var hit = HitKey(curves, e.mousePosition);
                    if (hit != null)
                    {
                        var k = hit.Value;
                        if (e.shift || e.control) { if (!graphSel.Remove(k)) graphSel.Add(k); }
                        else if (!graphSel.Contains(k)) { graphSel.Clear(); graphSel.Add(k); }
                        BeginKeyDrag(curves);
                        gdrag = GDrag.Keys;
                    }
                    else if (e.clickCount == 2) { InsertKey(curves, e.mousePosition); }
                    else
                    {
                        if (!e.shift) graphSel.Clear();
                        gdrag = GDrag.Box;
                    }
                    e.Use(); Repaint();
                    break;
                }
                case EventType.MouseDown when inside && e.button == 1:
                {
                    var m = new GenericMenu();
                    foreach (TangentPreset p in System.Enum.GetValues(typeof(TangentPreset)))
                    {
                        var pp = p;
                        m.AddItem(new GUIContent("Tangent/" + p), false, () => ApplyTangentGraph(pp));
                    }
                    m.AddItem(new GUIContent("Break tangent"), false, () => SetBroken(true));
                    m.AddItem(new GUIContent("Unify tangent"), false, () => SetBroken(false));
                    m.AddItem(new GUIContent("Xoá key chọn"), false, DeleteSelectedKeys);
                    m.AddItem(new GUIContent("Khung vừa (F)"), false, FrameGraph);
                    m.ShowAsContext();
                    e.Use();
                    break;
                }
                case EventType.MouseDrag when gdrag == GDrag.Pan:
                {
                    float dt = -e.delta.x / PxPerSec;
                    viewStart += dt; viewEnd += dt;
                    float dv = e.delta.y / graphArea.height * (gMax - gMin);
                    gMin += dv; gMax += dv;
                    e.Use(); Repaint();
                    break;
                }
                case EventType.MouseDrag when gdrag == GDrag.Keys:
                    DragKeys(curves, e.mousePosition - gDownMouse, e.shift);
                    e.Use(); Repaint();
                    break;
                case EventType.MouseDrag when gdrag == GDrag.Tangent:
                    DragTangent(curves, e.mousePosition);
                    e.Use(); Repaint();
                    break;
                case EventType.MouseDrag when gdrag == GDrag.Box:
                    e.Use(); Repaint();
                    break;
                case EventType.MouseUp when gdrag != GDrag.None:
                {
                    if (gdrag == GDrag.Box)
                    {
                        var box = Rect.MinMaxRect(Mathf.Min(gDownMouse.x, e.mousePosition.x), Mathf.Min(gDownMouse.y, e.mousePosition.y),
                                                  Mathf.Max(gDownMouse.x, e.mousePosition.x), Mathf.Max(gDownMouse.y, e.mousePosition.y));
                        if (box.width < 3 && box.height < 3) SetTime(XToTime(graphArea, e.mousePosition.x));
                        else
                            foreach (var cr in curves)
                                foreach (var k in cr.curve.keys)
                                    if (box.Contains(KeyPt(cr, k))) graphSel.Add((cr.bone, cr.ch, Round(k.time)));
                    }
                    if (gdrag == GDrag.Keys && gDragKeys != null)
                    {
                        // Selection follows the moved keys.
                        graphSel.Clear();
                        foreach (var k in gDragKeys) graphSel.Add((k.bone, k.ch, Round(k.time + lastDragDt)));
                        gOriginal = null; gDragKeys = null;
                    }
                    bool edited = gdrag == GDrag.Keys || gdrag == GDrag.Tangent;
                    gdrag = GDrag.None;
                    if (edited) { session.Sample(); AfterClipEdit(); }
                    e.Use(); Repaint();
                    break;
                }
            }
        }

        (Transform, Channel, float)? HitKey(List<CurveRef> curves, Vector2 mouse)
        {
            foreach (var cr in curves)
                foreach (var k in cr.curve.keys)
                    if (Vector2.Distance(KeyPt(cr, k), mouse) < 7f) return (cr.bone, cr.ch, Round(k.time));
            return null;
        }

        bool TryHitTangent(List<CurveRef> curves, Vector2 mouse)
        {
            foreach (var cr in curves)
            {
                var keys = cr.curve.keys;
                for (int i = 0; i < keys.Length; i++)
                {
                    if (!graphSel.Contains((cr.bone, cr.ch, Round(keys[i].time)))) continue;
                    Vector2 p = KeyPt(cr, keys[i]);
                    Vector2 dOut = HandleDir(cr, keys[i].outTangent), dIn = HandleDir(cr, keys[i].inTangent);
                    if (i < keys.Length - 1 && dOut != Vector2.zero && Vector2.Distance(p + dOut, mouse) < 7f) { gTangent = (cr.bone, cr.ch, Round(keys[i].time), true); return true; }
                    if (i > 0 && dIn != Vector2.zero && Vector2.Distance(p - dIn, mouse) < 7f) { gTangent = (cr.bone, cr.ch, Round(keys[i].time), false); return true; }
                }
            }
            return false;
        }

        void DragTangent(List<CurveRef> curves, Vector2 mouse)
        {
            var crs = curves.Where(c => c.bone == gTangent.bone && c.ch == gTangent.ch).ToList();
            if (crs.Count == 0) return;
            var cr = crs[0];
            var curve = session.GetCurve(cr.bone, cr.ch);
            int i = AnimSession.KeyIndexAt(curve, gTangent.time);
            if (i < 0) return;
            var k = curve[i];
            Vector2 p = KeyPt(cr, k);
            Vector2 d = gTangent.outSide ? mouse - p : p - mouse;
            if (d.x < 1f) d.x = 1f;   // keep the handle on its side
            float slope = (-d.y / PxPerUnit(cr)) / (d.x / PxPerSec);
            bool broken = AnimationUtility.GetKeyBroken(curve, i);
            if (gTangent.outSide || !broken) { k.outTangent = slope; }
            if (!gTangent.outSide || !broken) { k.inTangent = slope; }
            curve.MoveKey(i, k);
            if (gTangent.outSide || !broken) AnimationUtility.SetKeyRightTangentMode(curve, i, AnimationUtility.TangentMode.Free);
            if (!gTangent.outSide || !broken) AnimationUtility.SetKeyLeftTangentMode(curve, i, AnimationUtility.TangentMode.Free);
            k = curve[i];
            if (gTangent.outSide || !broken) k.outTangent = slope;
            if (!gTangent.outSide || !broken) k.inTangent = slope;
            curve.MoveKey(i, k);
            session.SetCurve(cr.bone, cr.ch, curve);
            session.Sample();
            RefreshLive(false);
        }

        float lastDragDt;

        void BeginKeyDrag(List<CurveRef> curves)
        {
            Undo.RecordObject(session.clip, "Move Keys");
            gOriginal = new Dictionary<(Transform, Channel), AnimationCurve>();
            gDragKeys = new List<(Transform, Channel, float, float)>();
            lastDragDt = 0;
            foreach (var cr in curves)
            {
                bool any = false;
                foreach (var k in cr.curve.keys)
                    if (graphSel.Contains((cr.bone, cr.ch, Round(k.time)))) { gDragKeys.Add((cr.bone, cr.ch, k.time, k.value)); any = true; }
                if (any) gOriginal[(cr.bone, cr.ch)] = new AnimationCurve(cr.curve.keys) { preWrapMode = cr.curve.preWrapMode, postWrapMode = cr.curve.postWrapMode };
            }
        }

        void DragKeys(List<CurveRef> curves, Vector2 delta, bool constrain)
        {
            if (gOriginal == null || gDragKeys == null) return;
            if (constrain) { if (Mathf.Abs(delta.x) > Mathf.Abs(delta.y)) delta.y = 0; else delta.x = 0; }
            float fps = session.FrameRate;
            float dt = Mathf.Round(delta.x / PxPerSec * fps) / fps;
            float minT = gDragKeys.Min(k => k.time);
            if (minT + dt < 0) dt = -minT;
            lastDragDt = dt;
            foreach (var kv in gOriginal)
            {
                var (bone, ch) = kv.Key;
                var cr = curves.FirstOrDefault(c => c.bone == bone && c.ch == ch);
                if (cr.curve == null) continue;
                float dv = -delta.y / PxPerUnit(cr);
                var src = kv.Value;
                var movedSet = gDragKeys.Where(k => k.bone == bone && k.ch == ch).Select(k => Round(k.time)).ToHashSet();
                var result = new List<Keyframe>();
                var moved = new List<Keyframe>();
                var modes = new Dictionary<float, (AnimationUtility.TangentMode l, AnimationUtility.TangentMode r, bool broken)>();
                for (int i = 0; i < src.length; i++)
                {
                    var k = src[i];
                    var info = (AnimationUtility.GetKeyLeftTangentMode(src, i), AnimationUtility.GetKeyRightTangentMode(src, i), AnimationUtility.GetKeyBroken(src, i));
                    if (movedSet.Contains(Round(k.time)))
                    {
                        k.time = session.SnapTime(k.time + dt);
                        k.value += dv;
                        moved.Add(k);
                        modes[Round(k.time)] = info;
                    }
                    else { result.Add(k); modes[Round(k.time)] = info; }
                }
                // Moved keys win over unmoved keys at the same frame.
                result.RemoveAll(k => moved.Any(m => Mathf.Abs(m.time - k.time) < 1e-4f));
                result.AddRange(moved);
                var curve = new AnimationCurve(result.OrderBy(k => k.time).ToArray()) { preWrapMode = src.preWrapMode, postWrapMode = src.postWrapMode };
                for (int i = 0; i < curve.length; i++)
                    if (modes.TryGetValue(Round(curve[i].time), out var m))
                    {
                        AnimationUtility.SetKeyBroken(curve, i, m.broken);
                        AnimationUtility.SetKeyLeftTangentMode(curve, i, m.l);
                        AnimationUtility.SetKeyRightTangentMode(curve, i, m.r);
                    }
                session.SetCurve(bone, ch, curve);
            }
            session.time = session.SnapTime(session.time);
            session.Sample();
            RefreshLive(false);
        }

        void InsertKey(List<CurveRef> curves, Vector2 mouse)
        {
            if (curves.Count == 0) return;
            float t = session.SnapTime(XToTime(graphArea, mouse.x));
            CurveRef best = default; float bd = 25f; bool found = false;
            foreach (var cr in curves)
            {
                float d = Mathf.Abs(V2Y(cr, cr.curve.Evaluate(t)) - mouse.y);
                if (d < bd) { bd = d; best = cr; found = true; }
            }
            if (!found) return;
            Undo.RecordObject(session.clip, "Insert Key");
            var curve = session.GetCurve(best.bone, best.ch);
            int i = AnimSession.KeyIndexAt(curve, t);
            if (i < 0) i = curve.AddKey(new Keyframe(t, curve.Evaluate(t)));
            if (i >= 0) AnimSession.ApplyTangent(curve, i, defaultTangent);
            session.SetCurve(best.bone, best.ch, curve);
            graphSel.Clear();
            graphSel.Add((best.bone, best.ch, Round(t)));
            session.Sample(); AfterClipEdit();
        }

        void ApplyTangentGraph(TangentPreset p)
        {
            if (graphSel.Count == 0) { ApplyTangentDope(p); return; }
            Undo.RecordObject(session.clip, "Tangent");
            foreach (var g in graphSel.GroupBy(k => (k.bone, k.ch)))
            {
                var curve = session.GetCurve(g.Key.bone, g.Key.ch);
                if (curve == null) continue;
                foreach (var k in g)
                {
                    int i = AnimSession.KeyIndexAt(curve, k.time);
                    if (i >= 0) AnimSession.ApplyTangent(curve, i, p);
                }
                session.SetCurve(g.Key.bone, g.Key.ch, curve);
            }
            session.Sample(); AfterClipEdit();
        }

        void SetBroken(bool broken)
        {
            if (graphSel.Count == 0) return;
            Undo.RecordObject(session.clip, broken ? "Break Tangents" : "Unify Tangents");
            foreach (var g in graphSel.GroupBy(k => (k.bone, k.ch)))
            {
                var curve = session.GetCurve(g.Key.bone, g.Key.ch);
                if (curve == null) continue;
                foreach (var k in g)
                {
                    int i = AnimSession.KeyIndexAt(curve, k.time);
                    if (i < 0) continue;
                    AnimationUtility.SetKeyLeftTangentMode(curve, i, AnimationUtility.TangentMode.Free);
                    AnimationUtility.SetKeyRightTangentMode(curve, i, AnimationUtility.TangentMode.Free);
                    AnimationUtility.SetKeyBroken(curve, i, broken);
                    if (!broken) { var kk = curve[i]; kk.inTangent = kk.outTangent = (kk.inTangent + kk.outTangent) * 0.5f; curve.MoveKey(i, kk); }
                }
                session.SetCurve(g.Key.bone, g.Key.ch, curve);
            }
            session.Sample(); AfterClipEdit();
        }
    }
}
