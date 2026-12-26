using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.Sound;

namespace GoneToPlaid
{
    // The people of a big colony in groups instead of one packed row of portraits: who needs help first, then the squads the player makes, the others,
    // slaves, prisoners, guests and enemies. One button for each group, below the debug buttons, in as many rows as it takes; a click opens its list of names.
    // Squads are kept in a file of the mod's own, so nothing of this gets into a save.
    public static class PeopleList
    {
        public sealed class Person { public Pawn pawn; public string name = "", say = "", tip = ""; public int state; public float health = 1f; public bool down; public List<Pawn> many; public int next; public Color color = Color.white; public bool head; }      // state: 0 well, 1 hurt or troubled, 2 in danger
        public sealed class Group { public string key = "", title = "", shown = ""; public string bad = ""; public Color color; public readonly List<Person> people = new List<Person>(); public int squad, danger, down, count; public bool open, colony; public Map map; public Rect chip, panel, inner; public int cols, rows; public float width, badWidth; public Vector2 scroll; }

        public const float ChipH = 26f, CellW = 158f, CellH = 22f, Gap = 4f; static readonly List<Group> groups = new List<Group>(), shown = new List<Group>(); static readonly Dictionary<string, bool> openNow = new Dictionary<string, bool> { { "help", true } }; static readonly Dictionary<string, Vector2> scrolls = new Dictionary<string, Vector2>();
        static readonly Dictionary<Pawn, Person> known = new Dictionary<Pawn, Person>(); static readonly List<Person> colony = new List<Person>(); static Map map; static bool dirty = true; static int listsAt = -999, frame = -1, turn; static float top;
        static Pawn dragged; static Vector2 dragFrom; static bool dragging; static Rect newSquad; static string warned = "";
        public static bool Off;      // (the benchmark can hold it off)
        public static long drawn; public static bool Broken;

        public static bool Active
        {
            get
            {
                if (Off || Broken || PlaidMod.Settings == null || !PlaidMod.Settings.peopleList || ColonyGroups.Loaded || Current.ProgramState != ProgramState.Playing || Find.CurrentMap == null || WorldRendererUtility.WorldSelected || !Find.PlaySettings.showColonistBar) return false;
                return Find.ColonistBar.Entries.Count >= PlaidMod.Settings.peopleListFrom;
            }
        }
        public static void Forget() { groups.Clear(); shown.Clear(); known.Clear(); colony.Clear(); map = null; dirty = true; dragged = null; dragging = false; Squads.Forget(); }

        // ---------------- who is where ----------------
        static readonly Color red = new Color(0.86f, 0.24f, 0.2f), amber = new Color(0.88f, 0.62f, 0.2f), calm = new Color(0.45f, 0.62f, 0.45f), blue = new Color(0.4f, 0.6f, 0.85f), grey = new Color(0.6f, 0.6f, 0.6f), orange = new Color(0.9f, 0.55f, 0.25f), violet = new Color(0.68f, 0.5f, 0.8f);
        static Person Of(Pawn p) { if (!known.TryGetValue(p, out var x)) { known[p] = x = new Person { pawn = p }; Look(x); } return x; }
        static Group New(string key, string title, Color c, bool colonists) { var g = new Group { key = key, title = title, color = c, colony = colonists, open = openNow.TryGetValue(key, out bool o) && o }; if (scrolls.TryGetValue(key, out var s)) g.scroll = s; groups.Add(g); return g; }

        // how somebody is
        static void Look(Person x)
        {
            var p = x.pawn; int state = 0; string say = ""; x.name = p.LabelShortCap; x.down = p.Downed; if (p.Dead) { x.state = 0; x.say = p.Corpse?.GetRotStage() == RotStage.Fresh ? "body fresh" : ""; x.health = 0f; x.down = false; return; }      // (his death has marked the lists already, see Patch_Dirty)
            void Is(int s, string what) { if (s > state || state == 0 && say == "") { state = Math.Max(state, s); say = what; } }
            var h = p.health; x.health = h.summaryHealth.SummaryHealthPercent; float bleed = h.hediffSet.BleedRateTotal; int left = bleed > 0.01f ? HealthUtility.TicksUntilDeathDueToBloodLoss(p) : int.MaxValue;
            if (left < 2500 * 12) Is(2, "bleeding, " + Math.Max(1, left / 2500) + " h"); if (p.IsBurning()) Is(2, "on fire"); if (p.InMentalState) Is(2, p.MentalStateDef.label); if (p.Downed) Is(2, "down"); if (h.hediffSet.HasTemperatureInjury(TemperatureInjuryStage.Serious)) Is(2, "too hot or cold");
            if (left != int.MaxValue) Is(1, "bleeding"); if (p.needs?.food != null && p.needs.food.Starving) Is(1, "starving"); if (state < 1 && h.HasHediffsNeedingTend()) Is(1, "needs care"); if (state < 1 && p.IsColonist && p.mindState?.mentalBreaker != null && p.mindState.mentalBreaker.BreakExtremeIsImminent) Is(1, "near breaking");
            if (say == "") { if (p.Drafted) say = "drafted"; else if (p.IsColonist && p.mindState != null && p.mindState.IsIdle) say = "idle"; } x.state = state; x.say = say;
        }
        static readonly Comparison<Person> byNeed = (a, b) => { int c = b.state.CompareTo(a.state); return c != 0 ? c : string.CompareOrdinal(a.name, b.name); };

