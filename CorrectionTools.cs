// 1.69.0: corrections that count (Mihai, 2026-12-08: "when I tell it to improve how it modelled the facade, it should actually count").
//   EditGuard        A: every element a write tool adds is fingerprinted (type + box). When a builder runs again and clears its
//                    earlier pieces, a piece changed since it was built (moved, resized, retyped: by a person or another tool) is
//                    KEPT and listed, and the rebuilt piece that would sit where it was built is left out. replace_edited: true clears all.
//   CallGuard        B: a write call on a facade is scored before and after (facade_correspondence coverage, facade_depth_check
//                    depthPct) and undone if it made the facade worse (keep_if_worse: true keeps it). Also undo_if_new_warnings.
//   FacadeDecisions  C: facade_decision records a correction as argument values for a builder on a facade, found again by the
//                    facade's line (ids change between runs); every later call of that builder on that facade gets them.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using Autodesk.Revit.UI;
using BarrGazetas.RevitMcp.Survey;

namespace BarrGazetas.RevitMcp
{
    // ------------------------------------------------------------------------------------------------ A

    internal static class EditGuard
    {
        private static readonly Guid SchemaGuid = new Guid("5f0b8d2a-6c41-4e7a-9b3d-2a7c1e4f8d90");
        private const double Mm = 304.8;

        internal sealed class Kept
        {
            public long Id; public long Category; public double[] Built; public string Tag;
        }

        private sealed class State { public bool Replace; public List<Kept> Kept = new List<Kept>(); }

        [ThreadStatic] private static State _call;

        /// <summary>Hub: before a write call. replace_edited: true clears edited pieces too (the old behaviour).</summary>
        public static void Begin(JsonObject args) => _call = new State { Replace = Args.Bool(args, "replace_edited") == true };
        /// <summary>Hub: after it. What was kept, for the answer.</summary>
        public static List<Kept> End() { var k = _call?.Kept ?? new List<Kept>(); _call = null; return k; }

        private static Schema TheSchema()
        {
            var s = Schema.Lookup(SchemaGuid);
            if (s != null) return s;
            var b = new SchemaBuilder(SchemaGuid);
            b.SetSchemaName("BGMCP_Built");
            b.SetReadAccessLevel(AccessLevel.Public);
            b.SetWriteAccessLevel(AccessLevel.Public);
            b.AddSimpleField("fp", typeof(string));
            return b.Finish();
        }

        /// <summary>Type and box (mm, 5 mm steps): what changes when a piece is moved, resized or swapped.</summary>
        private static string Fingerprint(Element e)
        {
            var bb = e.get_BoundingBox(null);
            if (bb == null) return null;
            string R(double ft) => (Math.Round(ft * Mm / 5) * 5).ToString("0", CultureInfo.InvariantCulture);
            return $"{e.GetTypeId().Value}|{R(bb.Min.X)},{R(bb.Min.Y)},{R(bb.Min.Z)},{R(bb.Max.X)},{R(bb.Max.Y)},{R(bb.Max.Z)}";
        }

