namespace RunecraftHelper
{
    using System;
    using System.Collections.Generic;
    using System.Numerics;
    using ImGuiNET;

    // Mini-map next to the "Monolith order" list while customizing (user request 2026-12-29): the list alone has no
    // visual link to WHERE a monolith stands, so ordering it meant cross-checking the game map row by row. The map
    // draws every monolith of the encounter at its position (same 38.7° projection as the in-game large map), the
    // detonator, a faint walkable backdrop and the tour as a polyline, and edits the SAME list state
    // (expRuneOrder / expRuneInclude / expRuneFinale) the table edits:
    //   * drag a route segment onto a monolith  -> the tour goes through it there (inserted between the two ends);
    //   * drag a monolith onto a route segment   -> it moves there (an unvisited one joins the tour there);
    //   * click a monolith                       -> visit on / off (a new visit joins at the end);
    //   * right-click a monolith                 -> finale on / off (always detonated last).
    public sealed partial class RunecraftHelperCore
    {
        // Stops in detonation order, as numbered by the list this frame (filled by DrawExpRuneOrderWindow).
        private readonly List<long> expRuneStopSeq = new();

        private int expMapDragKind;      // 0 none, 1 = a route segment, 2 = a monolith
        private int expMapDragSeg;       // kind 1: index of the stop the segment ENDS at (0 = detonator -> stop 0)
        private long expMapDragNode;     // kind 2: the monolith
        private Vector2 expMapPressPos;

        // View: zoom 1 = the whole encounter fits; pan in screen px. Wheel zooms about the cursor, dragging empty
        // space (or the middle button) pans, double-click on empty space fits again. Reset on a new area.
        private float expMapZoom = 1f;
        private Vector2 expMapPan;
        private string expMapViewArea = string.Empty;

        // Walkable backdrop: grid cells sampled on a stride, rebuilt only when the framed area changes.
        private readonly List<Vector2> expMapBg = new();
        private string expMapBgSig = string.Empty;
        private int expMapBgStride = 1;

        private static readonly float ExpMapCos = (float)Math.Cos(38.7 * Math.PI / 180.0);
        private static readonly float ExpMapSin = (float)Math.Sin(38.7 * Math.PI / 180.0);

        // Grid -> map plane, the large map's projection without the height term.
        private Vector2 ExpRuneMapSize()
        {
            float fs = ImGui.GetFontSize();
            return new Vector2(fs * 38f, fs * 29f);
        }

        private static Vector2 ExpMapIso(Vector2 g) => new((g.X - g.Y) * ExpMapCos, -(g.X + g.Y) * ExpMapSin);

        private const uint MapRouteCol = 0xFF33D6F5u;      // ABGR: the route yellow of the in-game overlay
        private const uint MapPreviewCol = 0xFF66FF66u;    // drag preview, green
        private const uint MapDetCol = 0xFF3399FFu;        // detonator, orange

        private static float ExpDistToSegment(Vector2 p, Vector2 a, Vector2 b)
        {
            var ab = b - a;
            float len2 = ab.LengthSquared();
            float t = len2 > 1e-4f ? Math.Clamp(Vector2.Dot(p - a, ab) / len2, 0f, 1f) : 0f;
            return Vector2.Distance(p, a + (ab * t));
        }

        private static uint ExpVec4ToU32(Vector4 c) =>
            ((uint)(c.W * 255f) << 24) | ((uint)(c.Z * 255f) << 16) | ((uint)(c.Y * 255f) << 8) | (uint)(c.X * 255f);

        private void ExpMapEnsureBackdrop(Vector2 gMin, Vector2 gMax)
        {
            var data = this.expWalkData;
            if (data == null) { this.expMapBg.Clear(); this.expMapBgSig = string.Empty; return; }
            string sig = $"{this.expCachedAreaHash}|{(int)gMin.X / 16},{(int)gMin.Y / 16}|{(int)gMax.X / 16},{(int)gMax.Y / 16}|{data.Length}";
            if (sig == this.expMapBgSig) return;
            this.expMapBgSig = sig;
            this.expMapBg.Clear();
            float w = gMax.X - gMin.X, h = gMax.Y - gMin.Y;
            if (w <= 0 || h <= 0) return;
            // ~9000 samples at most: one AddRectFilled each per frame.
            int stride = Math.Max(2, (int)Math.Ceiling(Math.Sqrt(w * h / 9000.0)));
            this.expMapBgStride = stride;
            for (float y = gMin.Y; y <= gMax.Y; y += stride)
                for (float x = gMin.X; x <= gMax.X; x += stride)
                {
                    var g = new Vector2(x, y);
                    if (ExpIsWalkable(data, this.expBpr, null, g)) this.expMapBg.Add(g);
                }
        }