        static void Lists()
        {
            dirty = false; listsAt = Time.frameCount; map = Find.CurrentMap; foreach (var g in groups) { openNow[g.key] = g.open; scrolls[g.key] = g.scroll; } groups.Clear(); colony.Clear(); Squads.Ready();
            var help = New("help", "Need help", red, true); var squads = new Group[10]; for (int i = 1; i <= 9; i++) if (Squads.Exists(i)) { squads[i] = New("squad" + i, i + "  " + Squads.Name(i), blue, true); squads[i].squad = i; } var rest = New("rest", "Colonists", calm, true); var slaves = New("slaves", "Slaves", orange, true); var dead = new List<Person>(); var others = new Dictionary<Map, Group>();
            foreach (var e in Find.ColonistBar.Entries)
            {
                if (e.pawn == null) continue; if (e.map != map) { if (e.map == null) continue; if (!others.TryGetValue(e.map, out var o)) { others[e.map] = o = new Group { key = "map" + e.map.uniqueID, title = e.map.Parent?.LabelCap ?? "another map", color = grey, map = e.map }; } o.count++; continue; }
                var x = Of(e.pawn); if (e.pawn.Dead) { Look(x); dead.Add(x); continue; } colony.Add(x); int s = Squads.Of(e.pawn); if (x.state == 2) help.people.Add(x); if (s > 0 && squads[s] != null) squads[s].people.Add(x); else if (e.pawn.IsSlaveOfColony) slaves.people.Add(x); else rest.people.Add(x);
            }
            var prisoners = New("prisoners", "Prisoners", orange, false); var guests = New("guests", "Guests", violet, false); var enemies = New("enemies", "Enemies", red, false); var me = Faction.OfPlayer; var kinds = new Dictionary<(Faction, PawnKindDef), Person>(); int foes = 0, foesDown = 0;
            foreach (var p in map.mapPawns.AllPawnsSpawned)
            {
                if (p.IsPrisonerOfColony) { var x = Of(p); Look(x); prisoners.people.Add(x); continue; } if (p.Faction == me) continue;
                if (p.HostileTo(me)) { if (p.Position.Fogged(map) || p.IsPsychologicallyInvisible()) continue; foes++; if (p.Downed) foesDown++; if (!kinds.TryGetValue((p.Faction, p.kindDef), out var k)) kinds[(p.Faction, p.kindDef)] = k = new Person { name = p.kindDef.LabelCap, many = new List<Pawn>(), color = p.Faction?.Color ?? Color.white }; k.many.Add(p); if (p.Downed) k.state++; continue; }
                if (p.RaceProps.Humanlike && !p.Position.Fogged(map)) { var x = Of(p); Look(x); guests.people.Add(x); }
            }
            foreach (var f in kinds.GroupBy(k => k.Key.Item1).OrderByDescending(f => f.Sum(k => k.Value.many.Count)))
            {
                var all = f.SelectMany(k => k.Value.many).ToList(); int down = f.Sum(k => k.Value.state); enemies.people.Add(new Person { head = true, name = f.Key == null ? "Wild" : f.Key.Name ?? f.Key.def.LabelCap, many = all, say = all.Count + (down > 0 ? ", " + down + " down" : ""), color = f.Key?.Color ?? grey });
                foreach (var k in f.OrderByDescending(k => k.Value.many.Count)) { var x = k.Value; x.say = x.many.Count + (x.state > 0 ? ", " + x.state + " down" : ""); x.state = 0; enemies.people.Add(x); }
            }
            foreach (var g in groups) { g.count = g.people.Count; if (g.key != "enemies") g.people.Sort(byNeed); } enemies.count = foes; enemies.down = foesDown; if (dead.Count > 0) { var g = New("dead", "Dead", grey, false); foreach (var x in dead) g.people.Add(x); g.count = dead.Count; g.people.Sort((a, b) => string.CompareOrdinal(a.name, b.name)); } foreach (var o in others.Values) groups.Add(o); if (known.Count > 4000 || known.Count > 200 && known.Count > 3 * (colony.Count + prisoners.count + guests.count)) known.Clear(); Titles();
        }
        static void Titles()
        {
            foreach (var g in groups)
            {
                int bad = 0, down = 0; foreach (var x in g.people) { if (x.state == 2) bad++; if (x.down) down++; } if (g.key == "enemies") down = g.down; g.danger = bad; string t = g.title + "  " + g.count, b = g.key == "help" ? "" : g.key == "enemies" ? (down > 0 ? down + " down" : "") : bad > 0 ? bad + "!" : ""; if (t == g.shown && b == g.bad && g.width > 0f) continue;
                g.shown = t; g.bad = b; g.width = -1f;
            }
        }
        static bool Shown(Group g) => g.count > 0 || g.squad > 0 || dragging && g.key == "rest";