        private static (long type, double[] box)? Parse(string fp)
        {
            if (string.IsNullOrEmpty(fp)) return null;
            var parts = fp.Split('|');
            if (parts.Length != 2 || !long.TryParse(parts[0], out long t)) return null;
            var n = parts[1].Split(',').Select(x => double.TryParse(x, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : double.NaN).ToArray();
            return n.Length == 6 && !n.Any(double.IsNaN) ? (t, n) : ((long, double[])?)null;
        }

        private static string Stored(Element e)
        {
            try
            {
                var s = Schema.Lookup(SchemaGuid);
                if (s == null) return null;
                var ent = e.GetEntity(s);
                return ent.IsValid() ? ent.Get<string>("fp") : null;
            }
            catch { return null; }
        }

        /// <summary>Inside a transaction: remembers how these elements were built.</summary>
        public static void Stamp(Document doc, IEnumerable<ElementId> ids)
        {
            Schema s = null;
            foreach (var id in ids)
            {
                var e = doc.GetElement(id);
                if (e == null || e is ElementType || e.Category == null || !(e.Category.CategoryType == CategoryType.Model)) continue;
                string fp = Fingerprint(e);
                if (fp == null) continue;
                try
                {
                    s = s ?? TheSchema();
                    var ent = new Entity(s);
                    ent.Set("fp", fp);
                    e.SetEntity(ent);
                }
                catch { }
            }
        }

        /// <summary>Changed since built: other type, or any box side more than 10 mm away. Null when it was never fingerprinted.</summary>
        public static bool? Edited(Element e)
        {
            var was = Parse(Stored(e));
            if (was == null) return null;
            var now = Parse(Fingerprint(e));
            if (now == null) return true;
            return now.Value.type != was.Value.type || now.Value.box.Zip(was.Value.box, (a, b) => Math.Abs(a - b)).Any(d => d > 10);
        }

        /// <summary>For a builder clearing its earlier pieces: deletes those left as built, keeps (and lists) those changed since.
        /// Outside a tracked call, or with replace_edited, deletes all. Returns how many were deleted.</summary>
        public static int Delete(Document doc, ICollection<ElementId> ids)
        {
            if (ids == null || ids.Count == 0) return 0;
            if (_call == null || _call.Replace) return doc.Delete(ids).Count;
            var go = new List<ElementId>();
            foreach (var id in ids)
            {
                var e = doc.GetElement(id);
                if (e == null) continue;
                if (Edited(e) == true)
                {
                    var was = Parse(Stored(e));
                    _call.Kept.Add(new Kept
                    {
                        Id = id.Value, Category = e.Category?.Id.Value ?? 0, Built = was?.box,
                        Tag = e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString(),
                    });
                }
                else go.Add(id);
            }
            return go.Count == 0 ? 0 : doc.Delete(go).Count;
        }

        /// <summary>New pieces of this call that a kept (edited) piece already stands for: same category, built box within 30 mm.</summary>
        public static List<ElementId> Twins(Document doc, IEnumerable<ElementId> added)
        {
            var kept = _call?.Kept.Where(k => k.Built != null).ToList();
            if (kept == null || kept.Count == 0) return new List<ElementId>();
            var twins = new List<ElementId>();
            foreach (var id in added)
            {
                var e = doc.GetElement(id);
                if (e == null || e is ElementType || e.Category == null) continue;
                var box = Parse(Fingerprint(e))?.box;
                if (box == null) continue;
                if (kept.Any(k => k.Category == e.Category.Id.Value && k.Id != id.Value && k.Built.Zip(box, (a, b) => Math.Abs(a - b)).All(d => d <= 30)))
                    twins.Add(id);
            }
            return twins;
        }
    }

    // ------------------------------------------------------------------------------------------------ B

    /// <summary>One write call in a TransactionGroup when it is checked: undone if it adds too many Revit warnings
    /// (undo_if_new_warnings) or makes the facade it names worse (before/after facade scores).</summary>
    internal sealed class CallGuard
    {
        public const string WarningsArg = "undo_if_new_warnings";
        private Document _doc;
        private TransactionGroup _group;
        private HashSet<string> _before;
        private int? _allowed;
        private string _tool, _facade;
        private Func<string, JsonObject> _score;
        private JsonObject _scoreBefore;
        private bool _keepIfWorse;
        public JsonObject Report;

        /// <summary>Tools that make views, sheets or tags rather than the facade itself: not scored.</summary>
        private static bool NotFacadeGeometry(string tool) =>
            tool.Contains("overlay") || tool.Contains("view") || tool.Contains("sheet") || tool.StartsWith("tag_") || tool == "facade_decision" || tool == "elevation_index";

        public static CallGuard Start(UIApplication app, RevitTool t, JsonObject args, Func<string, JsonObject> score)
        {
            if (BatchTool.NotInBatch.Contains(t.Name) || t.Name == "send_code") return null;
            var doc = app?.ActiveUIDocument?.Document;
            if (doc == null || doc.IsReadOnly || doc.IsModifiable || doc.IsFamilyDocument) return null;
            int? allowed = Args.Dbl(args, WarningsArg) is double m ? (int)Math.Max(0, m) : (int?)null;
            string facade = Args.Str(args, "facade");
            bool scoreIt = facade != null && score != null && Args.Bool(args, "verify") != false && !NotFacadeGeometry(t.Name)
                           && (t.InputSchema?["properties"] as JsonObject)?.ContainsKey("facade") == true;
            if (allowed == null && !scoreIt) return null;
            var g = new CallGuard { _doc = doc, _allowed = allowed, _tool = t.Name, _keepIfWorse = Args.Bool(args, "keep_if_worse") == true };
            if (scoreIt)
            {
                g._facade = facade;
                g._score = score;
                g._scoreBefore = score(facade); // read-only, before anything changes
            }
            if (allowed != null) g._before = Keys(doc);
            g._group = new TransactionGroup(doc, "MCP: " + t.Name);
            if (g._group.Start() != TransactionStatus.Started) return null;
            return g;
        }