        // Put `seq` (the new visit order) into the list state: it becomes the ticked rows in that order, the rest
        // keep their relative order after it. A finale moved off the end stops being the finale.
        private void ExpRuneApplySeq(List<long> seq)
        {
            if (this.expRuneFinale != 0 && (seq.Count == 0 || seq[^1] != this.expRuneFinale)) this.expRuneFinale = 0;
            var rest = new List<long>();
            foreach (var k in this.expRuneOrder) if (!seq.Contains(k)) rest.Add(k);
            this.expRuneOrder.Clear();
            this.expRuneOrder.AddRange(seq);
            this.expRuneOrder.AddRange(rest);
            this.expRuneInclude.Clear();
            foreach (var k in seq) this.expRuneInclude.Add(k);
        }

        // Insert / move `node` so it is detonated right before seq[segEnd] (segEnd == seq.Count = at the end).
        private void ExpRuneInsertAt(long node, int segEnd)
        {
            var seq = new List<long>(this.expRuneStopSeq);
            if (segEnd < 0 || segEnd > seq.Count) return;
            long before = segEnd < seq.Count ? seq[segEnd] : 0;
            if (before == node) return;
            seq.Remove(node);
            int at = before != 0 ? seq.IndexOf(before) : seq.Count;
            if (at < 0) return;
            seq.Insert(at, node);
            this.ExpRuneApplySeq(seq);
        }