        // once per picture: a part of the people is looked at again, the lists are made anew twice a second or when somebody comes or goes
        static void Update()
        {
            if (frame == Time.frameCount) return; frame = Time.frameCount; int old = frame - listsAt; if (Find.CurrentMap != map) { known.Clear(); dirty = true; old = 999; } if (dirty && old >= 10 || old >= 45) { Lists(); return; }
            int n = Math.Min(colony.Count, Math.Max(8, colony.Count / 30)); for (int i = 0; i < n; i++) { if (++turn >= colony.Count) turn = 0; Look(colony[turn]); } if (old % 15 == 14) Titles();
        }

        // ---------------- where everything goes ----------------
        // buttons side by side in the middle, as many rows as it takes; below them one list for each open group, never more than a good third of the screen
        public static float Arrange(List<Group> all, float screenW, float screenH, float from)
        {
            float room = Mathf.Max(480f, screenW - 520f), left = (screenW - room) / 2f, y = from; int i = 0;
            while (i < all.Count) { float w = 0f; int j = i; while (j < all.Count && (j == i || w + Gap + all[j].width <= room)) { w += (j == i ? 0f : Gap) + all[j].width; j++; } float x = left + (room - w) / 2f; for (; i < j; i++) { all[i].chip = new Rect(Mathf.Round(x), y, all[i].width, ChipH); x += all[i].width + Gap; } y += ChipH + 3f; }
            int most = (int)Math.Max(1f, Mathf.Floor(room / CellW)), open = 0; foreach (var g in all) { g.panel = default; if (g.open && g.people.Count > 0) open++; } if (open == 0) return y; int lines = Math.Max(3, (int)((screenH * 0.38f - (y - from)) / CellH)), each = Math.Max(2, lines / open);
            foreach (var g in all)
            {
                if (!g.open || g.people.Count == 0) continue; int n = g.people.Count; g.cols = Mathf.Clamp(Mathf.CeilToInt(n / 6f), Math.Min(n, Math.Min(4, most)), most); g.rows = (n + g.cols - 1) / g.cols; int seen = Math.Min(g.rows, g.key == "help" ? Math.Min(3, each) : each); float w = g.cols * CellW + (seen < g.rows ? 16f : 0f) + 8f, x = Mathf.Round((screenW - w) / 2f);
                if (y + seen * CellH + 8f > screenH * 0.72f) continue;      // no room left: its button stays, the list comes when another one is closed
                g.panel = new Rect(x, y, w, seen * CellH + 8f); g.inner = new Rect(0f, 0f, g.cols * CellW, g.rows * CellH); y += g.panel.height + 3f;
            }
            return y;
        }
        static Rect Cell(Group g, int i) => new Rect(i % g.cols * CellW, i / g.cols * CellH, CellW - 2f, CellH - 2f);