        private static HashSet<string> Keys(Document doc) => new HashSet<string>(doc.GetWarnings().Select(w =>
            w.GetDescriptionText() + " | " + string.Join(",", w.GetFailingElements().Concat(w.GetAdditionalElements()).Select(i => i.Value).OrderBy(i => i))));

        public void Abandon()
        {
            try { if (_group.HasStarted() && !_group.HasEnded()) _group.RollBack(); } catch { }
        }

        /// <summary>After the call (and its PhaseKeeper scope): keeps it, or undoes it and throws why.</summary>
        public void Finish(int changes)
        {
            if (!_group.HasStarted() || _group.HasEnded()) return;
            if (_allowed is int allowed)
            {
                var added = Keys(_doc).Where(k => !_before.Contains(k)).ToList();
                if (added.Count > allowed)
                {
                    _group.RollBack();
                    throw new InvalidOperationException($"Undone: {_tool} left {added.Count} new Revit warning(s), more than {WarningsArg} = {allowed}. Nothing was kept. The warnings (element ids after |): " +
                                                        string.Join(" ;; ", added.Take(10)) + (added.Count > 10 ? $" ;; and {added.Count - 10} more" : ""));
                }
            }
            if (_score != null && changes > 0)
            {
                var after = _score(_facade);
                Report = Compare(_scoreBefore, after, out bool worse);
                if (worse && !_keepIfWorse)
                {
                    _group.RollBack();
                    throw new InvalidOperationException($"Undone: {_tool} made facade {_facade} worse against its drawings ({Report["change"]}). Nothing was kept. " +
                        "Look at why (facade_correspondence image: true, facade_depth_check), change the arguments, or record the right values with facade_decision. " +
                        "keep_if_worse: true keeps a change the scores can't judge (e.g. a detail the drawing doesn't show but a photo does).");
                }
            }
            _group.Assimilate();
        }

        /// <summary>Worse = face-on coverage down more than 0.01, or depth down more than 1 point. Precision is shown, not judged (noisy).</summary>
        internal static JsonObject Compare(JsonObject before, JsonObject after, out bool worse)
        {
            double? B(string k) => Args.Dbl(before, k); double? A(string k) => Args.Dbl(after, k);
            var notes = new List<string>();
            worse = false;
            foreach (var (k, tol) in new[] { ("coverage", 0.01), ("depth_pct", 1.0), ("precision", double.PositiveInfinity) })
            {
                if (B(k) is double b && A(k) is double a)
                {
                    notes.Add($"{k} {b:0.###} -> {a:0.###}");
                    if (b - a > tol) worse = true;
                }
            }
            return new JsonObject
            {
                ["before"] = before?.DeepClone(),
                ["after"] = after?.DeepClone(),
                ["change"] = notes.Count == 0 ? "not measurable (no elevation or section for this facade)" : string.Join(", ", notes),
                ["verdict"] = notes.Count == 0 ? "unchecked" : worse ? "worse" : "kept",
            };
        }

        /// <summary>The two facade scores, from the hub's own check tools. Null values when a check can't run on this facade.</summary>
        internal static Func<string, JsonObject> Scorer(UIApplication app, IReadOnlyList<RevitTool> tools, JsonSerializerOptions json) => facade =>
        {
            var o = new JsonObject();
            JsonNode Run(string name, JsonObject args)
            {
                var t = tools.FirstOrDefault(x => x.Name == name);
                if (t == null) return null;
                try { var r = t.Run(app, args); return r is string s ? JsonNode.Parse(s) : JsonSerializer.SerializeToNode(r, json); }
                catch (Exception ex) { o[name + "_error"] = ex.Message.Length > 200 ? ex.Message.Substring(0, 200) : ex.Message; return null; }
            }
            var corr = Run("facade_correspondence", new JsonObject { ["facade"] = facade, ["list"] = 0 });
            if (Find(corr, "coverage") is double c) o["coverage"] = c;
            if (Find(corr, "precision") is double p) o["precision"] = p;
            var depth = Run("facade_depth_check", new JsonObject { ["facade"] = facade });
            if (Find(depth, "depthPct") is double d) o["depth_pct"] = d;
            return o;
        };