        private void DrawExpRuneMap(Dictionary<long, MonoView> views)
        {
            var pos = new Dictionary<long, Vector2>();
            foreach (var kv in views) if (kv.Value.HasPos) pos[kv.Key] = kv.Value.GridPos;
            if (pos.Count == 0) return;
            bool hasDet = this.expHasDetonator;
            var detG = this.expDetonatorPos;

            // Frame: every monolith + the detonator, in the projected plane.
            var gMin = new Vector2(float.MaxValue);
            var gMax = new Vector2(float.MinValue);
            var iMin = new Vector2(float.MaxValue);
            var iMax = new Vector2(float.MinValue);
            void Grow(Vector2 g)
            {
                gMin = Vector2.Min(gMin, g); gMax = Vector2.Max(gMax, g);
                var i = ExpMapIso(g);
                iMin = Vector2.Min(iMin, i); iMax = Vector2.Max(iMax, i);
            }

            foreach (var g in pos.Values) Grow(g);
            if (hasDet) Grow(detG);

            float fs = ImGui.GetFontSize();
            var size = this.ExpRuneMapSize();
            float pad = fs * 3f;
            var span = Vector2.Max(iMax - iMin, new Vector2(1f));
            float scale = Math.Min((size.X - (2 * pad)) / span.X, (size.Y - (2 * pad)) / span.Y);
            var origin = ImGui.GetCursorScreenPos();
            var center = origin + (size * 0.5f);
            var isoC = (iMin + iMax) * 0.5f;
            if (this.expMapViewArea != this.expCachedAreaHash)
            {
                this.expMapViewArea = this.expCachedAreaHash;
                this.expMapZoom = 1f;
                this.expMapPan = Vector2.Zero;
            }

            ImGui.InvisibleButton("##runemap", size,
                ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonRight | ImGuiButtonFlags.MouseButtonMiddle);
            bool hovered = ImGui.IsItemHovered();
            bool itemActivated = ImGui.IsItemActivated();
            bool activated = itemActivated && ImGui.IsMouseClicked(ImGuiMouseButton.Left);
            bool active = ImGui.IsItemActive();
            bool released = ImGui.IsItemDeactivated();
            var mouse = ImGui.GetMousePos();
            var io = ImGui.GetIO();

            // Zoom about the cursor: the point under the mouse stays put.
            if (hovered && io.MouseWheel != 0f)
            {
                float z0 = this.expMapZoom;
                float z1 = Math.Clamp(z0 * MathF.Pow(1.25f, io.MouseWheel), 1f, 16f);
                if (z1 != z0)
                {
                    this.expMapPan = mouse - center - ((mouse - center - this.expMapPan) * (z1 / z0));
                    this.expMapZoom = z1;
                }
            }

            if (this.expMapZoom <= 1.0001f) this.expMapPan = Vector2.Zero;
            float zs = scale * this.expMapZoom;
            var panNow = this.expMapPan;
            Vector2 P(Vector2 g) => center + panNow + ((ExpMapIso(g) - isoC) * zs);

            var dl = ImGui.GetWindowDrawList();
            dl.PushClipRect(origin, origin + size, true);
            dl.AddRectFilled(origin, origin + size, 0xE0141414u, 6f);
            dl.AddRect(origin, origin + size, 0x50FFFFFFu, 6f);

            // Walkable backdrop: the framed area plus a margin, so the monoliths do not float in a void.
            float margin = pad / Math.Max(scale, 1e-3f);
            this.ExpMapEnsureBackdrop(gMin - new Vector2(margin), gMax + new Vector2(margin));
            float half = Math.Max(1f, this.expMapBgStride * zs * 0.55f);
            var vMax = origin + size;
            foreach (var g in this.expMapBg)
            {
                var p = P(g);
                if (p.X < origin.X - half || p.Y < origin.Y - half || p.X > vMax.X + half || p.Y > vMax.Y + half) continue;
                dl.AddRectFilled(p - new Vector2(half), p + new Vector2(half), 0x26FFFFFFu);
            }

            // The tour: detonator -> stop 0 -> ... ; segment i ends at stop i.
            var seq = new List<long>();
            foreach (var k in this.expRuneStopSeq) if (pos.ContainsKey(k)) seq.Add(k);
            var segA = new List<Vector2>();
            var segB = new List<Vector2>();
            for (int i = 0; i < seq.Count; i++)
            {
                Vector2 a = i == 0 ? (hasDet ? P(detG) : P(pos[seq[0]])) : P(pos[seq[i - 1]]);
                segA.Add(a);
                segB.Add(P(pos[seq[i]]));
            }

            // What is under the mouse: a monolith first (they sit on the segment ends), then a segment.
            float nodeR = fs * 0.78f;
            long nodeHit = 0;
            float best = nodeR + 4f;
            foreach (var kv in pos)
            {
                float d = Vector2.Distance(P(kv.Value), mouse);
                if (d < best) { best = d; nodeHit = kv.Key; }
            }

            int segHit = -1;
            if (nodeHit == 0)
            {
                float bestS = 7f;
                for (int i = 0; i < segA.Count; i++)
                {
                    float d = ExpDistToSegment(mouse, segA[i], segB[i]);
                    if (d < bestS) { bestS = d; segHit = i; }
                }
            }

            if (!hovered && !active) { nodeHit = 0; segHit = -1; }

            if (activated)
            {
                this.expMapPressPos = mouse;
                if (nodeHit != 0) { this.expMapDragKind = 2; this.expMapDragNode = nodeHit; }
                else if (segHit >= 0) { this.expMapDragKind = 1; this.expMapDragSeg = segHit; }
                else this.expMapDragKind = 3;   // empty space: pan
            }
            else if (itemActivated && ImGui.IsMouseClicked(ImGuiMouseButton.Middle))
            {
                this.expMapPressPos = mouse;
                this.expMapDragKind = 3;
            }

            if (active && this.expMapDragKind == 3 && this.expMapZoom > 1.0001f) this.expMapPan += io.MouseDelta;

            // Double-click on empty space: fit everything again.
            if (hovered && nodeHit == 0 && segHit < 0 && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
            {
                this.expMapZoom = 1f;
                this.expMapPan = Vector2.Zero;
            }

            bool panning = this.expMapDragKind == 3;
            bool moved = !panning && Vector2.Distance(mouse, this.expMapPressPos) > 5f;
            for (int i = 0; i < segA.Count; i++)
            {
                bool lifted = active && moved && this.expMapDragKind == 1 && this.expMapDragSeg == i;
                bool hot = !active && segHit == i;
                dl.AddLine(segA[i], segB[i], lifted ? 0x60FFFFFFu : MapRouteCol, hot ? 4f : 2.5f);
                var mid = (segA[i] + segB[i]) * 0.5f;
                dl.AddCircleFilled(mid, hot ? 5f : 3.5f, MapRouteCol);
            }

            // Drag preview.
            if (active && moved)
            {
                if (this.expMapDragKind == 1 && this.expMapDragSeg < segA.Count)
                {
                    dl.AddLine(segA[this.expMapDragSeg], mouse, MapPreviewCol, 2.5f);
                    dl.AddLine(mouse, segB[this.expMapDragSeg], MapPreviewCol, 2.5f);
                }
                else if (this.expMapDragKind == 2 && pos.TryGetValue(this.expMapDragNode, out var ng))
                {
                    dl.AddLine(P(ng), mouse, MapPreviewCol, 2f);
                    dl.AddCircle(mouse, nodeR, MapPreviewCol, 20, 2f);
                }
            }

            // Detonator.
            if (hasDet)
            {
                var d = P(detG);
                float r = nodeR * 0.9f;
                dl.AddQuadFilled(d + new Vector2(0, -r), d + new Vector2(r, 0), d + new Vector2(0, r), d + new Vector2(-r, 0), MapDetCol);
                dl.AddText(d + new Vector2(r + 3f, -fs * 0.5f), MapDetCol, this.L("exp.map_det", "Detonator"));
            }

            // Monoliths: ring tinted by the best rune, stop number inside. Labels in a second pass, so no node
            // circle is drawn over a neighbour's label.
            var font = ImGui.GetFont();
            float numPx = fs * 1.05f;
            float lblPx = fs;
            var gray = new Vector4(0.55f, 0.55f, 0.55f, 1f);
            var labels = new List<(Vector2 C, string Sk, List<(string Name, double Pts)> Runes, bool Visit, bool Hot)>();
            foreach (var kv in pos)
            {
                long key = kv.Key;
                var v = views[key];
                var c = P(kv.Value);
                bool visit = this.expRuneInclude.Contains(key);
                bool fin = this.expRuneFinale == key && visit;
                var runes = this.ExpRuneOrderRunes(v);
                var ringV = runes.Count > 0 ? ExpRunePtsColor(runes[0].Pts) : gray;
                if (!visit) ringV = new Vector4(ringV.X, ringV.Y, ringV.Z, 0.5f);
                uint ring = ExpVec4ToU32(ringV);
                bool hot = key == nodeHit || this.expRuneHoverKey == key;

                dl.AddCircleFilled(c, nodeR, visit ? 0xF0181818u : 0xB0181818u, 28);
                dl.AddCircle(c, nodeR, hot ? 0xFFFFFFFFu : ring, 28, hot ? 3.5f : 2.5f);
                if (fin) dl.AddCircle(c, nodeR + 4.5f, ring, 28, 2.5f);

                int no = this.expRuneStopSeq.IndexOf(key) + 1;   // numbered as the list numbered it last frame
                if (visit && no > 0)
                {
                    string ns = no.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    var ts = ImGui.CalcTextSize(ns) * (numPx / fs);
                    var at = c - (ts * 0.5f);
                    dl.AddText(font, numPx, at + new Vector2(1f, 1f), 0xFF000000u, ns);
                    dl.AddText(font, numPx, at, 0xFFFFFFFFu, ns);
                }

                string sk = v.HoleCount > 0 ? v.HoleCount.ToString(System.Globalization.CultureInfo.InvariantCulture) : "?";
                labels.Add((c, sk, runes, visit, hot));
            }

            // Label pill, the in-game map style: ( 5 | Bond | Rebirth ) -- sockets on a darker segment in yellow,
            // then the two strongest runes in their tier colour. Flipped to the left near the right edge.
            float lk = lblPx / fs;
            float segPad = 5f;
            float h = lblPx + 6f;
            foreach (var l in labels)
            {
                var parts = new List<(string Text, uint Col, float W)>();
                for (int r = 0; r < l.Runes.Count && r < 2; r++)
                {
                    var col = ExpRunePtsColor(l.Runes[r].Pts);
                    if (!l.Visit) col.W = 0.6f;
                    parts.Add((l.Runes[r].Name, ExpVec4ToU32(col), ImGui.CalcTextSize(l.Runes[r].Name).X * lk));
                }

                float skW = (ImGui.CalcTextSize(l.Sk).X * lk) + (segPad * 2f);
                float total = skW;
                foreach (var pt in parts) total += pt.W + (segPad * 2f);

                var min = new Vector2(l.C.X + nodeR + 5f, l.C.Y - (h * 0.5f));
                if (min.X + total > origin.X + size.X - 4f) min.X = l.C.X - nodeR - 5f - total;
                var max = min + new Vector2(total, h);
                uint bg = l.Visit ? 0xE6000000u : 0xA0000000u;
                dl.AddRectFilled(min, max, bg, 6f);
                if (l.Hot) dl.AddRect(min, max, 0xFFFFFFFFu, 6f, ImDrawFlags.None, 1.5f);
                float ty = min.Y + ((h - lblPx) * 0.5f);

                var skMax = new Vector2(min.X + skW, max.Y);
                dl.AddRectFilled(min, skMax, 0x66000000u, 6f, parts.Count > 0 ? ImDrawFlags.RoundCornersLeft : ImDrawFlags.RoundCornersAll);
                dl.AddText(font, lblPx, new Vector2(min.X + segPad, ty), l.Visit ? MapPillSocketCol : 0x9933E6FFu, l.Sk);
                float pen = skMax.X;
                foreach (var pt in parts)
                {
                    dl.AddLine(new Vector2(pen, min.Y + 3f), new Vector2(pen, max.Y - 3f), MapPillDivider, 1f);
                    dl.AddText(font, lblPx, new Vector2(pen + segPad + 1f, ty + 1f), 0xFF000000u, pt.Text);
                    dl.AddText(font, lblPx, new Vector2(pen + segPad, ty), pt.Col, pt.Text);
                    pen += pt.W + (segPad * 2f);
                }
            }

            if (this.expMapZoom > 1.0001f)
            {
                string zt = $"x{this.expMapZoom:0.0}";
                var zsz = ImGui.CalcTextSize(zt);
                dl.AddText(new Vector2(origin.X + size.X - zsz.X - 6f, origin.Y + 4f), 0xA0FFFFFFu, zt);
            }

            dl.PopClipRect();

            // Hover: the in-game map outlines the same monolith; the tooltip lists all its runes.
            if (hovered && nodeHit != 0 && !(active && moved))
            {
                this.expRuneHoverKey = nodeHit;
                var runes = this.ExpRuneOrderRunes(views[nodeHit]);
                ImGui.BeginTooltip();
                ImGui.Text(this.LF("exp.map_tip_sockets", "{0} sockets", views[nodeHit].HoleCount));
                foreach (var r in runes) ImGui.TextColored(ExpRunePtsColor(r.Pts), $"{r.Name} {r.Pts:F0}");
                ImGui.TextDisabled(this.L("exp.map_tip_ctl", "Click: visit on/off · Right-click: finale"));
                ImGui.EndTooltip();
            }

            // Right-click: finale toggle (a finale is always visited).
            if (hovered && nodeHit != 0 && ImGui.IsMouseClicked(ImGuiMouseButton.Right))
            {
                if (this.expRuneFinale == nodeHit) this.expRuneFinale = 0;
                else { this.expRuneFinale = nodeHit; this.expRuneInclude.Add(nodeHit); }
            }

            if (released && this.expMapDragKind != 0)
            {
                if (!moved)
                {
                    // A click on a monolith: visit on / off.
                    if (this.expMapDragKind == 2)
                    {
                        long k = this.expMapDragNode;
                        if (this.expRuneInclude.Contains(k))
                        {
                            this.expRuneInclude.Remove(k);
                            if (this.expRuneFinale == k) this.expRuneFinale = 0;
                        }
                        else
                        {
                            // Joins at the end of the tour (before a finale, which is numbered last anyway).
                            var s = new List<long>(this.expRuneStopSeq);
                            long f = this.expRuneFinale;
                            if (f != 0 && s.Count > 0 && s[^1] == f) s.Insert(s.Count - 1, k); else s.Add(k);
                            this.ExpRuneApplySeq(s);
                        }
                    }
                }
                else if (this.expMapDragKind == 1)
                {
                    // Segment dropped on a monolith: route through it between the segment's ends.
                    if (nodeHit != 0 && this.expMapDragSeg < seq.Count)
                        this.ExpRuneInsertAt(nodeHit, this.expRuneStopSeq.IndexOf(seq[this.expMapDragSeg]));
                }
                else if (this.expMapDragKind == 2)
                {
                    // Monolith dropped on a segment: it moves there. Hit-test the segment at the drop point.
                    int drop = -1;
                    float bestS = 9f;
                    for (int i = 0; i < segA.Count; i++)
                    {
                        float d = ExpDistToSegment(mouse, segA[i], segB[i]);
                        if (d < bestS) { bestS = d; drop = i; }
                    }

                    if (drop >= 0) this.ExpRuneInsertAt(this.expMapDragNode, this.expRuneStopSeq.IndexOf(seq[drop]));
                }

                this.expMapDragKind = 0;
            }

            // Wrapped to the map's width: a wider hint would widen the group past the width the window shifts by.
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + size.X);
            ImGui.TextDisabled(this.L("exp.map_hint",
                "Drag a route line onto a monolith to pass through it there. Drag a monolith onto a line to move it there.\n" +
                "Click: visit on/off. Right-click: finale (last). Wheel: zoom. Drag empty space: pan. Double-click: fit."));
            ImGui.PopTextWrapPos();
        }
    }
}