        // ---------------- drawing and clicks ----------------
        static void OnGUI()
        {
            var e = Event.current; Update(); if (e.type == EventType.Layout) return; var font = Text.Font; var anchor = Text.Anchor; bool wrap = Text.WordWrap; var color = GUI.color;
            try
            {
                Text.Font = GameFont.Small; Text.WordWrap = false; Text.Anchor = TextAnchor.MiddleLeft;
                if (e.type == EventType.Repaint || shown.Count == 0) { shown.Clear(); foreach (var g in groups) if (Shown(g)) { if (g.width <= 0f) { g.badWidth = g.bad == "" ? 0f : Text.CalcSize(g.bad).x + 8f; g.width = Mathf.Ceil(Text.CalcSize(g.shown).x + 30f + g.badWidth); } shown.Add(g); } top = Prefs.DevMode ? 34f : 6f; float end = Arrange(shown, UI.screenWidth, UI.screenHeight, top); bottom = end; drawnAt = Time.frameCount; newSquad = dragging && Squads.Free() > 0 ? new Rect(UI.screenWidth / 2f - 80f, end + 4f, 160f, ChipH) : default; }
                foreach (var g in shown) Chip(g, e); foreach (var g in shown) if (g.panel.height > 0f) Panel(g, e); Drag(e); drawn++;
            }
            finally { Text.Font = font; Text.Anchor = anchor; Text.WordWrap = wrap; GUI.color = color; }
        }
        static void Chip(Group g, Event e)
        {
            var r = g.chip; bool over = Mouse.IsOver(r); if (e.type == EventType.Repaint)
            {
                bool alarm = g.key == "help" || g.danger > 0 && g.colony; Widgets.DrawBoxSolid(r, over || dragging && g.squad > 0 && over ? new Color(0.27f, 0.3f, 0.34f, 0.95f) : new Color(0.13f, 0.15f, 0.17f, 0.88f)); Widgets.DrawBoxSolid(new Rect(r.x, r.y, 4f, r.height), alarm ? red : g.color); if (g.open) Widgets.DrawBoxSolid(new Rect(r.x, r.yMax - 2f, r.width, 2f), g.color);
                GUI.color = Color.white; Widgets.Label(new Rect(r.x + 10f, r.y, r.width - 10f, r.height), g.shown); if (g.bad != "") { GUI.color = g.key == "enemies" ? grey : red; Widgets.Label(new Rect(r.xMax - g.badWidth - 14f, r.y, g.badWidth, r.height), g.bad); } GUI.color = grey; Widgets.Label(new Rect(r.xMax - 15f, r.y, 14f, r.height), g.map != null ? ">" : g.open ? "-" : "+"); GUI.color = Color.white;
                if (over && !dragging) TooltipHandler.TipRegion(r, g.map != null ? "Click: go to this map." : g.colony ? "Click: open or close the list.\nDouble click or shift click: select all of them.\nRight click: more." : "Click: open or close the list."); return;
            }
            if (e.type != EventType.MouseDown || !over || Busy) return; if (e.button == 0)
            {
                if (g.map != null) { Current.Game.CurrentMap = g.map; SoundDefOf.MapSelected.PlayOneShotOnCamera(); } else if (g.colony && (e.shift || e.clickCount == 2)) { SelectAll(g.people); if (e.clickCount == 2) g.open = openNow[g.key] = !g.open; } else { g.open = openNow[g.key] = !g.open; (g.open ? SoundDefOf.TabOpen : SoundDefOf.TabClose).PlayOneShotOnCamera(); } e.Use();
            }
            else if (e.button == 1) { if (g.colony) Menu(g); e.Use(); }
        }
        static void Panel(Group g, Event e)
        {
            var r = g.panel; if (e.type == EventType.Repaint) Widgets.DrawBoxSolid(r, new Color(0.08f, 0.09f, 0.1f, 0.8f)); var area = r.ContractedBy(4f); bool roll = g.inner.height > area.height + 1f; if (roll) Widgets.BeginScrollView(area, ref g.scroll, g.inner, true); else GUI.BeginGroup(area);
            int first = roll ? Math.Max(0, (int)(g.scroll.y / CellH)) : 0, last = Math.Min(g.rows, first + (int)(area.height / CellH) + 2); bool inside = Mouse.IsOver(new Rect(0f, roll ? g.scroll.y : 0f, area.width, area.height));
            for (int i = first * g.cols; i < Math.Min(g.people.Count, last * g.cols); i++) One(g, g.people[i], Cell(g, i), e, inside);
            if (roll) Widgets.EndScrollView(); else GUI.EndGroup(); if (e.type == EventType.MouseDown && !Busy && Mouse.IsOver(r)) e.Use();
        }
        static void One(Group g, Person x, Rect r, Event e, bool inside)
        {
            bool over = inside && Mouse.IsOver(r); if (e.type == EventType.Repaint)
            {
                if (x.many != null) { if (x.head) Widgets.DrawBoxSolid(r, new Color(0.3f, 0.3f, 0.3f, 0.55f)); else Widgets.DrawBoxSolid(r, new Color(0.2f, 0.2f, 0.2f, 0.45f)); Widgets.DrawBoxSolid(new Rect(r.x, r.y, 3f, r.height), x.color); }
                else { Widgets.DrawBoxSolid(r, x.state == 2 ? new Color(0.42f, 0.13f, 0.11f, 0.75f) : x.state == 1 ? new Color(0.38f, 0.28f, 0.1f, 0.65f) : new Color(0.2f, 0.22f, 0.22f, 0.55f)); Widgets.DrawBoxSolid(new Rect(r.x, r.yMax - 2f, r.width * Mathf.Clamp01(x.health), 2f), x.health > 0.75f ? calm : x.health > 0.4f ? amber : red); if (Find.Selector.IsSelected(x.pawn)) { GUI.color = Color.white; Widgets.DrawBox(r); } }
                if (over) Widgets.DrawHighlight(r); float says = 0f; if (x.say != "") { Text.Font = GameFont.Tiny; Text.Anchor = TextAnchor.MiddleRight; GUI.color = x.state == 2 ? new Color(1f, 0.65f, 0.6f) : x.state == 1 ? new Color(1f, 0.82f, 0.5f) : grey; says = Mathf.Min(Text.CalcSize(x.say).x + 6f, r.width * 0.55f); Widgets.Label(new Rect(r.xMax - says - 3f, r.y, says, r.height), x.say); Text.Font = GameFont.Small; Text.Anchor = TextAnchor.MiddleLeft; }
                GUI.color = Color.white; Widgets.Label(new Rect(r.x + 6f, r.y, r.width - says - 8f, r.height), x.name); if (over && !dragging) TooltipHandler.TipRegion(r, x.many != null ? "Click: go to the next one of them." : "Click: select. Double click: go there.\nShift click: add to the selection.\nDrag onto a squad, or right click, to put into a squad."); return;
            }
            if (e.type != EventType.MouseDown || !over || Busy) return;
            if (x.many != null) { if (e.button == 0 && x.many.Count > 0) { for (int k = 0; k < x.many.Count; k++) { var q = x.many[x.next++ % x.many.Count]; if (q == null || q.Destroyed || !q.Spawned) continue; CameraJumper.TryJump(q); if (!Find.Targeter.IsTargeting) { Find.Selector.ClearSelection(); Find.Selector.Select(q); } break; } } e.Use(); return; }
            Thing t = x.pawn.Dead ? x.pawn.Corpse : x.pawn; if (t == null) { e.Use(); return; }
            if (e.button == 0) { if (e.clickCount == 2) CameraJumper.TryJump(t); else { if (e.shift && Find.Selector.IsSelected(t)) Find.Selector.Deselect(t); else { if (!e.shift) Find.Selector.ClearSelection(); if (t.Spawned) Find.Selector.Select(t); } if (g.colony && !x.pawn.Dead) { dragged = x.pawn; dragFrom = UI.MousePositionOnUIInverted; dragging = false; } } e.Use(); }
            else if (e.button == 1) { if (g.colony) Menu(x.pawn); e.Use(); }
        }
        // while a target or a place is being chosen, clicks go to the game (a name counts as the person, see TryGetEntryAt)
        static bool Busy => Find.Targeter.IsTargeting || Find.DesignatorManager.SelectedDesignator != null;