        private static double? Find(JsonNode n, string key)
        {
            switch (n)
            {
                case JsonObject o:
                    if (o[key] is JsonValue v && v.TryGetValue<double>(out double d)) return d;
                    foreach (var kv in o) if (Find(kv.Value, key) is double x) return x;
                    return null;
                case JsonArray a:
                    foreach (var i in a) if (Find(i, key) is double x) return x;
                    return null;
                default: return null;
            }
        }
    }

    // ------------------------------------------------------------------------------------------------ C

    internal static class FacadeDecisions
    {
        private static string FileOf(Document doc) => Path.Combine(SurveyTools.ReportsFolder(doc), "facade-decisions.json");

        private static JsonArray Load(Document doc)
        {
            string f = FileOf(doc);
            try { return File.Exists(f) ? JsonNode.Parse(File.ReadAllText(f))?["decisions"] as JsonArray ?? new JsonArray() : new JsonArray(); }
            catch { return new JsonArray(); }
        }

        private static void Save(Document doc, JsonArray list) =>
            File.WriteAllText(FileOf(doc), new JsonObject { ["decisions"] = list.DeepClone() }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        private static (Pt a, Pt b)? LineOf(Document doc, JsonObject a)
        {
            var l = Args.Numbers(a, "facade_line");
            if (l != null && l.Count == 4) return (new Pt(l[0], l[1]), new Pt(l[2], l[3]));
            if (Args.Str(a, "facade") is string id) try { return SurveyTools.SavedFacade(doc, id); } catch { }
            return null;
        }

        /// <summary>Same facade: parallel within 5 deg, within 1 m of each other, overlapping along.</summary>
        private static bool Same((Pt a, Pt b) p, (Pt a, Pt b) q)
        {
            double pl = p.a.Dist2D(p.b), ql = q.a.Dist2D(q.b);
            if (pl < 1 || ql < 1) return false;
            double ux = (p.b.X - p.a.X) / pl, uy = (p.b.Y - p.a.Y) / pl, vx = (q.b.X - q.a.X) / ql, vy = (q.b.Y - q.a.Y) / ql;
            if (Math.Abs(ux * vx + uy * vy) < Math.Cos(5 * Math.PI / 180)) return false;
            double Off(Pt x) => Math.Abs(-(x.X - p.a.X) * uy + (x.Y - p.a.Y) * ux);
            if (Off(q.a) > 1000 || Off(q.b) > 1000) return false;
            double s0 = (q.a.X - p.a.X) * ux + (q.a.Y - p.a.Y) * uy, s1 = (q.b.X - p.a.X) * ux + (q.b.Y - p.a.Y) * uy;
            return Math.Max(s0, s1) > 0 && Math.Min(s0, s1) < pl;
        }

        /// <summary>Hub: before a write call on a facade. Argument values from decisions on this facade (for this tool or "*"),
        /// only for arguments the tool takes and the call left out. The call's own values win, and are reported.</summary>
        public static JsonObject Apply(Document doc, RevitTool t, JsonObject args, out JsonArray applied)
        {
            applied = null;
            if (doc == null || args == null || Args.Bool(args, "ignore_decisions") == true || t.Name == "facade_decision") return args;
            var props = t.InputSchema?["properties"] as JsonObject;
            if (props == null || !props.ContainsKey("facade")) return args;
            var line = LineOf(doc, args);
            if (line == null) return args;
            var list = Load(doc);
            if (list.Count == 0) return args;
            JsonObject merged = null;
            foreach (var d in list.OfType<JsonObject>())
            {
                string tool = Args.Str(d, "tool") ?? "*";
                if (tool != "*" && tool != t.Name) continue;
                var dl = Args.Numbers(d, "facade_line");
                if (dl == null || dl.Count != 4 || !Same(line.Value, (new Pt(dl[0], dl[1]), new Pt(dl[2], dl[3])))) continue;
                if (!(d["args"] is JsonObject da)) continue;
                var used = new JsonArray(); var overridden = new JsonArray();
                foreach (var kv in da)
                {
                    if (!props.ContainsKey(kv.Key)) continue;
                    if ((merged ?? args).ContainsKey(kv.Key)) { overridden.Add(kv.Key); continue; }
                    merged = merged ?? (JsonObject)args.DeepClone();
                    merged[kv.Key] = kv.Value?.DeepClone();
                    used.Add(kv.Key);
                }
                if (used.Count + overridden.Count == 0) continue;
                applied = applied ?? new JsonArray();
                applied.Add(new JsonObject
                {
                    ["decision"] = Args.Str(d, "id"), ["note"] = Args.Str(d, "note"), ["applied"] = used,
                    ["call_overrode"] = overridden.Count > 0 ? overridden : null,
                });
            }
            return merged ?? args;
        }

        public static RevitTool Tool() => new RevitTool
        {
            Name = "facade_decision",
            Description = "Remember a correction to a facade so it counts on every later run: the argument values a builder should use on that facade " +
                          "(e.g. tool facade_types, args {depth_mm: 120}; tool facade_profile, args {sections: [\"B\"]}), with why and who said so. " +
                          "Found again by the facade's line, not its id (ids change between runs). From then on, every call of that tool (or any tool, tool \"*\") " +
                          "on that facade gets those values unless the call gives its own (the answer says which were applied). " +
                          "Record one whenever the user corrects how a facade was modelled, before re-running the builder. action: add (default), list, remove {id}. " +
                          "Kept in the model's reports folder, facade-decisions.json.",
            InputSchema = ProbeTools.Schema(
                ("action", ProbeTools.P("string", "add (default), list or remove"), false),
                ("facade", ProbeTools.P("string", "Facade id (facade_list); its line is what is stored"), false),
                ("facade_line", ProbeTools.P("array", "Or the facade's line [x1, y1, x2, y2] in model mm"), false),
                ("tool", ProbeTools.P("string", "The builder these values are for (facade_types, facade_relief, facade_profile, facade_columns, ...) or * for any"), false),
                ("args", ProbeTools.P("object", "The argument values to use, as the tool takes them"), false),
                ("note", ProbeTools.P("string", "What was wrong and why these values (shown on every use)"), false),
                ("source", ProbeTools.P("string", "Who or what says so: user, photo, section B, ... (default user)"), false),
                ("id", ProbeTools.P("string", "For remove: the decision's id"), false)),
            Run = (app, a) =>
            {
                var doc = app?.ActiveUIDocument?.Document ?? throw new NoDocumentException("No Revit project is open.");
                var list = Load(doc);
                string action = (Args.Str(a, "action") ?? "add").ToLowerInvariant();
                if (action == "list")
                {
                    var line = LineOf(doc, a);
                    var shown = list.OfType<JsonObject>().Where(d => line == null ||
                        (Args.Numbers(d, "facade_line") is List<double> l && l.Count == 4 && Same(line.Value, (new Pt(l[0], l[1]), new Pt(l[2], l[3]))))).Select(d => d.DeepClone()).ToArray();
                    return new JsonObject { ["file"] = FileOf(doc), ["decisions"] = new JsonArray(shown) };
                }
                if (action == "remove")
                {
                    string id = Args.Str(a, "id") ?? throw new ArgumentException("id is needed (see action: list).");
                    var hit = list.OfType<JsonObject>().FirstOrDefault(d => Args.Str(d, "id") == id) ?? throw new ArgumentException($"No decision {id}.");
                    list.Remove(hit);
                    Save(doc, list);
                    return new { removed = id, left = list.Count };
                }
                var fl = LineOf(doc, a) ?? throw new ArgumentException("Give facade (an id from facade_list) or facade_line [x1, y1, x2, y2].");
                var args = a["args"] as JsonObject ?? throw new ArgumentException("args is needed: the argument values the tool should use, e.g. {\"depth_mm\": 120}.");
                string tool = Args.Str(a, "tool") ?? "*";
                string newId = "D" + (list.OfType<JsonObject>().Select(d => int.TryParse((Args.Str(d, "id") ?? "D0").TrimStart('D'), out int n) ? n : 0).DefaultIfEmpty(0).Max() + 1);
                var entry = new JsonObject
                {
                    ["id"] = newId,
                    ["facade_was"] = Args.Str(a, "facade"),
                    ["facade_line"] = new JsonArray(Math.Round(fl.a.X, 1), Math.Round(fl.a.Y, 1), Math.Round(fl.b.X, 1), Math.Round(fl.b.Y, 1)),
                    ["tool"] = tool,
                    ["args"] = args.DeepClone(),
                    ["note"] = Args.Str(a, "note"),
                    ["source"] = Args.Str(a, "source") ?? "user",
                    ["date"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
                };
                list.Add(entry);
                Save(doc, list);
                return new JsonObject
                {
                    ["added"] = entry.DeepClone(),
                    ["next"] = $"Re-run {(tool == "*" ? "the builder" : tool)} on this facade: it gets these values, keeps pieces edited by hand, and is undone if the facade scores get worse.",
                };
            },
        };
    }
}
