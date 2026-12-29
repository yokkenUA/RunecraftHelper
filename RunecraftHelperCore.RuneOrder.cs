namespace RunecraftHelper
{
    using System;
    using System.Collections.Generic;
    using System.Numerics;
    using System.Threading.Tasks;
    using ImGuiNET;

    // "Monolith order" window for the Runes strategy.
    //
    // Why it exists: the chain-aware reorder is a model, and players kept disagreeing with it ("it ended on
    // the 7-socket one, we wanted the 8"). So after a Run the plan's monolith order is SHOWN, and the player
    // can take it over: "Customize" turns the list editable -- drag rows to reorder, tick which monoliths the
    // tour visits, mark ONE as the finale (always last). While customizing, the Run button moves from the
    // detonator HUD to the bottom of this window, so it is obvious the plan has to be rebuilt from the list.
    //
    // The planner side: ExpFillRouteTargets makes the ticked monoliths the anchors (ForcedOrder), and
    // ComputeRouteSpine puts them in this order instead of running ExpChainReorder; FinaleKey goes last.
    // Keys are entity ids (the expTargetCache key == MonoView.EntityNum). State is per encounter: cleared on
    // an area change and when the active detonator switches (ExpRuneCustomReset).
    public sealed partial class RunecraftHelperCore
    {
        private bool expRuneCustom;
        private readonly List<long> expRuneOrder = new();
        private readonly HashSet<long> expRuneInclude = new();
        private long expRuneFinale;
        private List<long> expPlannedAnchorKeys = new();
        private HashSet<long> expPlannedMissed = new();
        private long expRuneHoverKey;
        private long expRuneDragKey;   // row being dragged (highlight only)
        private Vector2 expRuneWinPos;
        private bool expRuneWinPosKnown;
        private bool expRuneMapShownLast;
        private const float ExpRuneMapGap = 12f;

        private void ExpRuneCustomReset()
        {
            this.expRuneCustom = false;
            this.expRuneOrder.Clear();
            this.expRuneInclude.Clear();
            this.expRuneFinale = 0;
            this.expPlannedAnchorKeys = new List<long>();
            this.expPlannedMissed = new HashSet<long>();
            this.expRuneHoverKey = 0;
            lock (this.expRuneDistLock)
            {
                this.expRuneDistGen++;
                this.expRuneDistPos = new Dictionary<long, Vector2>();
                this.expRuneDist = new Dictionary<(long, long), float>();
                this.expRuneDetDist = new Dictionary<long, float>();
            }
        }

        // Part of the route fingerprint: editing the list marks the plan stale (Run*).
        private string ExpRuneCustomFingerprint()
        {
            if (!this.expRuneCustom || !this.ExpStrategyUsesRunes()) return string.Empty;
            var sb = new System.Text.StringBuilder("custom:");
            foreach (var k in this.expRuneOrder)
                if (this.expRuneInclude.Contains(k)) sb.Append(k).Append(',');
            return sb.Append("f").Append(this.expRuneFinale).ToString();
        }

        // The window (and the HUD Run hand-over) only exists for the Runes strategy, inside an unpressed
        // expedition, once there is a plan to show or a list being edited.
        private bool ExpRuneWindowActive() =>
            this.expHasDetonator && !this.expDetonatorActivated &&
            this.ExpActiveStrategy() == ExpStrategy.Runes &&
            (this.expRuneCustom || this.expPlannedAnchorKeys.Count > 0);

        // Is the HUD Run button handed over to the window?
        private bool ExpRunInRuneWindow() => this.expRuneCustom && this.ExpRuneWindowActive();

        // 1-based stop number of a monolith on the plan (for the map label), 0 = not a stop.
        // Filled by the window as it draws its rows, so the map shows exactly the numbers in the list.
        private readonly Dictionary<long, int> expRuneStopNo = new();

        private int ExpRuneOrderNumber(uint entityNum) =>
            this.ExpRuneWindowActive() && this.expRuneStopNo.TryGetValue(entityNum, out var n) ? n : 0;

        private bool ExpRuneOrderHovered(uint entityNum) =>
            this.expRuneHoverKey != 0 && this.expRuneHoverKey == entityNum && this.ExpRuneWindowActive();

        // Live monoliths of the active encounter, by entity id.
        private Dictionary<long, MonoView> ExpRuneOrderViews()
        {
            var map = new Dictionary<long, MonoView>();
            foreach (var v in this.monolithViews)
            {
                if (v.IsForeign) continue;
                if (v.HasPos && !this.ExpOwnedByActive(v.GridPos)) continue;
                map[v.EntityNum] = v;
            }

            return map;
        }

        // Rows in display order: the list being edited, or the plan's order followed by the monoliths the
        // plan does not visit (strongest rune first).
        private List<long> ExpRuneOrderRows(Dictionary<long, MonoView> views)
        {
            var rows = new List<long>();
            if (this.expRuneCustom)
            {
                foreach (var k in this.expRuneOrder) if (views.ContainsKey(k)) rows.Add(k);
                return rows;
            }

            foreach (var k in this.expPlannedAnchorKeys) if (views.ContainsKey(k)) rows.Add(k);
            var pts = this.RunePointsById();
            var rest = new List<(long Key, double Pts)>();
            foreach (var kv in views)
                if (!rows.Contains(kv.Key))
                    rest.Add((kv.Key, this.ExpAutoBestRunePoints(kv.Value, pts, out _)));
            rest.Sort((a, b) => b.Pts.CompareTo(a.Pts));
            foreach (var r in rest) rows.Add(r.Key);
            return rows;
        }

        // Runes this monolith could spread, strongest first (committed one only, once a recipe is locked).
        private List<(string Name, double Pts)> ExpRuneOrderRunes(MonoView v)
        {
            var list = new List<(string, double)>();
            this.RuneChainRouteUplift(v, out _, out _, out ulong mask, out _);
            var pts = this.RunePointsById();
            for (int id = 0; id < AllRuneNames.Length && id < 64; id++)
                if ((mask & (1UL << id)) != 0) list.Add((AllRuneNames[id], id < pts.Length ? pts[id] : 0.0));
            list.Sort((a, b) => b.Item2.CompareTo(a.Item2));
            return list;
        }

        private static Vector4 ExpRunePtsColor(double pts) =>
            pts >= 75 ? new Vector4(1f, 0.80f, 0.30f, 1f) :     // S/SS -- gold
            pts >= 50 ? new Vector4(0.78f, 0.55f, 1f, 1f) :     // A -- purple
            pts > 0 ? new Vector4(0.55f, 0.75f, 1f, 1f) :       // B/C -- blue
            new Vector4(0.6f, 0.6f, 0.6f, 1f);

        // ── Charge estimate ─────────────────────────────────────────────────────────────────────────────
        // Walkable distances between the listed monoliths (and from the detonator), computed ONCE in the
        // background with the planner's own A* (ExpTourDist: no path => 4x straight line, like the tour), and
        // redone only when a monolith appears or moves. With them, any order the player drags together is
        // priced instantly by the planner's own spine rule: charges = ceil(walk / placement distance)
        // (ComputeRouteSpine: "ceil(total / effDist) is its actual cost"). It ignores gates and spare charges,
        // hence the "~".
        private readonly object expRuneDistLock = new();
        private Dictionary<long, Vector2> expRuneDistPos = new();
        private Dictionary<(long, long), float> expRuneDist = new();
        private Dictionary<long, float> expRuneDetDist = new();
        private bool expRuneDistBusy;
        private int expRuneDistGen;   // bumped on reset, so a late result from the previous map is dropped
        private uint expRuneDistDetId;

        private void ExpRuneEnsureDistances(Dictionary<long, MonoView> views)
        {
            if (this.expRuneDistBusy || this.expWalkData == null) return;
            bool need = this.expRuneDistDetId != this.expActiveDetonatorId;
            if (!need)
            {
                lock (this.expRuneDistLock)
                {
                    foreach (var kv in views)
                    {
                        if (!kv.Value.HasPos) continue;
                        if (!this.expRuneDistPos.TryGetValue(kv.Key, out var p) || Vector2.Distance(p, kv.Value.GridPos) > 2f)
                        { need = true; break; }
                    }
                }
            }

            if (!need) return;

            var pos = new Dictionary<long, Vector2>();
            foreach (var kv in views) if (kv.Value.HasPos) pos[kv.Key] = kv.Value.GridPos;
            var snap = new ExpRouteInputs
            {
                WalkData = this.expWalkData, Bpr = this.expBpr, Doors = this.expDoors, DetonatorPos = this.expDetonatorPos,
            };
            int gen = this.expRuneDistGen;
            uint detId = this.expActiveDetonatorId;
            this.expRuneDistBusy = true;
            Task.Run(() =>
            {
                var keys = new List<long>(pos.Keys);
                var det = new float[keys.Count];
                var mat = new float[keys.Count, keys.Count];
                try
                {
                    Parallel.For(0, keys.Count, i =>
                    {
                        det[i] = ExpTourDist(snap, snap.DetonatorPos, pos[keys[i]]);
                        for (int j = i + 1; j < keys.Count; j++)
                        {
                            float d = ExpTourDist(snap, pos[keys[i]], pos[keys[j]]);
                            mat[i, j] = d;
                            mat[j, i] = d;
                        }
                    });
                }
                catch
                {
                    // a background throw must never take the plugin down; the column just stays empty
                }

                var dd = new Dictionary<long, float>();
                var dm = new Dictionary<(long, long), float>();
                for (int i = 0; i < keys.Count; i++)
                {
                    dd[keys[i]] = det[i];
                    for (int j = 0; j < keys.Count; j++) if (i != j) dm[(keys[i], keys[j])] = mat[i, j];
                }

                lock (this.expRuneDistLock)
                {
                    if (gen == this.expRuneDistGen)
                    {
                        this.expRuneDistPos = pos;
                        this.expRuneDetDist = dd;
                        this.expRuneDist = dm;
                        this.expRuneDistDetId = detId;
                    }

                    this.expRuneDistBusy = false;
                }
            });
        }

        // Cumulative charges to reach each stop of `stops` (in detonation order); -1 = distance not known yet.
        private Dictionary<long, int> ExpRuneChargesAlong(List<long> stops)
        {
            var res = new Dictionary<long, int>();
            var s = this.Settings;
            float effDist = this.ExpBasePlacementDistance() * (1f + (s.ExpPlacementDistancePct / 100f));
            if (effDist <= 1f) return res;
            float walk = 0f;
            bool known = true;
            long prev = 0;
            lock (this.expRuneDistLock)
            {
                foreach (var k in stops)
                {
                    float d;
                    if (known && (prev == 0 ? this.expRuneDetDist.TryGetValue(k, out d) : this.expRuneDist.TryGetValue((prev, k), out d)))
                        walk += d;
                    else
                        known = false;
                    res[k] = known ? (int)Math.Ceiling(walk / effDist) : -1;
                    prev = k;
                }
            }

            return res;
        }

        private void DrawExpRuneOrderWindow(string routeFp, bool routeStale)
        {
            this.expRuneHoverKey = 0;
            this.expRuneStopNo.Clear();
            if (!this.ExpRuneWindowActive()) return;

            var views = this.ExpRuneOrderViews();
            var rows = this.ExpRuneOrderRows(views);
            if (rows.Count == 0 && !this.expRuneCustom) return;
            this.ExpRuneEnsureDistances(views);

            ImGui.SetNextWindowPos(new Vector2(60f, 220f), ImGuiCond.FirstUseEver);

            // The mini-map opens on the LEFT of the list: move the window left by the map's width when it appears
            // (and back when it goes), so the list stays where the player had it instead of being pushed off-screen.
            bool wantMap = this.expRuneCustom;
            if (wantMap != this.expRuneMapShownLast && this.expRuneWinPosKnown)
            {
                float dx = this.ExpRuneMapSize().X + ExpRuneMapGap;
                var p = this.expRuneWinPos;
                p.X = Math.Max(0f, p.X + (wantMap ? -dx : dx));
                ImGui.SetNextWindowPos(p, ImGuiCond.Always);
            }

            this.expRuneMapShownLast = wantMap;
            const ImGuiWindowFlags flags = ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoFocusOnAppearing;
            if (!ImGui.Begin(this.Loc.Title("exp.order_title", "Monolith order", "RunecraftRuneOrder"), flags))
            {
                ImGui.End();
                return;
            }

            this.expRuneWinPos = ImGui.GetWindowPos();
            this.expRuneWinPosKnown = true;
            bool edit = this.expRuneCustom;

            // Customizing: the monolith mini-map on the LEFT of the list (RuneMap.cs). It draws from last frame's
            // stop sequence -- the list below renumbers after it -- which is invisible at 60 fps.
            bool mapShown = edit;
            if (mapShown)
            {
                ImGui.BeginGroup();
                this.DrawExpRuneMap(views);
                ImGui.EndGroup();
                ImGui.SameLine(0f, ExpRuneMapGap);
                ImGui.BeginGroup();
            }

            ImGui.TextDisabled(edit
                ? this.L("exp.order_hint_edit", "Drag the number to reorder. Tick = visit, ● = finale (last).")
                : this.L("exp.order_hint", "Planned detonation order. Customize to set your own."));

            var gray = new Vector4(0.55f, 0.55f, 0.55f, 1f);
            var red = new Vector4(1f, 0.40f, 0.35f, 1f);
            const ImGuiTableFlags tf = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingFixedFit;
            int budget = this.ExpEffectiveTotal();
            Dictionary<long, int> charges = new();
            int needTotal = -1;
            long lastStop = 0;   // the last stop of the order shown = its finale
            // Explicit outer width: a table left to fill the available width feeds the window's own width back
            // into its content size, and an auto-resizing window then shrinks only a little each frame (the
            // slow narrowing after Reset).
            float tableW = 34f + 24f + 230f + 34f + 56f + (5 * 2 * ImGui.GetStyle().CellPadding.X) + 2f;
            if (ImGui.BeginTable("##runeorder", 5, tf, new Vector2(tableW, 0f)))
            {
                ImGui.TableSetupColumn("#", ImGuiTableColumnFlags.WidthFixed, 34f);
                ImGui.TableSetupColumn("sockets", ImGuiTableColumnFlags.WidthFixed, 24f);
                ImGui.TableSetupColumn("runes", ImGuiTableColumnFlags.WidthFixed, 230f);
                ImGui.TableSetupColumn("charges", ImGuiTableColumnFlags.WidthFixed, 34f);
                ImGui.TableSetupColumn("ctl", ImGuiTableColumnFlags.WidthFixed, 56f);

                // Stop numbers first: the finale is numbered last wherever its row sits in the list.
                int stop = 0;
                long fin = edit && this.expRuneInclude.Contains(this.expRuneFinale) ? this.expRuneFinale : 0;
                foreach (var k in rows)
                {
                    bool vis = edit ? this.expRuneInclude.Contains(k) : this.expPlannedAnchorKeys.Contains(k);
                    if (vis && k != fin) this.expRuneStopNo[k] = ++stop;
                }

                if (fin != 0 && views.ContainsKey(fin)) this.expRuneStopNo[fin] = ++stop;

                // Charges to reach each stop, walking the stops in their numbered (detonation) order.
                var stops = new List<long>(this.expRuneStopNo.Keys);
                stops.Sort((a, b) => this.expRuneStopNo[a].CompareTo(this.expRuneStopNo[b]));
                charges = this.ExpRuneChargesAlong(stops);
                this.expRuneStopSeq.Clear();
                this.expRuneStopSeq.AddRange(stops);
                if (stops.Count > 0 && charges.TryGetValue(stops[^1], out var lastNeed)) needTotal = lastNeed;
                if (stops.Count > 0) lastStop = stops[^1];

                // Drag: the row being held, and every row's top edge on screen this frame. The drop slot is
                // the row whose band holds the mouse Y -- absolute, so the row follows the cursor exactly.
                // (The ImGui demo's "swap when the mouse leaves the item" fired every frame here: the handle
                // is narrow and rows are taller than it, so a small move skipped the row to the top.)
                int dragIdx = -1;
                var rowTop = new List<float>(rows.Count + 1);

                for (int i = 0; i < rows.Count; i++)
                {
                    long key = rows[i];
                    var v = views[key];
                    bool visit = edit ? this.expRuneInclude.Contains(key) : this.expPlannedAnchorKeys.Contains(key);
                    bool missed = !edit && this.expPlannedMissed.Contains(key);
                    // View mode: the plan's last stop IS its finale -- marked, so Customize starts from it.
                    bool finale = edit ? this.expRuneFinale == key : key == lastStop;

                    ImGui.TableNextRow();
                    ImGui.PushID((int)key);

                    // # -- the drag handle in edit mode.
                    ImGui.TableNextColumn();
                    rowTop.Add(ImGui.GetCursorScreenPos().Y);
                    string num = visit && this.expRuneStopNo.TryGetValue(key, out var no) ? $"{no}." : "–";
                    if (!visit) ImGui.PushStyleColor(ImGuiCol.Text, gray);
                    else if (missed) ImGui.PushStyleColor(ImGuiCol.Text, red);
                    bool held = edit && this.expRuneDragKey == key && ImGui.IsMouseDown(ImGuiMouseButton.Left);
                    // "###" -- the ID must NOT include the number: the number changes as the row moves, and a
                    // new ID drops the held state (the row then moved one slot per press). SpanAllColumns
                    // makes the whole row the handle; AllowOverlap keeps the tick/finale buttons clickable.
                    ImGui.PushStyleVar(ImGuiStyleVar.SelectableTextAlign, new Vector2(0f, 0.5f));
                    ImGui.Selectable(num + "###drag", held,
                                     edit ? ImGuiSelectableFlags.SpanAllColumns | ImGuiSelectableFlags.AllowOverlap
                                          : ImGuiSelectableFlags.SpanAllColumns,
                                     new Vector2(0f, ImGui.GetFrameHeight()));
                    ImGui.PopStyleVar();
                    if (!visit || missed) ImGui.PopStyleColor();
                    if (ImGui.IsItemHovered())
                    {
                        if (edit) ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeNS);
                        if (missed) ImGui.SetTooltip(this.L("exp.order_missed", "Not reached: out of charges"));
                    }

                    if (edit && ImGui.IsItemActive())
                    {
                        this.expRuneDragKey = key;
                        dragIdx = i;
                    }

                    bool rowHovered = ImGui.IsItemHovered();

                    // Sockets.
                    ImGui.TableNextColumn();
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextColored(visit ? new Vector4(1f, 1f, 1f, 1f) : gray,
                                      v.HoleCount > 0 ? v.HoleCount.ToString(System.Globalization.CultureInfo.InvariantCulture) : "?");
                    rowHovered |= ImGui.IsItemHovered();

                    // Runes the monolith can spread, strongest first; "(locked)" once a recipe is committed.
                    ImGui.TableNextColumn();
                    ImGui.AlignTextToFramePadding();
                    var runes = this.ExpRuneOrderRunes(v);
                    if (runes.Count == 0)
                    {
                        ImGui.TextColored(gray, this.L("exp.order_no_rune", "no rune"));
                        rowHovered |= ImGui.IsItemHovered();
                    }
                    else
                    {
                        for (int r = 0; r < runes.Count && r < 3; r++)
                        {
                            if (r > 0) { ImGui.SameLine(0f, 4f); ImGui.TextColored(gray, "|"); ImGui.SameLine(0f, 4f); }
                            ImGui.TextColored(ExpRunePtsColor(runes[r].Pts), $"{runes[r].Name} {runes[r].Pts:F0}");
                            rowHovered |= ImGui.IsItemHovered();
                        }

                        if (!string.IsNullOrEmpty(this.RuneChainLockedRune(v)))
                        {
                            ImGui.SameLine(0f, 6f);
                            ImGui.TextColored(gray, this.L("exp.order_locked", "(locked)"));
                        }
                    }

                    // Charges needed to get here (cumulative), red past the budget.
                    ImGui.TableNextColumn();
                    if (visit && charges.TryGetValue(key, out var need))
                    {
                        ImGui.AlignTextToFramePadding();
                        if (need < 0) ImGui.TextColored(gray, "…");
                        else ImGui.TextColored(need > budget ? red : gray, $"~{need}");
                        if (ImGui.IsItemHovered())
                            ImGui.SetTooltip(this.L("exp.order_charges_tip", "Charges to reach this monolith (estimate)"));
                    }

                    // Controls: visit tick + finale marker (edit), or nothing.
                    ImGui.TableNextColumn();
                    if (edit)
                    {
                        bool inc = visit;
                        if (ImGui.Checkbox("##inc", ref inc))
                        {
                            if (inc) this.expRuneInclude.Add(key);
                            else
                            {
                                this.expRuneInclude.Remove(key);
                                if (this.expRuneFinale == key) this.expRuneFinale = 0;
                            }
                        }

                        if (ImGui.IsItemHovered()) ImGui.SetTooltip(this.L("exp.order_visit", "Visit this monolith"));
                        ImGui.SameLine(0f, 4f);
                        if (ImGui.RadioButton("##fin", finale))
                        {
                            // One finale at most; clicking it again clears it. A finale is always visited.
                            this.expRuneFinale = finale ? 0 : key;
                            if (!finale) this.expRuneInclude.Add(key);
                        }

                        if (ImGui.IsItemHovered()) ImGui.SetTooltip(this.L("exp.order_finale", "Finale: detonate this one LAST"));
                    }
                    else
                    {
                        // Read-only mirror of the edit controls: what Customize will start from.
                        ImGui.BeginDisabled();
                        bool inc = visit;
                        ImGui.Checkbox("##inc", ref inc);
                        ImGui.SameLine(0f, 4f);
                        ImGui.RadioButton("##fin", finale);
                        ImGui.EndDisabled();
                    }

                    if (rowHovered) this.expRuneHoverKey = key;
                    ImGui.PopID();
                }

                rowTop.Add(ImGui.GetCursorScreenPos().Y);   // bottom of the last row
                ImGui.EndTable();

                if (dragIdx >= 0)
                {
                    float my = ImGui.GetMousePos().Y;
                    int target = 0;
                    while (target < rows.Count - 1 && my >= rowTop[target + 1]) target++;
                    if (target != dragIdx)
                    {
                        var list = new List<long>(rows);
                        long moving = list[dragIdx];
                        list.RemoveAt(dragIdx);
                        list.Insert(target, moving);
                        foreach (var k in this.expRuneOrder) if (!list.Contains(k)) list.Add(k);   // off-screen keys keep their place at the end
                        this.expRuneOrder.Clear();
                        this.expRuneOrder.AddRange(list);
                    }
                }
                else if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
                {
                    this.expRuneDragKey = 0;
                }
            }

            if (needTotal >= 0 && budget > 0)
            {
                int left = budget - needTotal;
                if (left >= 0)
                    ImGui.TextColored(new Vector4(0.45f, 0.85f, 0.45f, 1f),
                        string.Format(this.L("exp.order_charges_ok", "Charges: ~{0} of {1}, ~{2} left for flags and chests"), needTotal, budget, left));
                else
                    ImGui.TextColored(red,
                        string.Format(this.L("exp.order_charges_short", "Charges: ~{0} of {1}, ~{2} short: the red ones will not be reached"), needTotal, budget, -left));
            }
            else if (this.expRuneDistBusy)
            {
                ImGui.TextDisabled(this.L("exp.order_charges_busy", "Measuring distances..."));
            }

            ImGui.Separator();
            if (!edit)
            {
                if (ImGui.Button(this.L("exp.order_customize", "Customize"), new Vector2(tableW, 0f)))
                {
                    this.expRuneOrder.Clear();
                    this.expRuneOrder.AddRange(rows);
                    this.expRuneInclude.Clear();
                    foreach (var k in this.expPlannedAnchorKeys) this.expRuneInclude.Add(k);
                    this.expRuneFinale = lastStop;   // the plan's last monolith stays the finale until changed
                    this.expRuneCustom = true;
                }
            }
            else
            {
                // Newly streamed-in monoliths join the bottom of the list, unticked.
                foreach (var k in views.Keys)
                    if (!this.expRuneOrder.Contains(k)) this.expRuneOrder.Add(k);

                float w = tableW;
                float resetW = ImGui.CalcTextSize(this.L("exp.order_reset", "Reset")).X + 16f;
                var runSize = new Vector2(Math.Max(60f, w - resetW - ImGui.GetStyle().ItemSpacing.X), ImGui.GetFrameHeight() + 6f);
                if (this.expComputing)
                {
                    ImGui.BeginDisabled();
                    ImGui.Button(this.L("exp.cooking", "Cooking...") + "##order", runSize);
                    ImGui.EndDisabled();
                }
                else
                {
                    if (routeStale)
                    {
                        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.20f, 0.55f, 0.20f, 1f));
                        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.26f, 0.70f, 0.26f, 1f));
                        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.16f, 0.45f, 0.16f, 1f));
                    }

                    if (ImGui.Button((routeStale ? this.L("exp.run_stale", "Run*") : this.L("exp.run", "Run")) + "##order", runSize))
                        this.LaunchRouteCompute(routeFp);
                    if (routeStale) ImGui.PopStyleColor(3);
                }

                ImGui.SameLine();
                if (ImGui.Button(this.L("exp.order_reset", "Reset") + "##order", new Vector2(resetW, runSize.Y)))
                {
                    // Back to the planner's own order; the Run button returns to the detonator HUD.
                    this.expRuneCustom = false;
                    this.expRuneOrder.Clear();
                    this.expRuneInclude.Clear();
                    this.expRuneFinale = 0;
                }

                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(this.L("exp.order_reset_hint", "Drop your list and let the planner order the monoliths again"));
            }

            if (mapShown) ImGui.EndGroup();
            ImGui.End();
        }
    }
}