        static void Drag(Event e)
        {
            if (dragged == null) return; var at = UI.MousePositionOnUIInverted; if (!Input.GetMouseButton(0) && e.type == EventType.Repaint) { if (!dragging) { dragged = null; return; } Drop(at); return; } if (!dragging && (at - dragFrom).sqrMagnitude > 100f) { dragging = true; }
            if (!dragging) return; if (e.type == EventType.MouseUp && e.button == 0) { Drop(at); e.Use(); return; } if (e.type == EventType.MouseDrag) { e.Use(); return; } if (e.type != EventType.Repaint) return;
            var who = Moved(); if (newSquad.width > 0f) { Widgets.DrawBoxSolid(newSquad, newSquad.Contains(at) ? new Color(0.27f, 0.4f, 0.5f, 0.95f) : new Color(0.13f, 0.2f, 0.26f, 0.9f)); Text.Anchor = TextAnchor.MiddleCenter; Widgets.Label(newSquad, "+ new squad"); Text.Anchor = TextAnchor.MiddleLeft; }
            var tag = new Rect(at.x + 14f, at.y + 8f, 170f, 22f); Widgets.DrawBoxSolid(tag, new Color(0f, 0f, 0f, 0.75f)); Widgets.Label(new Rect(tag.x + 6f, tag.y, tag.width, tag.height), who.Count == 1 ? who[0].LabelShortCap : who.Count + " people");
        }
        static List<Pawn> Moved() { var l = Chosen(); if (!l.Contains(dragged)) { l.Clear(); l.Add(dragged); } return l; }
        static void Drop(Vector2 at) { var who = Moved(); dragged = null; dragging = false; if (newSquad.width > 0f && newSquad.Contains(at)) { Put(who, Squads.Free()); return; } foreach (var g in shown) if (g.chip.Contains(at) || g.panel.height > 0f && g.panel.Contains(at)) { if (g.squad > 0) Put(who, g.squad); else if (g.key == "rest") Put(who, 0); return; } }
        static List<Pawn> Chosen() { var l = new List<Pawn>(); foreach (var o in Find.Selector.SelectedObjectsListForReading) if (o is Pawn p && p.IsColonist) l.Add(p); return l; }
        static void SelectAll(List<Person> l) { Find.Selector.ClearSelection(); foreach (var x in l) if (x.pawn != null && !x.pawn.Dead && x.pawn.Spawned) Find.Selector.Select(x.pawn, false); SoundDefOf.ThingSelected.PlayOneShotOnCamera(); }
        internal static void Put(List<Pawn> who, int squad) { if (who.Count == 0) return; foreach (var p in who) Squads.Put(p, squad); Squads.Save(); dirty = true; listsAt = -999; Messages.Message((who.Count == 1 ? who[0].LabelShortCap + " is" : who.Count + " people are") + (squad == 0 ? " in no squad now." : " in squad " + squad + (Squads.Name(squad) == "Squad" ? "" : ", " + Squads.Name(squad)) + " now."), MessageTypeDefOf.SilentInput, false); }

