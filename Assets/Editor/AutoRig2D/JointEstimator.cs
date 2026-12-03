using System.Collections.Generic;
using UnityEngine;

namespace AutoRig2D
{
    /// <summary>
    /// Places humanoid joints by measuring the silhouette instead of assuming fixed body proportions,
    /// so big-headed (chibi) and realistic characters both work. Assumes a front-facing character
    /// standing with arms hanging down or slightly out (the usual rest pose).
    /// Returns null when the silhouette does not look like that; callers then fall back to the template.
    /// All coordinates are sprite-rect pixels, y up.
    /// </summary>
    public static class JointEstimator
    {
        public static Vector2[] Estimate(AutoRig2DCore.SpriteContext c, float th)
        {
            Rect b = c.opaqueBounds;
            float h = b.height;
            if (h < 20 || b.width < 10) return null;
            int top = Mathf.RoundToInt(b.yMax) - 1, bottom = Mathf.RoundToInt(b.yMin);

            // Body centre line = mean x of opaque pixels in the upper half (head + torso).
            double sx = 0; long n = 0;
            for (int y = Mathf.RoundToInt(b.yMin + h * 0.5f); y <= top; y++)
                for (int x = 0; x < c.width; x++)
                    if (Op(c, x, y, th)) { sx += x; n++; }
            if (n == 0) return null;
            float cx = (float)(sx / n);

            // ---- neck: narrowest row of the central run below the head top
            int neckY = -1; float neckW = float.MaxValue;
            for (int y = top - Mathf.RoundToInt(h * 0.06f); y >= top - Mathf.RoundToInt(h * 0.5f); y--)
            {
                var r = RunAt(c, y, cx, th);
                if (r.y < r.x) continue;
                float w = r.y - r.x + 1;
                if (w < neckW) { neckW = w; neckY = y; }
            }
            if (neckY < 0) return null;

            // ---- shoulders: first row below the neck where the body gets much wider than the neck
            int shoulderTopY = -1;
            for (int y = neckY; y > bottom; y--)
            {
                var r = RunAt(c, y, cx, th);
                if (r.y >= r.x && r.y - r.x + 1 > neckW * 2.2f) { shoulderTopY = y; break; }
            }
            if (shoulderTopY < 0) return null;

            // ---- crotch: going up from the feet, first row where the centre line is inside the body
            int crotchY = -1;
            for (int y = bottom + Mathf.RoundToInt(h * 0.08f); y < shoulderTopY; y++)
                if (Op(c, Mathf.RoundToInt(cx), y, th)) { crotchY = y; break; }
            bool legsApart = crotchY > bottom + h * 0.15f;
            if (!legsApart) crotchY = Mathf.RoundToInt(b.yMin + (shoulderTopY - b.yMin) * 0.55f);
            float legLen = crotchY - bottom;

            // ---- legs: outer extent measured low on the legs (arms rarely reach that far)
            int shinY = Mathf.RoundToInt(bottom + legLen * 0.35f);
            var shinRuns = Runs(c, shinY, th);
            if (shinRuns.Count == 0) return null;
            float legsLeft = float.MaxValue, legsRight = float.MinValue;
            foreach (var r in shinRuns) { legsLeft = Mathf.Min(legsLeft, r.x); legsRight = Mathf.Max(legsRight, r.y); }
            // Grow the leg extents up to the crotch (knees and thighs are often wider than shins),
            // following only runs that overlap the legs so separate hands are not swallowed.
            for (int y = shinY; y < crotchY; y++)
                foreach (var r in Runs(c, y, th))
                    if (r.y >= legsLeft && r.x <= legsRight)
                    {
                        legsLeft = Mathf.Min(legsLeft, r.x);
                        legsRight = Mathf.Max(legsRight, r.y);
                    }

            var j = new Vector2[AutoRig2DCore.JointCount];

            // ---- spine
            float neckJointY = neckY;
            float pelvisY = crotchY + legLen * 0.06f;
            j[(int)Joint.HeadTop] = new Vector2(cx, top);
            j[(int)Joint.Neck] = new Vector2(cx, neckJointY);
            j[(int)Joint.Pelvis] = new Vector2(cx, pelvisY);
            j[(int)Joint.Chest] = new Vector2(cx, Mathf.Lerp(pelvisY, shoulderTopY, 0.62f));

            // ---- legs
            float hipY = crotchY + legLen * 0.02f, kneeY = bottom + legLen * 0.5f, ankleY = bottom + h * 0.05f;
            float LegX(float y, bool left, float fallback)
            {
                var runs = Runs(c, Mathf.RoundToInt(y), th);
                // Leg runs live between the outer leg edges; on the requested side take the widest one.
                Vector2Int? best = null;
                foreach (var r in runs)
                {
                    float mid = (r.x + r.y) * 0.5f;
                    if (mid < legsLeft - 2 || mid > legsRight + 2) continue;
                    if (left ? mid > cx : mid < cx) continue;
                    if (best == null || r.y - r.x > best.Value.y - best.Value.x) best = r;
                }
                return best == null ? fallback : (best.Value.x + best.Value.y) * 0.5f;
            }
            float legHalf = (legsRight - legsLeft) * 0.25f;
            // Character's left = image right.
            float lKnee = LegX(kneeY, false, cx + legHalf), rKnee = LegX(kneeY, true, cx - legHalf);
            float lAnkle = LegX(ankleY, false, lKnee), rAnkle = LegX(ankleY, true, rKnee);
            float lHip = legsApart ? LegX(crotchY - legLen * 0.08f, false, lKnee) : lKnee;
            float rHip = legsApart ? LegX(crotchY - legLen * 0.08f, true, rKnee) : rKnee;
            j[(int)Joint.LHip] = new Vector2(lHip, hipY);
            j[(int)Joint.RHip] = new Vector2(rHip, hipY);
            j[(int)Joint.LKnee] = new Vector2(lKnee, kneeY);
            j[(int)Joint.RKnee] = new Vector2(rKnee, kneeY);
            j[(int)Joint.LAnkle] = new Vector2(lAnkle, ankleY);
            j[(int)Joint.RAnkle] = new Vector2(rAnkle, ankleY);
            j[(int)Joint.LToe] = new Vector2(lAnkle + (lAnkle - cx) * 0.25f, bottom + 1);
            j[(int)Joint.RToe] = new Vector2(rAnkle + (rAnkle - cx) * 0.25f, bottom + 1);

            // ---- arms
            // Hands are searched above the shins so wide shoes are never mistaken for hands.
            if (!Arm(c, th, true, cx, legsLeft, legsRight, shoulderTopY, shinY, j)) return null;
            if (!Arm(c, th, false, cx, legsLeft, legsRight, shoulderTopY, shinY, j)) return null;
            return j;
        }