        static void Menu(Pawn p)
        {
            var who = Chosen(); if (!who.Contains(p)) { who.Clear(); who.Add(p); } string w = who.Count == 1 ? p.LabelShortCap : who.Count + " people"; var l = new List<FloatMenuOption> { new FloatMenuOption("Go to " + p.LabelShortCap, () => CameraJumper.TryJump(p)) };
            for (int i = 1; i <= 9; i++) { int s = i; if (Squads.Exists(i)) l.Add(new FloatMenuOption($"{w}: into squad {i}, {Squads.Name(i)}", () => Put(who, s))); } int free = Squads.Free(); if (free > 0) l.Add(new FloatMenuOption($"{w}: into a new squad", () => Put(who, free))); if (who.Any(q => Squads.Of(q) > 0)) l.Add(new FloatMenuOption($"{w}: out of the squad", () => Put(who, 0))); Find.WindowStack.Add(new FloatMenu(l));
        }
        static void Menu(Group g)
        {
            var all = g.people.Where(x => x.pawn != null && !x.pawn.Dead && x.pawn.Spawned).Select(x => x.pawn).ToList(); var l = new List<FloatMenuOption>(); if (all.Count > 0) { l.Add(new FloatMenuOption("Select all " + all.Count, () => SelectAll(g.people))); l.Add(new FloatMenuOption("Draft all", () => Draft(all, true))); l.Add(new FloatMenuOption("Undraft all", () => Draft(all, false))); }
            if (g.squad > 0) { l.Add(new FloatMenuOption("Rename squad " + g.squad, () => Find.WindowStack.Add(new Dialog_SquadName(new SquadToName { squad = g.squad })))); l.Add(new FloatMenuOption("Break up squad " + g.squad, () => { Squads.End(g.squad); Squads.Save(); dirty = true; listsAt = -999; })); } if (l.Count > 0) Find.WindowStack.Add(new FloatMenu(l));
        }
        static void Draft(List<Pawn> l, bool on) { foreach (var p in l) if (p.drafter != null && p.IsColonistPlayerControlled && !p.Downed && !p.InMentalState && p.Drafted != on && (!on || !p.WorkTagIsDisabled(WorkTags.Violent) || p.drafter.ShowDraftGizmo)) p.drafter.Drafted = on; (on ? SoundDefOf.DraftOn : SoundDefOf.DraftOff).PlayOneShotOnCamera(); }

        // who stands under the mouse in the lists (choosing a target can point at a name)
        static Pawn At(Vector2 pos)
        {
            foreach (var g in shown) { if (g.panel.height <= 0f || !g.panel.Contains(pos)) continue; float x = pos.x - g.panel.x - 4f, y = pos.y - g.panel.y - 4f + (g.inner.height > g.panel.height - 7f ? g.scroll.y : 0f); if (x < 0f || y < 0f || x >= g.cols * CellW) return null; int i = (int)(y / CellH) * g.cols + (int)(x / CellW); return i < g.people.Count ? g.people[i].pawn : null; } return null;
        }

        // Ctrl + 1 ... 9 puts the selected people into a squad, shift + 1 ... 9 selects it, twice goes there
        static int lastKey; static float lastAt; static float bottom; static int drawnAt = -9;
        // the game's messages at the top left begin below the list
        static float MessagesTop() { float y = Messages.MessagesTopLeftStandard.y; return Time.frameCount - drawnAt <= 2 ? Mathf.Max(y, bottom + 6f) : y; }
        [HarmonyPatch(typeof(Messages), nameof(Messages.MessagesDoGUI))]
        static class Patch_Messages
        {
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var l = code.ToList(); var f = AccessTools.Field(typeof(Messages), "MessagesTopLeftStandard"); var y = AccessTools.Field(typeof(Vector2), "y"); int at = -1; for (int i = 0; i + 1 < l.Count; i++) if (l[i].opcode == System.Reflection.Emit.OpCodes.Ldsflda && Equals(l[i].operand, f) && l[i + 1].opcode == System.Reflection.Emit.OpCodes.Ldfld && Equals(l[i + 1].operand, y)) at = at < 0 ? i : -2;
                if (at < 0) { Log.Message("[Gone to Plaid] The game's messages stay where they are, they are placed differently than expected."); return l; }
                l[at] = new CodeInstruction(System.Reflection.Emit.OpCodes.Call, AccessTools.Method(typeof(PeopleList), nameof(MessagesTop))) { labels = l[at].labels, blocks = l[at].blocks }; l.RemoveAt(at + 1); return l;
            }
        }

        static void Keys()
        {
            var e = Event.current; if (e == null || e.type != EventType.KeyDown || !(e.control ^ e.shift) || e.alt) return; int n = e.keyCode >= KeyCode.Alpha1 && e.keyCode <= KeyCode.Alpha9 ? e.keyCode - KeyCode.Alpha1 + 1 : 0; if (n == 0 || !Active || GUIUtility.keyboardControl != 0 || Find.WindowStack.AnyWindowAbsorbingAllInput) return; Squads.Ready();
            if (e.control) { var who = Chosen(); if (who.Count == 0) return; Put(who, n); e.Use(); return; } if (!Squads.Exists(n)) return; var l = new List<Person>(); foreach (var x in Find.ColonistBar.Entries) if (x.pawn != null && x.map == Find.CurrentMap && Squads.Of(x.pawn) == n) l.Add(Of(x.pawn));
            SelectAll(l); if (lastKey == n && Time.realtimeSinceStartup - lastAt < 0.6f) { var one = l.FirstOrDefault(x => !x.pawn.Dead && x.pawn.Spawned); if (one != null) CameraJumper.TryJump(one.pawn); } lastKey = n; lastAt = Time.realtimeSinceStartup; e.Use();
        }

        static void Fail(string where, Exception x) { Broken = true; if (warned == "") { warned = where; Log.Warning("[Gone to Plaid] The list of people is off until the game is started again, the game's own row of portraits is back: " + where + ": " + x); } }
        [HarmonyPatch(typeof(ColonistBar), nameof(ColonistBar.ColonistBarOnGUI))]
        static class Patch_Bar
        {
            [HarmonyPriority(Priority.Last)] static bool Prefix() { bool mine; try { mine = Active; } catch (Exception x) { Fail("asking whether it is wanted", x); return true; } if (!mine) { dragged = null; dragging = false; return true; } if (!Find.ColonistBar.Visible) return false; try { OnGUI(); } catch (Exception x) when (x.GetType().Name != "ExitGUIException") { Fail("drawing", x); } return false; }
        }
        [HarmonyPatch(typeof(ColonistBar), nameof(ColonistBar.TryGetEntryAt))]
        static class Patch_At
        {
            static bool Prefix(Vector2 __0, ref ColonistBar.Entry __1, ref bool __result) { try { if (!Active) return true; } catch { return true; } var p = At(__0); __result = p != null; __1 = p != null ? new ColonistBar.Entry(p, p.MapHeld, 0) : default; return false; }
        }
        // a box drawn over the top of the screen must not catch portraits that aren't there
        [HarmonyPatch(typeof(ColonistBar), nameof(ColonistBar.ColonistsOrCorpsesInScreenRect))]
        static class Patch_Box { static readonly List<Thing> none = new List<Thing>(); static bool Prefix(ref List<Thing> __result) { try { if (!Active) return true; } catch { return true; } none.Clear(); __result = none; return false; } }
        [HarmonyPatch(typeof(ColonistBar), nameof(ColonistBar.MarkColonistsDirty))]
        static class Patch_Dirty { static void Postfix() => dirty = true; }
        [HarmonyPatch(typeof(UIRoot_Play), nameof(UIRoot_Play.UIRootOnGUI))]
        static class Patch_Keys { static void Prefix() { if (Broken) return; try { Keys(); } catch (Exception x) { Fail("a key", x); } } }