        /// <summary>
        /// Arm on one side. left = character's left (image right). Finds the hand as the lowest opaque
        /// pixels outside the legs, then follows the arm's outer edge up to the shoulder.
        /// </summary>
        static bool Arm(AutoRig2DCore.SpriteContext c, float th, bool left, float cx, float legsLeft, float legsRight,
                        int shoulderTopY, int searchFrom, Vector2[] j)
        {
            float sign = left ? 1f : -1f;
            float bandEdge = left ? legsRight + 2 : legsLeft - 2;
            bool InBand(int x) => left ? x > bandEdge : x < bandEdge;

            // Hand bottom: lowest row (above the shins) with opaque pixels in the band outside the legs.
            int handBottom = -1;
            for (int y = searchFrom; y < shoulderTopY; y++)
            {
                for (int x = 0; x < c.width; x++)
                    if (InBand(x) && Op(c, x, y, th)) { handBottom = y; break; }
                if (handBottom >= 0) break;
            }
            if (handBottom < 0) return false;
            float armSpan = shoulderTopY - handBottom;
            if (armSpan < 10) return false;

            float OuterEdge(int y)
            {
                if (left) { for (int x = c.width - 1; x >= 0; x--) if (Op(c, x, y, th)) return x; }
                else { for (int x = 0; x < c.width; x++) if (Op(c, x, y, th)) return x; }
                return float.NaN;
            }
            float BandCenter(int y)
            {
                float s = 0; int k = 0;
                for (int x = 0; x < c.width; x++) if (InBand(x) && Op(c, x, y, th)) { s += x; k++; }
                return k > 0 ? s / k : float.NaN;
            }

            // Forearm thickness, measured where the arm is free of the body.
            int probeY = Mathf.RoundToInt(handBottom + armSpan * 0.3f);
            var probe = RunAtSide(c, probeY, left, th);
            float thick = probe.y >= probe.x ? probe.y - probe.x + 1 : armSpan * 0.12f;
            thick = Mathf.Clamp(thick, armSpan * 0.06f, armSpan * 0.3f);

            // Shoulder joint: half an arm-thickness inside the outer edge, just below the shoulder top.
            int shY = Mathf.RoundToInt(shoulderTopY - thick * 0.6f);
            float shEdge = OuterEdge(shY);
            if (float.IsNaN(shEdge)) return false;
            var shoulder = new Vector2(shEdge - sign * thick * 0.6f, shY);

            // Hand tip: centre of the hand at its lowest point.
            float hx = BandCenter(handBottom + 1);
            if (float.IsNaN(hx)) hx = BandCenter(handBottom);
            var tip = new Vector2(hx, handBottom + 1);

            // Medial path of the arm: outer edge minus half the thickness, from shoulder down to the hand.
            var path = new List<Vector2> { shoulder };
            for (int y = shY - 1; y > handBottom; y--)
            {
                float e = OuterEdge(y);
                if (float.IsNaN(e)) continue;
                var p = new Vector2(e - sign * thick * 0.5f, y);
                if ((p - path[path.Count - 1]).sqrMagnitude >= 9f) path.Add(p);
            }
            path.Add(tip);
            float total = 0;
            for (int i = 1; i < path.Count; i++) total += Vector2.Distance(path[i - 1], path[i]);
            Vector2 At(float f)
            {
                float target = total * f, acc = 0;
                for (int i = 1; i < path.Count; i++)
                {
                    float d = Vector2.Distance(path[i - 1], path[i]);
                    if (acc + d >= target) return Vector2.Lerp(path[i - 1], path[i], d > 0 ? (target - acc) / d : 0);
                    acc += d;
                }
                return path[path.Count - 1];
            }

            j[left ? (int)Joint.LShoulder : (int)Joint.RShoulder] = shoulder;
            j[left ? (int)Joint.LElbow : (int)Joint.RElbow] = At(0.44f);
            j[left ? (int)Joint.LWrist : (int)Joint.RWrist] = At(0.76f);
            j[left ? (int)Joint.LHand : (int)Joint.RHand] = tip;
            return true;
        }