        sealed class SquadToName : IRenameable { public int squad; public string RenamableLabel { get => Squads.Name(squad); set { Squads.Rename(squad, value); } } public string BaseLabel => "Squad"; public string InspectLabel => RenamableLabel; }
        sealed class Dialog_SquadName : Dialog_Rename<SquadToName> { public Dialog_SquadName(SquadToName x) : base(x) { } protected override void OnRenamed(string name) { Squads.Save(); dirty = true; listsAt = -999; } }
    }

    // The learning helper stays closed behind a small button at the top right, which turns orange when there is something new.
    [HarmonyPatch(typeof(LearningReadout), nameof(LearningReadout.LearningReadoutOnGUI))]
    static class LearningButton
    {
        static bool open; static float seen; static readonly Color orange = new Color(0.85f, 0.5f, 0.12f, 0.95f), dark = new Color(0.13f, 0.15f, 0.17f, 0.88f);
        static bool Prefix(List<ConceptDef> ___activeConcepts, float ___lastConceptActivateRealTime)
        {
            if (!PlaidMod.Settings.learningButton || TutorSystem.TutorialMode || !TutorSystem.AdaptiveTrainingEnabled) return true; int n = ___activeConcepts?.Count ?? 0; if (!Find.PlaySettings.showLearningHelper && n == 0) { return false; }
            var r = new Rect(UI.screenWidth - 8f - 112f - (open ? 216f : 0f), 8f, 112f, 24f); if (open) seen = Mathf.Max(seen, ___lastConceptActivateRealTime);
            if (Event.current.type == EventType.Repaint)
            {
                var font = Text.Font; var anchor = Text.Anchor; Text.Font = GameFont.Small; Text.Anchor = TextAnchor.MiddleCenter; Widgets.DrawBoxSolid(r, !open && n > 0 && ___lastConceptActivateRealTime > seen ? orange : dark); if (Mouse.IsOver(r)) { Widgets.DrawHighlight(r); TooltipHandler.TipRegion(r, open ? "Close the learning helper." : "Open the learning helper."); } Widgets.Label(r, (open ? "- " : "+ ") + "Learning" + (n > 0 ? "  " + n : "")); Text.Font = font; Text.Anchor = anchor;
            }
            else if (Event.current.type == EventType.MouseDown && Event.current.button == 0 && Mouse.IsOver(r)) { open = !open; seen = Mathf.Max(seen, ___lastConceptActivateRealTime); (open ? SoundDefOf.TabOpen : SoundDefOf.TabClose).PlayOneShotOnCamera(); Event.current.Use(); }
            return open;
        }
    }

    // who is in which squad: a small file for each world, next to the mod's other files
    public static class Squads
    {
        static readonly Dictionary<int, int> of = new Dictionary<int, int>(); static readonly string[] names = new string[10]; static int world; static bool loaded;
        public static Func<string> FileOf = () => Path.Combine(GenFilePaths.SaveDataFolderPath, "WeveGoneToPlaid", "Squads", world + ".txt");
        public static void Forget() { loaded = false; of.Clear(); Array.Clear(names); }
        public static void Ready() { int w = Find.World?.info?.persistentRandomValue ?? 0; if (loaded && w == world) return; Forget(); loaded = true; world = w; Load(); }
        public static int Of(Pawn p) => of.TryGetValue(p.thingIDNumber, out int s) ? s : 0; public static bool Exists(int s) => names[s] != null; public static string Name(int s) => names[s] ?? "Squad"; public static int Free() { for (int i = 1; i <= 9; i++) if (names[i] == null) return i; return 0; }
        public static void Put(Pawn p, int s) { if (s == 0) of.Remove(p.thingIDNumber); else { names[s] ??= "Squad"; of[p.thingIDNumber] = s; } }
        public static void Rename(int s, string n) { names[s] = string.IsNullOrWhiteSpace(n) ? "Squad" : n.Trim().Replace('\n', ' ').Replace('\r', ' '); }
        public static void End(int s) { names[s] = null; foreach (var k in of.Where(x => x.Value == s).Select(x => x.Key).ToList()) of.Remove(k); }
        public static void Load() { try { string f = FileOf(); if (!File.Exists(f)) return; foreach (var line in File.ReadAllLines(f)) { var a = line.Split('\t'); if (a.Length < 3 || !int.TryParse(a[1], out int n)) continue; if (a[0] == "squad" && n >= 1 && n <= 9) names[n] = a[2]; else if (a[0] == "in" && n >= 1 && n <= 9) foreach (var id in a[2].Split(' ')) if (int.TryParse(id, out int i)) of[i] = n; } } catch (Exception e) { Log.Warning("[Gone to Plaid] The squads couldn't be read: " + e.Message); } }
        public static void Save() { try { string f = FileOf(); Directory.CreateDirectory(Path.GetDirectoryName(f)); var sb = new StringBuilder(); for (int i = 1; i <= 9; i++) if (names[i] != null) { sb.Append("squad\t" + i + "\t" + names[i] + "\n"); sb.Append("in\t" + i + "\t" + string.Join(" ", of.Where(x => x.Value == i).Select(x => x.Key).OrderBy(x => x)) + "\n"); } string t = f + ".new"; File.WriteAllText(t, sb.ToString()); File.Move(t, f, true); } catch (Exception e) { Log.Warning("[Gone to Plaid] The squads couldn't be written: " + e.Message); } }
    }
}