        // ------------------------------------------------------------------ silhouette helpers

        static bool Op(AutoRig2DCore.SpriteContext c, int x, int y, float th)
            => x >= 0 && y >= 0 && x < c.width && y < c.height && c.alpha[y * c.width + x] > th;

        /// <summary>Opaque runs of a row, tiny gaps bridged.</summary>
        static List<Vector2Int> Runs(AutoRig2DCore.SpriteContext c, int y, float th)
        {
            var runs = new List<Vector2Int>();
            if (y < 0 || y >= c.height) return runs;
            int start = -1, last = -100, gap = Mathf.Max(2, c.width / 150);
            for (int x = 0; x < c.width; x++)
            {
                if (!Op(c, x, y, th)) continue;
                if (start < 0) start = x;
                else if (x - last > gap) { runs.Add(new Vector2Int(start, last)); start = x; }
                last = x;
            }
            if (start >= 0) runs.Add(new Vector2Int(start, last));
            return runs;
        }

        /// <summary>The run containing (or nearest to) x = cx.</summary>
        static Vector2Int RunAt(AutoRig2DCore.SpriteContext c, int y, float cx, float th)
        {
            Vector2Int best = new Vector2Int(1, 0); float bd = float.MaxValue;
            foreach (var r in Runs(c, y, th))
            {
                float d = cx < r.x ? r.x - cx : cx > r.y ? cx - r.y : 0;
                if (d < bd) { bd = d; best = r; }
            }
            return best;
        }

        /// <summary>Outermost run of a row on one side (left = image right).</summary>
        static Vector2Int RunAtSide(AutoRig2DCore.SpriteContext c, int y, bool left, float th)
        {
            var runs = Runs(c, y, th);
            if (runs.Count == 0) return new Vector2Int(1, 0);
            return left ? runs[runs.Count - 1] : runs[0];
        }
    }
}
