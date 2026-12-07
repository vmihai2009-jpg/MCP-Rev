using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.UI;

namespace BarrGazetas.RevitMcp
{
    /// <summary>
    /// 1.4.0: tools that create and reshape elements, so a model built from a survey can be finished by hand to match
    /// it one to one: windows and doors, walls, splits and joins, floors, roofs, openings, levels, faÃ§ade details
    /// (cornices, string courses, piers, sills) and reading the linked survey CAD in model coordinates.
    /// Every change runs through <see cref="Tx"/>: one undo step, no Revit dialogs (joins that cannot be kept are
    /// unjoined, warnings are dismissed and reported; anything that would need elements deleted rolls back instead
    /// and says which elements).
    /// </summary>
    internal static partial class BuildTools
    {
        private const double MmPerFoot = 304.8;
        private const string DefaultComment = "MCP";

        public static IEnumerable<RevitTool> All()
        {
            // ---------------------------------------------------------------- reading
            yield return new RevitTool
            {
                Name = "cad_lines",
                Description = "Linework of a linked or imported CAD drawing (DWG) already in the model, in model mm, near a point or in a box: lines, arcs and polylines with their layer. " +
                              "Use it to check the model against the survey plan of a floor (the plan linked into that floor's plan view), or against an elevation in a drafting view " +
                              "(then the coordinates are that view's own 2D ones). Text in a DWG is not readable through Revit.",
                InputSchema = McpServer.Obj(
                    ("import_id", "integer", "The CAD instance (list_cad shows them)", false),
                    ("level", "string", "Or: the CAD linked into this level's plan", false),
                    ("x", "number", "Centre, model mm", false), ("y", "number", "", false),
                    ("radius_mm", "number", "How far around (default 1500)", false),
                    ("box", "number[]", "Or a box [xmin, ymin, xmax, ymax] in model mm", false),
                    ("layer_contains", "string", "Only layers whose name contains this text, e.g. Wall or Window", false),
                    ("min_length_mm", "number", "Skip segments shorter than this", false),
                    ("limit", "integer", "Most segments (default 300)", false)),
                Run = (app, a) =>
                {
                    var doc = Doc(app);
                    var imp = FindImport(doc, a);
                    double? x = Dbl(a, "x"), y = Dbl(a, "y");
                    var box = Numbers(a, "box");
                    double r = Dbl(a, "radius_mm") ?? 1500, minLen = Dbl(a, "min_length_mm") ?? 0;
                    string layer = Str(a, "layer_contains");
                    int limit = Int(a, "limit") ?? 300;
                    if (box.Count != 4 && (x == null || y == null)) throw new ArgumentException("Give x and y (and radius_mm), or box [xmin, ymin, xmax, ymax].");
                    var segs = new List<(string layer, XYZ p, XYZ q, string kind)>();
                    CollectCad(doc, imp.get_Geometry(new Options { ComputeReferences = false, IncludeNonVisibleObjects = false }), segs, 0);
                    var hits = new List<(double d, string layer, XYZ p, XYZ q, string kind)>();
                    foreach (var s in segs)
                    {
                        if (layer != null && (s.layer ?? "").IndexOf(layer, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        double len = s.p.DistanceTo(s.q) * MmPerFoot;
                        if (len < minLen) continue;
                        double d;
                        if (box.Count == 4)
                        {
                            bool inside = InBox(s.p, box) || InBox(s.q, box) || InBox((s.p + s.q) / 2, box);
                            if (!inside) continue;
                            d = 0;
                        }
                        else
                        {
                            d = DistToSeg(new XYZ(x.Value / MmPerFoot, y.Value / MmPerFoot, 0), Flat(s.p), Flat(s.q)) * MmPerFoot;
                            if (d > r) continue;
                        }
                        hits.Add((d, s.layer, s.p, s.q, s.kind));
                    }
                    var list = hits.OrderBy(h => h.d).ToList();
                    return new
                    {
                        import_id = imp.Id.Value,
                        name = ImportName(doc, imp),
                        view = imp.ViewSpecific ? (doc.GetElement(imp.OwnerViewId) as View)?.Name : null,
                        found = list.Count,
                        layers = list.GroupBy(h => h.layer ?? "").ToDictionary(g => g.Key, g => g.Count()),
                        segments = list.Take(limit).Select(h => new
                        {
                            layer = h.layer, kind = h.kind, d = Math.Round(h.d),
                            line = new[] { R(h.p.X), R(h.p.Y), R(h.q.X), R(h.q.Y) },
                            len = Math.Round(h.p.DistanceTo(h.q) * MmPerFoot),
                        }).ToList(),
                        notShown = Math.Max(0, list.Count - limit),
                    };
                }
            };

            yield return new RevitTool
            {
                Name = "list_cad",
                Description = "Every linked or imported CAD drawing in the model: id, file, whether linked, the view it sits in (and that view's level), its layers.",
                InputSchema = McpServer.Obj(),
                Run = (app, a) =>
                {
                    var doc = Doc(app);
                    return new FilteredElementCollector(doc).OfClass(typeof(ImportInstance)).Cast<ImportInstance>().Select(i =>
                    {
                        var v = i.ViewSpecific ? doc.GetElement(i.OwnerViewId) as View : null;
                        var layers = new List<string>();
                        if (i.Category?.SubCategories != null) foreach (Category c in i.Category.SubCategories) layers.Add(c.Name);
                        return new
                        {
                            id = i.Id.Value, name = ImportName(doc, i), linked = i.IsLinked,
                            view = v?.Name, viewType = v?.ViewType.ToString(), level = (v as ViewPlan)?.GenLevel?.Name,
                            layers = layers.OrderBy(n => n).ToList(),
                        };
                    }).ToList();
                }
            };

            yield return new RevitTool
            {
                Name = "wall_info",
                Description = "Everything about one wall needed to repair it: line, thickness, type, base and top (levels, offsets, height), what is hosted in it (windows, doors, openings with " +
                              "their position along the wall, sill and size), what is joined at each end and whether joins are allowed there.",
                InputSchema = McpServer.Obj(("wall_id", "integer", "The wall", true)),
                Run = (app, a) =>
                {
                    var doc = Doc(app);
                    var wall = GetWall(doc, a, "wall_id");
                    var lc = (LocationCurve)wall.Location;
                    var c = lc.Curve;
                    var p0 = c.GetEndPoint(0);
                    var dir = (c.GetEndPoint(1) - p0).Normalize();
                    var inserts = Hosted(doc, wall).Select(e =>
                    {
                        var s = new Dictionary<string, object> { ["id"] = e.Id.Value, ["category"] = e.Category?.Name };
                        try { s["type"] = doc.GetElement(e.GetTypeId())?.Name; } catch { }
                        if (e is FamilyInstance fi && fi.Location is LocationPoint lp)
                        {
                            s["at"] = Pt(lp.Point);
                            s["alongMm"] = R((lp.Point - p0).DotProduct(dir));
                            s["sillMm"] = fi.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM) is Parameter sp ? R(sp.AsDouble()) : (double?)null;
                            var (w, h) = InsertSize(doc, fi);
                            s["widthMm"] = w; s["heightMm"] = h;
                            s["facingFlipped"] = fi.FacingFlipped;
                        }
                        else if (e is Opening op && op.IsRectBoundary && op.BoundaryRect?.Count == 2)
                        {
                            s["corners"] = new[] { Pt(op.BoundaryRect[0]), Pt(op.BoundaryRect[1]) };
                        }
                        return s;
                    }).ToList();
                    return new
                    {
                        wall_id = wall.Id.Value,
                        type = wall.WallType.Name,
                        kind = wall.WallType.Kind.ToString(),
                        line = new[] { Pt(c.GetEndPoint(0)), Pt(c.GetEndPoint(1)) },
                        lengthMm = R(c.Length),
                        thicknessMm = R(wall.Width),
                        baseLevel = (doc.GetElement(wall.get_Parameter(BuiltInParameter.WALL_BASE_CONSTRAINT).AsElementId()) as Level)?.Name,
                        baseOffsetMm = R(wall.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET).AsDouble()),
                        topLevel = (doc.GetElement(wall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE).AsElementId()) as Level)?.Name,
                        topOffsetMm = R(wall.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET).AsDouble()),
                        heightMm = R(wall.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM).AsDouble()),
                        comments = wall.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString(),
                        startJoinAllowed = WallUtils.IsWallJoinAllowedAtEnd(wall, 0),
                        endJoinAllowed = WallUtils.IsWallJoinAllowedAtEnd(wall, 1),
                        joinedAtStart = JoinedAt(lc, 0, wall.Id),
                        joinedAtEnd = JoinedAt(lc, 1, wall.Id),
                        inserts,
                    };
                }
            };

            // ---------------------------------------------------------------- windows and doors
            yield return new RevitTool
            {
                Name = "place_inserts",
                Write = true,
                Description = "Place windows or doors in walls, many in one undo step. For each: where (model mm; it goes into the given wall, or the nearest wall on the level within 1.5 m), " +
                              "sill height, width and height (a type of that size is made in the family if there is none), optional family or type, flip. " +
                              "Use the survey: width from the plan opening, sill and head from the elevation or section.",
                InputSchema = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["items"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["description"] = "One per window or door",
                            ["items"] = McpServer.Obj(
                                ("category", "string", "Windows or Doors", true),
                                ("x", "number", "Centre of the opening in plan, model mm", true),
                                ("y", "number", "", true),
                                ("wall_id", "integer", "Host wall (else the nearest on the level)", false),
                                ("level", "string", "Level, when no wall_id is given (else the wall's base level)", false),
                                ("width_mm", "number", "Opening width", false),
                                ("height_mm", "number", "Opening height", false),
                                ("sill_mm", "number", "Sill above the level (windows; doors default 0)", false),
                                ("family", "string", "Family name (default: the one the model uses most for this category)", false),
                                ("type_name", "string", "Or an existing type, \"Family: Type\" or the type name", false),
                                ("flip_facing", "boolean", "Turn it to face the other way", false),
                                ("flip_hand", "boolean", "Swap the hinge side (doors)", false),
                                ("mark", "string", "Mark", false),
                                ("comments", "string", "Comments (default MCP)", false),
                                ("phase", "string", "Phase created (default: the host wall's)", false)),
                        },
                    },
                    ["required"] = new JsonArray("items"),
                },
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    var items = Objects(a, "items");
                    if (items.Count == 0) throw new ArgumentException("items is needed: one { category, x, y, width_mm, height_mm, sill_mm ... } per window or door.");
                    var made = new List<object>();
                    var failed = new List<object>();
                    var notes = new List<string>();
                    // 1.12.0: each item in its own transaction (one undo step for all through the group), so one that Revit
                    // refuses at commit (e.g. "Can't make type") is reported and the others are still placed.
                    using (var g = new TransactionGroup(doc, $"MCP: place {items.Count} window{(items.Count == 1 ? "" : "s")}/door{(items.Count == 1 ? "" : "s")}"))
                    {
                        g.Start();
                        int i = 0;
                        foreach (var it in items)
                        {
                            i++;
                            try { made.Add(PlaceInsertSafely(doc, it, "MCP: place window/door", out var n)); notes.AddRange(n); }
                            catch (Exception ex) { failed.Add(new { item = i, problem = McpServer.Unwrap(ex).Message }); }
                        }
                        if (made.Count == 0) { g.RollBack(); throw new InvalidOperationException("Nothing could be placed: " + string.Join("; ", failed.Select(f => f.ToString()))); }
                        g.Assimilate();
                    }
                    return new { placed = made.Count, made, failed, revit = notes.Distinct().Take(30).ToList(), undo = "One undo step in Revit." };
                }
            };

            yield return new RevitTool
            {
                Name = "set_insert",
                Write = true,
                Description = "Reshape or move a placed window or door: width, height, sill (a type of the new size is made if needed), slide it along its wall to a point, flip. One undo step.",
                InputSchema = McpServer.Obj(
                    ("element_id", "integer", "The window or door", true),
                    ("width_mm", "number", "New width", false), ("height_mm", "number", "New height", false),
                    ("sill_mm", "number", "New sill above its level", false),
                    ("x", "number", "Slide to this point (projected onto its wall), model mm", false), ("y", "number", "", false),
                    ("flip_facing", "boolean", "Flip facing", false), ("flip_hand", "boolean", "Flip hand", false),
                    ("facing_to", "number[]", "[x, y] model mm: flip so the facing side points towards this point", false),
                    ("hand_to", "number[]", "[x, y] model mm: flip so the hand side points towards this point", false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    var fi = doc.GetElement(new ElementId(Long(a, "element_id") ?? 0)) as FamilyInstance ?? throw new ArgumentException("element_id is not a window or door.");
                    var notes = RunInsertChange(doc, "MCP: change window/door", ctx =>
                    {
                        double? w = Dbl(a, "width_mm"), h = Dbl(a, "height_mm");
                        if (w != null || h != null)
                        {
                            var (cw, ch) = InsertSize(doc, fi);
                            var sym = SizedSymbol(doc, fi.Symbol, w ?? cw ?? 0, h ?? ch ?? 0, ctx);
                            if (sym.Id != fi.Symbol.Id) fi.Symbol = sym;
                            if (ctx.Mode != TypeFallback.KeepSize)
                                SetInstanceSize(fi, w ?? (ctx.Mode == TypeFallback.PerInstanceFamily ? cw : null), h ?? (ctx.Mode == TypeFallback.PerInstanceFamily ? ch : null));
                            CheckFallbackSize(doc, fi, w ?? cw ?? 0, h ?? ch ?? 0, ctx);
                        }
                        if (Dbl(a, "sill_mm") is double sill) SetSill(fi, sill);
                        if (Dbl(a, "x") is double x && Dbl(a, "y") is double y && fi.Host is Wall host && fi.Location is LocationPoint lp)
                        {
                            var target = Project(((LocationCurve)host.Location).Curve, new XYZ(x / MmPerFoot, y / MmPerFoot, lp.Point.Z));
                            var move = new XYZ(target.X - lp.Point.X, target.Y - lp.Point.Y, 0);
                            if (move.GetLength() > 1e-6) ElementTransformUtils.MoveElement(doc, fi.Id, move);
                        }
                        if (Bool(a, "flip_facing") == true && fi.CanFlipFacing) fi.flipFacing();
                        if (Bool(a, "flip_hand") == true && fi.CanFlipHand) fi.flipHand();
                        // 1.65.2: aim the facing / hand side at a point (e.g. a survey door's swing side and hinge)
                        if (fi.Location is LocationPoint lq)
                        {
                            if (a["facing_to"] is JsonArray ft && ft.Count >= 2 && fi.CanFlipFacing)
                            {
                                var d = new XYZ((double)ft[0] / MmPerFoot - lq.Point.X, (double)ft[1] / MmPerFoot - lq.Point.Y, 0);
                                if (fi.FacingOrientation.DotProduct(d) < 0) fi.flipFacing();
                            }
                            if (a["hand_to"] is JsonArray ht && ht.Count >= 2 && fi.CanFlipHand)
                            {
                                var d = new XYZ((double)ht[0] / MmPerFoot - lq.Point.X, (double)ht[1] / MmPerFoot - lq.Point.Y, 0);
                                if (fi.HandOrientation.DotProduct(d) < 0) fi.flipHand();
                            }
                        }
                    }, canKeepSize: true);
                    var (nw, nh) = InsertSize(doc, fi);
                    return new { element_id = fi.Id.Value, type = fi.Symbol.Name, widthMm = nw, heightMm = nh, at = (fi.Location as LocationPoint) is LocationPoint p ? Pt(p.Point) : null,
                                 facing = new[] { Math.Round(fi.FacingOrientation.X, 3), Math.Round(fi.FacingOrientation.Y, 3) }, hand = new[] { Math.Round(fi.HandOrientation.X, 3), Math.Round(fi.HandOrientation.Y, 3) },
                                 revit = notes, undo = "One undo step in Revit." };
                }
            };

            // ---------------------------------------------------------------- walls
            yield return new RevitTool
            {
                Name = "create_walls",
                Write = true,
                Description = "Make walls, many in one undo step. Each: centre line [x1, y1, x2, y2] model mm, base level, thickness (a basic wall type of that thickness is used or made) or a type, " +
                              "top level or height, base and top offsets. Phase Existing by default (survey). joins: false keeps its ends from joining (faÃ§ade returns, reveals).",
                InputSchema = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["items"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["items"] = McpServer.Obj(
                                ("line", "number[]", "[x1, y1, x2, y2] centre line, model mm", true),
                                ("level", "string", "Base level", true),
                                ("thickness_mm", "number", "Thickness", false),
                                ("type_name", "string", "Or a wall type (e.g. Concept Curtain Wall)", false),
                                ("top_level", "string", "Top level (else height_mm)", false),
                                ("height_mm", "number", "Unconnected height (default: up to the next level)", false),
                                ("base_offset_mm", "number", "", false),
                                ("top_offset_mm", "number", "", false),
                                ("joins", "boolean", "Let its ends join other walls (default true)", false),
                                ("comments", "string", "Comments (default MCP)", false),
                                ("phase", "string", "Phase created (default Existing)", false)),
                        },
                    },
                    ["required"] = new JsonArray("items"),
                },
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    var items = Objects(a, "items");
                    if (items.Count == 0) throw new ArgumentException("items is needed.");
                    var made = new List<object>();
                    var notes = Tx.Run(doc, $"MCP: make {items.Count} wall{(items.Count == 1 ? "" : "s")}", () =>
                    {
                        foreach (var it in items) made.Add(CreateWall(doc, it));
                    });
                    return new { made = made.Count, walls = made, revit = notes, undo = "One undo step in Revit." };
                }
            };

            yield return new RevitTool
            {
                Name = "split_wall",
                Write = true,
                Description = "Split a straight wall in two at a point (projected onto it), like Revit's Split Element. Revit copies the wall with its inserts (windows, doors, openings, wall-hosted GRC/generic models: right face, every parameter); " +
                              "the original wall keeps one part (keep: start | end | auto = the part with more inserts) and its inserts keep their ids; the inserts on the other part are Revit's copies (new ids, listed in renumbered, marks restored, tags re-made on them). " +
                              "Pass phase (the walls' phase name, e.g. \"New Construction\") so the copies keep their phase. Then give each part its own line or type (set_wall_line, change_type). One undo step.",
                InputSchema = McpServer.Obj(("wall_id", "integer", "The wall", true), ("x", "number", "Split point, model mm", true), ("y", "number", "", true),
                    ("gap_mm", "number", "Leave a gap this wide between the parts (default 0)", false),
                    ("keep", "string", "Which part stays the original wall: start, end or auto (default: the part with more inserts)", false),
                    ("phase", "string", "Name the phase so the copies are not moved to the survey phase (they keep their own)", false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    var wall = GetWall(doc, a, "wall_id");
                    SplitKeep = (Str(a, "keep") ?? "auto").ToLowerInvariant();
                    LastSplit = null;
                    long newId = 0;
                    var notes = Tx.Run(doc, "MCP: split wall", () => newId = SplitWall(doc, wall, Dbl(a, "x") ?? 0, Dbl(a, "y") ?? 0, Dbl(a, "gap_mm") ?? 0));
                    var w2 = doc.GetElement(new ElementId(newId)) as Wall;
                    return new
                    {
                        original = new { wall_id = wall.Id.Value, line = Line2(wall), inserts = Hosted(doc, wall).Select(i => i.Id.Value).ToList() },
                        copy = new { wall_id = newId, line = Line2(w2), inserts = Hosted(doc, w2).Select(i => i.Id.Value).ToList() },
                        split = LastSplit, revit = notes, undo = "One undo step in Revit.",
                    };
                }
            };

            yield return new RevitTool
            {
                Name = "set_wall_joins",
                Write = true,
                Description = "Allow or stop walls joining at their ends (start, end or both). Stop joins before moving a faÃ§ade wall so the walls around it are not dragged along. One undo step.",
                InputSchema = McpServer.Obj(("wall_ids", "integer[]", "Walls", true), ("allow", "boolean", "true to allow, false to stop", true), ("ends", "string", "start, end or both (default both)", false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    var ids = Ids(doc, a, "wall_ids", out var missing);
                    bool allow = Bool(a, "allow") ?? true;
                    string ends = (Str(a, "ends") ?? "both").ToLowerInvariant();
                    int changed = 0;
                    var notes = Tx.Run(doc, allow ? "MCP: allow wall joins" : "MCP: stop wall joins", () =>
                    {
                        foreach (var id in ids)
                        {
                            if (!(doc.GetElement(id) is Wall w)) continue;
                            foreach (int end in ends == "start" ? new[] { 0 } : ends == "end" ? new[] { 1 } : new[] { 0, 1 })
                            {
                                if (allow) WallUtils.AllowWallJoinAtEnd(w, end); else WallUtils.DisallowWallJoinAtEnd(w, end);
                            }
                            changed++;
                        }
                    });
                    return new { changed, notFound = missing, revit = notes, undo = "One undo step in Revit." };
                }
            };

            yield return new RevitTool
            {
                Name = "set_wall_extents",
                Write = true,
                Description = "Set walls' base and top: base level and offset, top level and offset, or unconnected height. For parapets, low walls under windows, walls that should stop at a ceiling or run up two floors. One undo step.",
                InputSchema = McpServer.Obj(("wall_ids", "integer[]", "Walls", true),
                    ("base_level", "string", "", false), ("base_offset_mm", "number", "", false),
                    ("top_level", "string", "Top constraint (\"none\" for unconnected)", false), ("top_offset_mm", "number", "", false),
                    ("height_mm", "number", "Unconnected height (sets top to none)", false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    var ids = Ids(doc, a, "wall_ids", out var missing);
                    int changed = 0;
                    var notes = Tx.Run(doc, "MCP: set wall base and top", () =>
                    {
                        foreach (var id in ids)
                        {
                            if (!(doc.GetElement(id) is Wall w)) continue;
                            if (Str(a, "base_level") is string bl) w.get_Parameter(BuiltInParameter.WALL_BASE_CONSTRAINT).Set(FindLevel(doc, bl).Id);
                            if (Dbl(a, "base_offset_mm") is double bo) w.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET).Set(bo / MmPerFoot);
                            if (Dbl(a, "height_mm") is double hh)
                            {
                                w.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE).Set(ElementId.InvalidElementId);
                                w.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM).Set(hh / MmPerFoot);
                            }
                            else if (Str(a, "top_level") is string tl)
                                w.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE).Set(tl.Equals("none", StringComparison.OrdinalIgnoreCase) ? ElementId.InvalidElementId : FindLevel(doc, tl).Id);
                            if (Dbl(a, "top_offset_mm") is double to) w.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET).Set(to / MmPerFoot);
                            changed++;
                        }
                    });
                    return new { changed, notFound = missing, revit = notes, undo = "One undo step in Revit." };
                }
            };

            // ---------------------------------------------------------------- floors, roofs, openings, levels
            yield return new RevitTool
            {
                Name = "create_floor",
                Write = true,
                Description = "Make a floor (slab) from outline loops in model mm: the first loop is the outside, any others are holes (stair wells, lightwells). Thickness picks or makes a floor type. " +
                              "With replace_id the old floor is deleted and this one takes its place (same level and type unless given): the way to correct a slab edge. One undo step.",
                InputSchema = McpServer.Obj(
                    ("loops", "array", "[[ [x,y], [x,y], ... ], [hole...]] model mm, each loop closed implicitly", true),
                    ("level", "string", "Level (default: replaced floor's)", false),
                    ("offset_mm", "number", "Top of slab above the level (default 0)", false),
                    ("thickness_mm", "number", "Thickness (default: replaced floor's, else 300)", false),
                    ("type_name", "string", "Or a floor type", false),
                    ("replace_id", "integer", "A floor to replace", false),
                    ("comments", "string", "Comments (default MCP)", false),
                    ("phase", "string", "Phase created (default Existing)", false),
                    ("slope_from", "number[]", "Ramp / fall: [x,y] model mm where the top is at offset_mm (on or inside the outline)", false),
                    ("slope_to", "number[]", "[x,y] model mm the slope runs to", false),
                    ("rise_mm", "number", "How much higher the top is at slope_to than at slope_from (negative = lower)", false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    var loops = Loops(a, "loops", 0);
                    var sf = Numbers(a, "slope_from"); var st = Numbers(a, "slope_to"); double rise = Dbl(a, "rise_mm") ?? 0;
                    if (loops.Count == 0) throw new ArgumentException("loops is needed: [[[x,y],[x,y],[x,y],...]] in model mm.");
                    Floor old = Long(a, "replace_id") is long rid ? doc.GetElement(new ElementId(rid)) as Floor ?? throw new ArgumentException($"{rid} is not a floor.") : null;
                    Level level = Str(a, "level") is string ln ? FindLevel(doc, ln) : old != null ? doc.GetElement(old.LevelId) as Level : throw new ArgumentException("level is needed.");
                    long newId = 0;
                    var notes = Tx.Run(doc, old == null ? "MCP: make floor" : "MCP: reshape floor", () =>
                    {
                        FloorType ft;
                        if (Str(a, "type_name") is string tn) ft = TypeByName<FloorType>(doc, BuiltInCategory.OST_Floors, tn);
                        else if (Dbl(a, "thickness_mm") is double t) ft = FloorTypeOf(doc, t);
                        else if (old != null) ft = old.FloorType;
                        else ft = FloorTypeOf(doc, 300);
                        double offset = Dbl(a, "offset_mm") ?? (old != null ? old.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM).AsDouble() * MmPerFoot : 0);
                        Floor f;
                        if (sf.Count == 2 && st.Count == 2 && Math.Abs(rise) > 0.1)
                        {
                            // Revit's slope arrow rises from tail to head, with the floor's offset at the tail: put the tail at the low end
                            var lo = rise > 0 ? sf : st; var hi = rise > 0 ? st : sf;
                            if (rise < 0) offset += rise;
                            var tail = new XYZ(lo[0] / MmPerFoot, lo[1] / MmPerFoot, level.Elevation);
                            var head = new XYZ(hi[0] / MmPerFoot, hi[1] / MmPerFoot, level.Elevation);
                            double run = tail.DistanceTo(head) * MmPerFoot;
                            if (run < 10) throw new ArgumentException("slope_from and slope_to are too close.");
                            f = Floor.Create(doc, loops, ft.Id, level.Id, false, Line.CreateBound(tail, head), Math.Abs(rise) / run);
                        }
                        else f = Floor.Create(doc, loops, ft.Id, level.Id);
                        f.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM).Set(offset / MmPerFoot);
                        Finish(doc, f, a, old?.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString(), old);
                        if (old != null) doc.Delete(old.Id);
                        newId = f.Id.Value;
                    });
                    return new { floor_id = newId, replaced = old?.Id.Value, revit = notes, undo = "One undo step in Revit." };
                }
            };

            yield return new RevitTool
            {
                Name = "fit_view_crop",
                Write = true,
                Description = "Fit views' crop boxes to the model (walls, floors, roofs, windows, doors, columns, generic models, railings) as seen in each view, plus margin_mm: " +
                              "elevations and sections cropped to a band, plans cropped too tight. z_from_mm / z_to_mm (model) limit the height range. " +
                              "Changes only the crop box (never the view template). One undo step.",
                InputSchema = McpServer.Obj(
                    ("view_ids", "integer[]", "Views to fit", true),
                    ("margin_mm", "number", "Space round the model (default 1500)", false),
                    ("z_from_mm", "number", "Lowest model height to show", false),
                    ("z_to_mm", "number", "Highest model height to show", false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    var ids = (a["view_ids"] as JsonArray)?.Select(n => (long)n).ToList() ?? new List<long>();
                    double m = (Dbl(a, "margin_mm") ?? 1500) / MmPerFoot;
                    var cats = new[] { BuiltInCategory.OST_Walls, BuiltInCategory.OST_Floors, BuiltInCategory.OST_Roofs, BuiltInCategory.OST_Windows, BuiltInCategory.OST_Doors,
                                       BuiltInCategory.OST_Columns, BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_GenericModel, BuiltInCategory.OST_StairsRailing };
                    var boxes = new FilteredElementCollector(doc).WherePasses(new ElementMulticategoryFilter(cats)).WhereElementIsNotElementType()
                        .Select(e => e.get_BoundingBox(null)).Where(b => b != null).ToList();
                    double? zf = Dbl(a, "z_from_mm") is double z0 ? z0 / MmPerFoot : null, zt = Dbl(a, "z_to_mm") is double z1 ? z1 / MmPerFoot : null;
                    var res = new List<object>();
                    var notes = Tx.Run(doc, "MCP: fit view crops", () =>
                    {
                        foreach (var id in ids)
                        {
                            if (doc.GetElement(new ElementId(id)) is not View v || v.IsTemplate) { res.Add(new { view = id, problem = "not a view" }); continue; }
                            if (v is ViewSheet || Args.Bool(a, "off") == true)
                            {
                                // a sheet has no model crop: switch any crop off (undoes a crop set on a sheet by mistake)
                                try { v.CropBoxActive = false; v.CropBoxVisible = false; } catch (Exception) { }
                                res.Add(new { view = id, name = v.Name, crop = "off" }); continue;
                            }
                            var cb = v.CropBox; var inv = cb.Transform.Inverse;
                            double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
                            foreach (var b in boxes)
                            {
                                double bz0 = zf.HasValue ? Math.Max(b.Min.Z, zf.Value) : b.Min.Z, bz1 = zt.HasValue ? Math.Min(b.Max.Z, zt.Value) : b.Max.Z;
                                if (bz1 < bz0) continue;
                                for (int k = 0; k < 8; k++)
                                {
                                    var p = inv.OfPoint(new XYZ((k & 1) == 0 ? b.Min.X : b.Max.X, (k & 2) == 0 ? b.Min.Y : b.Max.Y, (k & 4) == 0 ? bz0 : bz1));
                                    x0 = Math.Min(x0, p.X); x1 = Math.Max(x1, p.X); y0 = Math.Min(y0, p.Y); y1 = Math.Max(y1, p.Y);
                                }
                            }
                            if (x0 > x1) { res.Add(new { view = id, problem = "no model in range" }); continue; }
                            var nb = new BoundingBoxXYZ { Transform = cb.Transform, Min = new XYZ(x0 - m, y0 - m, cb.Min.Z), Max = new XYZ(x1 + m, y1 + m, cb.Max.Z) };
                            v.CropBoxActive = true; v.CropBox = nb;
                            // the viewport keeps its old centre, so a bigger crop runs off the sheet: re-centre it in the drawing area (left of the title panel)
                            doc.Regenerate();
                            foreach (var vp in new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>().Where(p => p.ViewId == v.Id))
                                if (doc.GetElement(vp.SheetId) is ViewSheet sh)
                                    { vp.SetBoxCenter(new XYZ(sh.Outline.Min.U + 0.45 * (sh.Outline.Max.U - sh.Outline.Min.U), sh.Outline.Min.V + 0.55 * (sh.Outline.Max.V - sh.Outline.Min.V), 0)); vp.LabelOffset = new XYZ(0, -8 / MmPerFoot, 0); }
                            res.Add(new { view = id, name = v.Name, widthMm = Math.Round((x1 - x0 + 2 * m) * MmPerFoot), heightMm = Math.Round((y1 - y0 + 2 * m) * MmPerFoot) });
                        }
                    });
                    return new { views = res, revit = notes, undo = "One undo step in Revit." };
                }
            };

            yield return new RevitTool
            {
                Name = "create_railing",
                Write = true,
                Description = "Make a railing (balustrade, handrail, guard rail) along a path of points in model mm on a level: a terrace edge, a balcony, a stair well. " +
                              "type_name picks a railing type (default: one whose name has 'Handrail' or 'Guard', else the first). One undo step.",
                InputSchema = McpServer.Obj(
                    ("path", "array", "[[x,y], [x,y], ...] model mm, 2 or more points", true),
                    ("level", "string", "Level", true),
                    ("offset_mm", "number", "Base above the level (default 0)", false),
                    ("type_name", "string", "Railing type name (or part of it)", false),
                    ("comments", "string", "", false), ("phase", "string", "", false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    var pts = PointList(a["path"] as JsonArray, 0);
                    if (pts.Count < 2) throw new ArgumentException("path needs at least 2 points.");
                    var level = FindLevel(doc, Str(a, "level"));
                    var types = new FilteredElementCollector(doc).OfClass(typeof(RailingType)).Cast<RailingType>().ToList();
                    if (types.Count == 0) throw new ArgumentException("No railing type is loaded in this project.");
                    string want = Str(a, "type_name");
                    var rt = want != null ? types.FirstOrDefault(t => t.Name.IndexOf(want, StringComparison.OrdinalIgnoreCase) >= 0) ?? throw new ArgumentException($"No railing type like '{want}'. Types: {string.Join(", ", types.Select(t => t.Name))}")
                           : types.FirstOrDefault(t => t.Name.IndexOf("Handrail", StringComparison.OrdinalIgnoreCase) >= 0 || t.Name.IndexOf("Guard", StringComparison.OrdinalIgnoreCase) >= 0) ?? types[0];
                    long id = 0;
                    var notes = Tx.Run(doc, "MCP: make railing", () =>
                    {
                        var cl = new CurveLoop();
                        for (int i = 0; i + 1 < pts.Count; i++)
                            cl.Append(Line.CreateBound(new XYZ(pts[i].X, pts[i].Y, level.Elevation), new XYZ(pts[i + 1].X, pts[i + 1].Y, level.Elevation)));
                        var r = Railing.Create(doc, cl, rt.Id, level.Id);
                        if (Dbl(a, "offset_mm") is double off) r.get_Parameter(BuiltInParameter.STAIRS_RAILING_HEIGHT_OFFSET)?.Set(off / MmPerFoot);
                        Finish(doc, r, a, null, null);
                        id = r.Id.Value;
                    });
                    return new { railing_id = id, type = rt.Name, revit = notes, undo = "One undo step in Revit." };
                }
            };

            yield return new RevitTool
            {
                Name = "create_roof",
                Write = true,
                Description = "Make a footprint roof from an outline in model mm on a level. slopes_deg gives each edge's pitch in order (0 or null = no slope on that edge): a mansard or pitched roof " +
                              "from the survey roof plan and sections. Flat roofs: all 0. One undo step.",
                InputSchema = McpServer.Obj(
                    ("outline", "array", "[[x,y], [x,y], ...] model mm", true),
                    ("level", "string", "Level the roof sits on", true),
                    ("offset_mm", "number", "Base above the level", false),
                    ("slopes_deg", "number[]", "Pitch per edge, degrees", false),
                    ("thickness_mm", "number", "Thickness (default 300)", false),
                    ("type_name", "string", "Or a roof type", false),
                    ("comments", "string", "", false), ("phase", "string", "", false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    var pts = PointList(a["outline"] as JsonArray, 0);
                    if (pts.Count < 3) throw new ArgumentException("outline needs at least 3 points.");
                    var level = FindLevel(doc, Str(a, "level"));
                    var slopes = Numbers(a, "slopes_deg");
                    long id = 0;
                    var notes = Tx.Run(doc, "MCP: make roof", () =>
                    {
                        RoofType rt = Str(a, "type_name") is string tn ? TypeByName<RoofType>(doc, BuiltInCategory.OST_Roofs, tn) : RoofTypeOf(doc, Dbl(a, "thickness_mm") ?? 300);
                        var ca = new CurveArray();
                        for (int i = 0; i < pts.Count; i++) ca.Append(Line.CreateBound(pts[i], pts[(i + 1) % pts.Count]));
                        // Revit 2025 wants an existing array here (a null one throws "Value cannot be null")
                        ModelCurveArray map = new ModelCurveArray();
                        var roof = doc.Create.NewFootPrintRoof(ca, level, rt, out map);
                        int k = 0;
                        foreach (ModelCurve mc in map)
                        {
                            double s = k < slopes.Count ? slopes[k] : 0;
                            roof.set_DefinesSlope(mc, s > 0.01);
                            if (s > 0.01) roof.set_SlopeAngle(mc, Math.Tan(s * Math.PI / 180));
                            k++;
                        }
                        if (Dbl(a, "offset_mm") is double off) roof.get_Parameter(BuiltInParameter.ROOF_LEVEL_OFFSET_PARAM)?.Set(off / MmPerFoot);
                        Finish(doc, roof, a, null, null);
                        id = roof.Id.Value;
                    });
                    return new { roof_id = id, revit = notes, undo = "One undo step in Revit." };
                }
            };

            yield return new RevitTool
            {
                Name = "create_opening",
                Write = true,
                Description = "Cut an opening. kind floor: a hole in floor host_id from loop. kind shaft: a vertical shaft from level to top_level through every floor and roof, from loop. " +
                              "kind wall: a rectangular hole in wall host_id between two corners (x1,y1 at the bottom of one side, x2,y2 at the top of the other) given as from [x,y,z] to [x,y,z] model mm. One undo step.",
                InputSchema = McpServer.Obj(
                    ("kind", "string", "floor, shaft or wall", true),
                    ("host_id", "integer", "Floor or wall (floor, wall)", false),
                    ("loop", "array", "[[x,y], ...] model mm (floor, shaft)", false),
                    ("level", "string", "Bottom level (shaft)", false), ("top_level", "string", "Top level (shaft)", false),
                    ("from", "number[]", "[x,y,z] model mm (wall)", false), ("to", "number[]", "[x,y,z] model mm (wall)", false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    string kind = (Str(a, "kind") ?? "").ToLowerInvariant();
                    long id = 0;
                    var notes = Tx.Run(doc, $"MCP: {kind} opening", () =>
                    {
                        Opening op;
                        if (kind == "wall")
                        {
                            var w = GetWall(doc, a, "host_id");
                            var f = Numbers(a, "from"); var t = Numbers(a, "to");
                            if (f.Count != 3 || t.Count != 3) throw new ArgumentException("from and to are [x,y,z] in model mm.");
                            op = doc.Create.NewOpening(w, new XYZ(f[0], f[1], f[2]) / MmPerFoot, new XYZ(t[0], t[1], t[2]) / MmPerFoot);
                        }
                        else
                        {
                            var pts = PointList(a["loop"] as JsonArray, 0);
                            if (pts.Count < 3) throw new ArgumentException("loop needs at least 3 points.");
                            var ca = new CurveArray();
                            for (int i = 0; i < pts.Count; i++) ca.Append(Line.CreateBound(pts[i], pts[(i + 1) % pts.Count]));
                            if (kind == "floor")
                            {
                                var host = doc.GetElement(new ElementId(Long(a, "host_id") ?? 0)) ?? throw new ArgumentException("host_id is needed.");
                                op = doc.Create.NewOpening(host, ca, true);
                            }
                            else if (kind == "shaft")
                                op = doc.Create.NewOpening(FindLevel(doc, Str(a, "level")), FindLevel(doc, Str(a, "top_level")), ca);
                            else throw new ArgumentException("kind is floor, shaft or wall.");
                        }
                        id = op.Id.Value;
                    });
                    return new { opening_id = id, revit = notes, undo = "One undo step in Revit." };
                }
            };

            yield return new RevitTool
            {
                Name = "single_line_walls",
                Write = true,
                Description = "1.61.0: walls for every wall line of the floor's survey plan that has no wall yet: never skip one. A survey often draws only the face it could reach " +
                              "(a shaft, riser or lift wall seen from the room): S2R builds walls from pairs of lines and leaves those out. This finds wall-layer DWG lines with no wall " +
                              "within cover_mm, and builds: a pair of parallel lines 50-450 apart -> one wall between them at the measured thickness; a single line -> a wall of " +
                              "thickness_mm (default 200, Comments say thickness UNVERIFIED) with one face ON the line, on the side with less linework (the unsurveyed side). " +
                              "Corners are closed. dry_run lists every piece with its side; overrides [{x, y, side: 'left'|'right'|'centre'|'skip'}] fixes a piece near x, y. One undo step.",
                InputSchema = McpServer.Obj(
                    ("level", "string", "The floor (its plan's DWG is read; walls are based here)", true),
                    ("import_id", "integer", "The DWG (default: the one in the level's plan)", false),
                    ("layers", "string[]", "Wall layers, name contains (default BUILDING, PARTITION, WALL)", false),
                    ("thickness_mm", "number", "Thickness for single lines (default 200)", false),
                    ("min_length_mm", "number", "Ignore pieces shorter than this (default 250)", false),
                    ("cover_mm", "number", "A line this close to a wall's face counts as built (default 60)", false),
                    ("box", "number[]", "Only inside [xmin, ymin, xmax, ymax] model mm", false),
                    ("top_offset_mm", "number", "Top: the next level plus this (default 0, e.g. -320 for a slab)", false),
                    ("overrides", "array", "[{ x, y, side: left|right|centre|skip }] for the piece nearest x, y (within 400)", false),
                    ("comments", "string", "Comments (default says thickness UNVERIFIED for single lines)", false),
                    ("dry_run", "boolean", "List the pieces, build nothing (default false)", false)),
                Run = (app, a) => SingleLineWalls(app, a)
            };

            yield return new RevitTool
            {
                Name = "copy_to_levels",
                Write = true,
                Description = "1.61.0: copy elements of one floor onto other floors (Paste Aligned to levels, done properly): walls, floors, ceilings, stairs, doors and " +
                              "windows with their walls, columns, openings. Each copy is re-based on its new level: a wall's base and top go to the target level and the level as many " +
                              "above it as the original spanned, with the same offsets; floors, ceilings and stairs likewise. Use it to stack a surveyed layout on floors with no survey: " +
                              "Comments get the note (default 'STACKED from <level>: UNVERIFIED'). ids or box pick the elements; exclude_ids leaves some out. One undo step.",
                InputSchema = McpServer.Obj(
                    ("from_level", "string", "The floor copied", true),
                    ("to_levels", "string[]", "Floors to copy onto", true),
                    ("ids", "integer[]", "The elements (else every wall, floor, ceiling, stair, door, window, column and opening on from_level, in box if given)", false),
                    ("box", "number[]", "With no ids: only elements whose centre is in [xmin, ymin, xmax, ymax] model mm", false),
                    ("exclude_ids", "integer[]", "Leave these out", false),
                    ("comments", "string", "Comments for the copies", false),
                    ("replace_previous", "boolean", "First delete every element whose Comments equal this copy's comments (redo a copy)", false)),
                Run = (app, a) => CopyToLevels(app, a)
            };

            yield return new RevitTool
            {
                Name = "stack_inserts",
                Write = true,
                Description = "1.61.0: copy windows (or doors) onto other floors at the same plan position, in the wall found there, at each floor's own sill and height " +
                              "(e.g. the head heights read off an elevation): a facade's bays stacked up the building. ids = the inserts on the floor copied; " +
                              "levels = [{ level, sill_mm, height_mm }]. Width and family are kept; a type of the new size is made when needed. One undo step.",
                InputSchema = McpServer.Obj(
                    ("ids", "integer[]", "The windows/doors to stack", true),
                    ("levels", "array", "[{ level, sill_mm, height_mm, dx_mm?, dy_mm? }] (dx/dy shift the bays onto a set-back wall)", true),
                    ("max_dist_mm", "number", "How far the wall may be from the point (default 400)", false),
                    ("comments", "string", "Comments", false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    var src = Numbers(a, "ids").Select(d => doc.GetElement(new ElementId((long)d)) as FamilyInstance).Where(f => f != null).ToList();
                    var lvls = (a["levels"] as JsonArray)?.OfType<JsonObject>().ToList() ?? throw new ArgumentException("levels is needed.");
                    double maxD = (Dbl(a, "max_dist_mm") ?? 400) / MmPerFoot;
                    var made = new List<object>(); var failed = new List<object>();
                    var notes = Tx.Run(doc, $"MCP: stack {src.Count} inserts on {lvls.Count} floors", () =>
                    {
                        foreach (var lv in lvls)
                        {
                            var level = FindLevel(doc, Str(lv, "level"));
                            double? sill = Dbl(lv, "sill_mm"), hgt = Dbl(lv, "height_mm");
                            int n = 0;
                            foreach (var f in src)
                            {
                                try
                                {
                                    // dx/dy: the floor's facade is set back (a terrace in front): same bays, shifted onto the set-back wall.
                                    var p = Flat(((LocationPoint)f.Location).Point) + new XYZ((Dbl(lv, "dx_mm") ?? 0) / MmPerFoot, (Dbl(lv, "dy_mm") ?? 0) / MmPerFoot, 0);
                                    var wall = NearestWall(doc, level, p, maxD) ?? throw new InvalidOperationException("no wall there");
                                    var (w, h) = InsertSize(doc, f);
                                    var sym = SizedSymbol(doc, f.Symbol, w ?? 1000, hgt ?? h ?? 2000);
                                    if (!sym.IsActive) sym.Activate();
                                    var lc = (LocationCurve)wall.Location;
                                    var at = Project(lc.Curve, new XYZ(p.X, p.Y, level.Elevation));
                                    var fi = doc.Create.NewFamilyInstance(new XYZ(at.X, at.Y, level.Elevation), sym, wall, level, Autodesk.Revit.DB.Structure.StructuralType.NonStructural);
                                    doc.Regenerate();
                                    if (sill != null) SetSill(fi, sill.Value);
                                    if (fi.FacingOrientation.DotProduct(f.FacingOrientation) < 0 && fi.CanFlipFacing) fi.flipFacing();
                                    if (fi.HandOrientation.DotProduct(f.HandOrientation) < 0 && fi.CanFlipHand) fi.flipHand();
                                    fi.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(Str(a, "comments") ?? $"Stacked from {f.Id.Value}: UNVERIFIED");
                                    n++;
                                }
                                catch (Exception ex) { failed.Add(new { from = f.Id.Value, level = level.Name, problem = McpServer.Unwrap(ex).Message }); }
                            }
                            made.Add(new { level = level.Name, placed = n });
                        }
                    });
                    return new { levels = made, failed = failed.Take(40).ToList(), revit = notes.Distinct().Take(15).ToList(), undo = "One undo step in Revit." };
                }
            };

            yield return new RevitTool
            {
                Name = "level_sheets",
                Write = true,
                Description = "1.62.0: a sheet series for more floors, made like one sheet laid out by hand (e.g. the existing 10.202 Second Floor Plan): for each level a " +
                              "new plan of the same view type, view template, phase, scale and crop box (named like the source plan, its level name swapped), on a new " +
                              "sheet with the same title block, at the same place on the sheet, with the source sheet's View Type (browser folder). " +
                              "levels = [{ level, number, name, view_name? }], e.g. { level: \"04_Fourth Floor\", number: \"10.204\", name: \"Existing Fourth Floor Plan\" }. " +
                              "A level that already has a plan of that name not on a sheet reuses it. sheet_layout afterwards copies legends/keys. One undo step. Does not save.",
                InputSchema = McpServer.Obj(
                    ("source_sheet", "string", "Sheet number laid out by hand", true),
                    ("levels", "array", "[{ level, number, name, view_name? }]", true),
                    ("dry_run", "boolean", "Do it, report, undo (default false)", false)),
                Run = (app, a) => LevelSheets(Writable(app), a)
            };

            yield return new RevitTool
            {
                Name = "pdf_to_dwg",
                Write = false,
                Description = "1.63.0: turn a vector PDF drawing (a planning elevation, plan or section exported from CAD) into a DWG at true size, so dwg_read, " +
                              "dwg_elevation, elevation_index, cad_overlay and Survey to Revit can read it. info: true first: page size, scale notes ('1:100', '@ A1') and " +
                              "words with their sheet positions (sheet mm, origin bottom-left). Then convert with scale (100 for 1:100) or calibrate {a:[x,y], b:[x,y], distance_mm} " +
                              "(two sheet points a known real distance apart, e.g. two level lines: needed when the PDF was printed to fit); origin {sheet:[x,y], real:[x,y]} " +
                              "puts a sheet point on real coordinates (e.g. a ground level line on 0); crop [x1,y1,x2,y2] sheet mm keeps one drawing of a sheet. Lines go on " +
                              "layers by colour and pen width (PDF_RRGGBB_w), words on PDF_TEXT; fills are skipped unless fills: true. Writes into out (default: a 'PDF to DWG' " +
                              "folder beside the PDF); never overwrites. Changes nothing in the model.",
                InputSchema = McpServer.Obj(
                    ("path", "string", "The PDF", true),
                    ("page", "integer", "Page (default 1)", false),
                    ("info", "boolean", "Only report the page: size, scale notes, words (default false)", false),
                    ("contains", "string", "With info: only words containing this", false),
                    ("scale", "number", "Scale denominator, 100 for 1:100 (default 100)", false),
                    ("calibrate", "object", "{ a: [x,y], b: [x,y], distance_mm } sheet mm points and their real distance; overrides scale", false),
                    ("origin", "object", "{ sheet: [x,y], real: [x,y] }", false),
                    ("crop", "number[]", "[x1, y1, x2, y2] sheet mm", false),
                    ("fills", "boolean", "Also outlines of filled shapes (default false)", false),
                    ("text", "boolean", "Words as text (default true)", false),
                    ("out", "string", "Output .dwg or .dxf path", false)),
                Run = (app, a) =>
                {
                    string pdf = Str(a, "path") ?? throw new ArgumentException("path is needed.");
                    if (!System.IO.File.Exists(pdf)) throw new ArgumentException("No such file: " + pdf);
                    int page = (int)(Dbl(a, "page") ?? 1);
                    if (Bool(a, "info") == true) return Survey.PdfDrawing.Info(pdf, page, Str(a, "contains"));
                    (double, double)? P(JsonNode n) => n is JsonArray arr && arr.Count >= 2 ? ((double)arr[0], (double)arr[1]) : ((double, double)?)null;
                    var o = new Survey.PdfDrawingOptions
                    {
                        Page = page, Scale = Dbl(a, "scale") ?? 100, Fills = Bool(a, "fills") == true, Text = Bool(a, "text") != false,
                        Crop = a["crop"] is JsonArray cr ? cr.Select(v => (double)v).ToArray() : null,
                    };
                    if (a["calibrate"] is JsonObject cal) { o.CalA = P(cal["a"]); o.CalB = P(cal["b"]); o.CalDistanceMm = Dbl(cal, "distance_mm"); }
                    if (a["origin"] is JsonObject org) { o.OriginSheet = P(org["sheet"]); o.OriginReal = P(org["real"]); }
                    string outPath = Str(a, "out") ?? System.IO.Path.Combine(System.IO.Path.GetDirectoryName(pdf), "PDF to DWG",
                        System.IO.Path.GetFileNameWithoutExtension(pdf) + (page > 1 ? $" p{page}" : "") + ".dwg");
                    var r = Survey.PdfDrawing.Convert(pdf, outPath, o);
                    return new
                    {
                        output = r.Output, format = r.Format, sheetMm = new[] { r.SheetWidthMm, r.SheetHeightMm }, rotation = r.Rotation,
                        scale = $"1:{r.MmPerSheetMm:0.###}", lines = r.Lines, texts = r.Texts, skippedFills = r.SkippedFills, duplicates = r.Duplicates,
                        extentsMm = r.ExtentsMm, layers = r.Layers.OrderByDescending(kv => kv.Value).Take(20).ToDictionary(kv => kv.Key, kv => kv.Value), notes = r.Notes,
                        next = "dwg_read path: the output to check sizes (a known bay or floor height), then elevation_index / dwg_elevation / cad_overlay.",
                    };
                }
            };

            yield return new RevitTool
            {
                Name = "create_stairs",
                Write = true,
                Description = "1.61.0: a real Revit stair (runs + landings) from the survey's flights. runs in walking order, bottom to top: each the walking line " +
                              "[x1,y1,x2,y2] model mm from its first riser to its last, its width_mm and risers (a flight of n risers has n-1 treads). Landings are made " +
                              "automatically between runs. Riser height = (top - base) / total risers; going_mm the tread depth (else from the first run). " +
                              "Top: top_level (+ top_offset_mm). Comments say what was assumed. One undo step.",
                InputSchema = McpServer.Obj(
                    ("base_level", "string", "Level it starts on", true),
                    ("top_level", "string", "Level it arrives at", true),
                    ("top_offset_mm", "number", "Arrive this far above/below top_level (e.g. a half level)", false),
                    ("base_offset_mm", "number", "Start this far above base_level", false),
                    ("runs", "array", "[{ line: [x1,y1,x2,y2], width_mm, risers }] bottom to top", true),
                    ("going_mm", "number", "Tread depth", false),
                    ("comments", "string", "Comments", false)),
                Run = (app, a) => CreateStairs(app, a)
            };

            yield return new RevitTool
            {
                Name = "door_swing_fit",
                Write = true,
                Description = "1.61.0: turn every door on a floor to swing as the survey plan draws it. For each door the swing arc of the survey DWG at that opening " +
                              "(radius about the door's width, centre at a jamb) gives the hinge jamb and the side it opens to; the door's own plan arc gives how it is now; " +
                              "a door opening to the wrong side is flipped (facing), a door hinged on the wrong jamb is flipped (hand). Works for any door family. " +
                              "Doors with no survey arc are listed, not changed. dry_run reports, changes nothing. One undo step.",
                InputSchema = McpServer.Obj(
                    ("level", "string", "The floor", true),
                    ("import_id", "integer", "The survey DWG (default: the one in the level's plan)", false),
                    ("view_id", "integer", "Plan view to read the doors' own swing from (default: the plan the DWG is in)", false),
                    ("ids", "integer[]", "Only these doors", false),
                    ("dry_run", "boolean", "Report only (default false)", false)),
                Run = (app, a) => DoorSwingFit(app, a)
            };

            yield return new RevitTool
            {
                Name = "create_grids",
                Write = true,
                Description = "Make grid lines, many in one undo step. Each: name (e.g. A, 1) and line [x1, y1, x2, y2] in model mm (straight). " +
                              "Take them from the survey or the structural drawings: through measured column centres, never guessed. " +
                              "A name already used is reported and that grid skipped (rename_existing: true renames the old one to \"<name>-old\" instead). " +
                              "comments goes into each grid's Comments (e.g. the source, or UNVERIFIED). One undo step.",
                InputSchema = McpServer.Obj(
                    ("items", "array", "[{ name, line: [x1,y1,x2,y2], comments? }] model mm", true),
                    ("type_name", "string", "Grid type (default: the model's default grid type)", false),
                    ("comments", "string", "Comments for every grid unless an item gives its own", false),
                    ("rename_existing", "boolean", "A grid of the same name is renamed <name>-old instead of skipping the new one (default false)", false),
                    ("dry_run", "boolean", "Make them, report, undo (default false)", false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    var items = (a["items"] as JsonArray)?.OfType<JsonObject>().ToList() ?? throw new ArgumentException("items is needed.");
                    if (items.Count == 0) throw new ArgumentException("items is empty.");
                    bool dry = Bool(a, "dry_run") == true;
                    var made = new List<object>(); var failed = new List<object>();
                    var existing = new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>().ToDictionary(g => g.Name, g => g, StringComparer.OrdinalIgnoreCase);
                    GridType gt = null;
                    if (Str(a, "type_name") is string tn)
                        gt = new FilteredElementCollector(doc).OfClass(typeof(GridType)).Cast<GridType>().FirstOrDefault(t => t.Name.Equals(tn, StringComparison.OrdinalIgnoreCase))
                             ?? throw new ArgumentException($"No grid type called \"{tn}\".");
                    List<string> notes = new List<string>();
                    try
                    {
                        notes = Tx.Run(doc, $"MCP: make {items.Count} grid{(items.Count == 1 ? "" : "s")}", () =>
                        {
                            foreach (var it in items)
                            {
                                string name = Str(it, "name");
                                try
                                {
                                    if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("name is needed");
                                    var ln = (it["line"] as JsonArray)?.Select(n => (double)n).ToList();
                                    if (ln == null || ln.Count != 4) throw new ArgumentException("line is [x1, y1, x2, y2] in model mm");
                                    var p1 = new XYZ(ln[0], ln[1], 0) / MmPerFoot; var p2 = new XYZ(ln[2], ln[3], 0) / MmPerFoot;
                                    if (p1.DistanceTo(p2) * MmPerFoot < 100) throw new ArgumentException("line is shorter than 100 mm");
                                    if (existing.TryGetValue(name, out var old))
                                    {
                                        if (Bool(a, "rename_existing") != true) throw new InvalidOperationException($"a grid called {name} already exists (id {old.Id.Value})");
                                        old.Name = name + "-old";
                                    }
                                    var g = Grid.Create(doc, Line.CreateBound(p1, p2));
                                    g.Name = name;
                                    if (gt != null) g.ChangeTypeId(gt.Id);
                                    g.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(Str(it, "comments") ?? Str(a, "comments") ?? DefaultComment);
                                    existing[name] = g;
                                    made.Add(new { id = g.Id.Value, name, line = ln });
                                }
                                catch (Exception ex) { failed.Add(new { name, problem = ex.Message }); }
                            }
                            if (dry || made.Count == 0) throw new NothingDoneException();
                        });
                    }
                    catch (NothingDoneException) { return new { made = dry ? made.Count : 0, dryRun = dry, grids = made, failed, undo = (string)null, note = dry ? "Dry run: nothing was kept." : "Nothing was made." }; }
                    return new { made = made.Count, grids = made, failed, revit = notes, undo = "One undo step in Revit." };
                }
            };

            yield return new RevitTool
            {
                Name = "floor_openings",
                Write = true,
                Description = "Cut openings in a floor (slab), many in one undo step: stair wells, lift shafts, risers. Each item is either a loop [[x,y], ...] model mm, " +
                              "or a point x, y inside the shaft: the hole then follows the inside faces of the walls that enclose that point on the floor's level (as a room would), " +
                              "so the walls must close around it. max_area_m2 (default 60) stops a point that lands in a big open room from cutting it. " +
                              "dry_run reports each hole's outline and area and keeps nothing. One undo step.",
                InputSchema = McpServer.Obj(
                    ("floor_id", "integer", "The floor to cut", true),
                    ("items", "array", "[{ x, y, name? } or { loop: [[x,y], ...], name? }]", true),
                    ("level", "string", "Level whose walls enclose the points (default: the floor's level)", false),
                    ("max_area_m2", "number", "Largest hole allowed from a point (default 60)", false),
                    ("dry_run", "boolean", "Report the outlines, keep nothing (default false)", false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    var floor = doc.GetElement(new ElementId(Long(a, "floor_id") ?? 0)) as Floor ?? throw new ArgumentException("floor_id must be a floor.");
                    var level = Str(a, "level") is string ln ? FindLevel(doc, ln) : doc.GetElement(floor.LevelId) as Level ?? throw new ArgumentException("The floor has no level: give level.");
                    var items = (a["items"] as JsonArray)?.OfType<JsonObject>().ToList() ?? throw new ArgumentException("items is needed.");
                    double maxArea = Dbl(a, "max_area_m2") ?? 60;
                    bool dry = Bool(a, "dry_run") == true;
                    var made = new List<object>(); var failed = new List<object>();
                    double z = level.Elevation;
                    List<string> notes = new List<string>();
                    try
                    {
                        notes = Tx.Run(doc, $"MCP: {items.Count} floor opening{(items.Count == 1 ? "" : "s")}", () =>
                        {
                            foreach (var it in items)
                            {
                                string name = Str(it, "name");
                                try
                                {
                                    List<XYZ> pts;
                                    if (it["loop"] is JsonArray loopArr)
                                        pts = PointList(loopArr, z);
                                    else
                                    {
                                        double x = Dbl(it, "x") ?? throw new ArgumentException("give x, y or a loop");
                                        double y = Dbl(it, "y") ?? throw new ArgumentException("give x, y or a loop");
                                        pts = EnclosureAt(doc, level, x, y);
                                    }
                                    if (pts.Count < 3) throw new InvalidOperationException("outline needs at least 3 points");
                                    double area = Math.Abs(ShoelaceFt(pts)) * MmPerFoot * MmPerFoot / 1e6;
                                    if (it["loop"] == null && area > maxArea) throw new InvalidOperationException($"the walls around that point enclose {area:F1} mÂ², more than max_area_m2 {maxArea}: not a shaft, or the walls leave a gap");
                                    var ca = new CurveArray();
                                    for (int i = 0; i < pts.Count; i++)
                                    {
                                        var p = new XYZ(pts[i].X, pts[i].Y, z); var q = new XYZ(pts[(i + 1) % pts.Count].X, pts[(i + 1) % pts.Count].Y, z);
                                        if (p.DistanceTo(q) > 1e-3) ca.Append(Line.CreateBound(p, q));
                                    }
                                    var op = doc.Create.NewOpening(floor, ca, true);
                                    made.Add(new { id = op.Id.Value, name, areaM2 = Math.Round(area, 2), outline = pts.Select(p => new[] { Math.Round(p.X * MmPerFoot), Math.Round(p.Y * MmPerFoot) }).ToList() });
                                }
                                catch (Exception ex) when (!(ex is NothingDoneException)) { failed.Add(new { name, x = Dbl(it, "x"), y = Dbl(it, "y"), problem = ex.Message }); }
                            }
                            if (dry || made.Count == 0) throw new NothingDoneException();
                        });
                    }
                    catch (NothingDoneException) { return new { cut = 0, dryRun = dry, openings = made, failed, undo = (string)null, note = dry ? "Dry run: nothing was kept." : "Nothing was cut." }; }
                    return new { cut = made.Count, openings = made, failed, revit = notes, undo = "One undo step in Revit." };
                }
            };

            yield return new RevitTool
            {
                Name = "create_level",
                Write = true,
                Description = "Make a level at an elevation (mm, project), with a floor plan for it unless plan is false. For parapets, roof levels, mezzanines and split floors. One undo step.",
                InputSchema = McpServer.Obj(("name", "string", "Name", true), ("elevation_mm", "number", "Elevation in the model's mm", true), ("plan", "boolean", "Make its floor plan (default true)", false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    string name = Str(a, "name") ?? throw new ArgumentException("name is needed.");
                    long id = 0, viewId = 0;
                    var notes = Tx.Run(doc, "MCP: make level", () =>
                    {
                        var l = Level.Create(doc, (Dbl(a, "elevation_mm") ?? 0) / MmPerFoot);
                        l.Name = name;
                        id = l.Id.Value;
                        if (Bool(a, "plan") != false)
                        {
                            var vft = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().FirstOrDefault(v => v.ViewFamily == ViewFamily.FloorPlan);
                            if (vft != null) viewId = ViewPlan.Create(doc, vft.Id, l.Id).Id.Value;
                        }
                    });
                    return new { level_id = id, plan_view_id = viewId == 0 ? (long?)null : viewId, revit = notes, undo = "One undo step in Revit." };
                }
            };

            yield return new RevitTool
            {
                Name = "save_model",
                Write = true,
                Description = "Save the open project to its file (as Ctrl+S). Only a project that already has a file; never Save As. Use after a block of work so nothing is lost.",
                InputSchema = McpServer.Obj(),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    if (string.IsNullOrEmpty(doc.PathName)) throw new InvalidOperationException("The project has never been saved: ask the user to Save As first.");
                    if (doc.IsWorkshared) throw new InvalidOperationException("Workshared model: synchronise in Revit instead.");
                    doc.Save();
                    return new { saved = doc.PathName, at = DateTime.Now.ToString("HH:mm:ss") };
                }
            };

            // ---------------------------------------------------------------- faÃ§ade details
            yield return new RevitTool
            {
                Name = "model_sweep",
                Write = true,
                Description = "FaÃ§ade detail as a solid swept along a path: cornices, string courses, parapet copings, plinths, sills, hood mouldings, rustication bands. " +
                              "profile: closed outline [[u,v], ...] in mm across the path, u to the LEFT of the path's direction (horizontal), v up, measured from the path. " +
                              "path: [[x,y,z], ...] model mm (z absolute, use the level elevation + height). Made as a DirectShape (Generic Models unless category is given). One undo step.",
                InputSchema = McpServer.Obj(
                    ("profile", "array", "[[u,v], ...] mm, closed implicitly", true),
                    ("path", "array", "[[x,y,z], ...] model mm, 2 or more points", true),
                    ("closed", "boolean", "The path goes back to its first point", false),
                    ("name", "string", "What it is, e.g. Cornice", false),
                    ("category", "string", "Generic Models (default), Walls, Roofs, Floors, Columns...", false),
                    ("comments", "string", "", false), ("phase", "string", "", false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    var prof = (a["profile"] as JsonArray)?.OfType<JsonArray>().Select(p => new { u = Num(p, 0), v = Num(p, 1) }).ToList() ?? throw new ArgumentException("profile is needed.");
                    var path = PointList(a["path"] as JsonArray, 0, true);
                    if (prof.Count < 3 || path.Count < 2) throw new ArgumentException("profile needs 3+ points and path 2+.");
                    if (Bool(a, "closed") == true) path.Add(path[0]);
                    long id = 0; int pieces = 0;
                    var notes = Tx.Run(doc, $"MCP: {Str(a, "name") ?? "faÃ§ade detail"}", () =>
                    {
                        var solids = new List<GeometryObject>();
                        try
                        {
                            solids.Add(SweepWhole(path, prof.Select(p => (p.u, p.v)).ToList()));
                            pieces = 1;
                        }
                        catch
                        {
                            // A path with sharp corners can fail as one sweep: sweep each straight run, mitred at the corners.
                            foreach (var s in SweepPieces(path, prof.Select(p => (p.u, p.v)).ToList())) solids.Add(s);
                            pieces = solids.Count;
                        }
                        id = MakeShape(doc, solids, a).Id.Value;
                    });
                    return new { element_id = id, pieces, revit = notes, undo = "One undo step in Revit." };
                }
            };

            yield return new RevitTool
            {
                Name = "model_extrusion",
                Write = true,
                Description = "FaÃ§ade detail as a flat outline pushed out: piers, pilasters, quoins, panels, window surrounds, chimney stacks, balcony slabs, blocked-up window infill. " +
                              "outline: [[x,y,z], ...] model mm, flat (all in one plane); depth_mm pushed along direction [dx,dy,dz] (default straight up). " +
                              "For a pier on an elevation: outline in the wall's face plane, direction out of the wall. DirectShape, Generic Models unless category is given. One undo step.",
                InputSchema = McpServer.Obj(
                    ("outline", "array", "[[x,y,z], ...] model mm, flat", true),
                    ("depth_mm", "number", "How far to push it", true),
                    ("direction", "number[]", "[dx,dy,dz], default [0,0,1]", false),
                    ("holes", "array", "Holes in the outline: [[[x,y,z], ...], ...]", false),
                    ("name", "string", "What it is, e.g. Pier", false),
                    ("category", "string", "Generic Models (default), Walls, Roofs, Floors, Columns...", false),
                    ("comments", "string", "", false), ("phase", "string", "", false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    var outline = PointList(a["outline"] as JsonArray, 0, true);
                    if (outline.Count < 3) throw new ArgumentException("outline needs 3+ points.");
                    var dirN = Numbers(a, "direction");
                    var dir = dirN.Count == 3 ? new XYZ(dirN[0], dirN[1], dirN[2]) : XYZ.BasisZ;
                    if (dir.GetLength() < 1e-9) throw new ArgumentException("direction cannot be zero.");
                    double depth = (Dbl(a, "depth_mm") ?? 0) / MmPerFoot;
                    if (depth <= 0) throw new ArgumentException("depth_mm must be more than 0.");
                    long id = 0;
                    var notes = Tx.Run(doc, $"MCP: {Str(a, "name") ?? "faÃ§ade detail"}", () =>
                    {
                        var loops = new List<CurveLoop> { Loop(outline) };
                        foreach (var h in (a["holes"] as JsonArray)?.OfType<JsonArray>() ?? Enumerable.Empty<JsonArray>())
                        {
                            var hp = PointList(h, 0, true);
                            if (hp.Count >= 3) loops.Add(Loop(hp));
                        }
                        var solid = GeometryCreationUtilities.CreateExtrusionGeometry(loops, dir.Normalize(), depth);
                        id = MakeShape(doc, new List<GeometryObject> { solid }, a).Id.Value;
                    });
                    return new { element_id = id, revit = notes, undo = "One undo step in Revit." };
                }
            };
        }

        // ================================================================ transactions without dialogs

        /// <summary>
        /// Runs a change as one undo step with no Revit dialogs. Warnings are dismissed and reported. Errors that Revit
        /// can resolve by unjoining or detaching are resolved that way. Errors whose only way out deletes elements roll
        /// the whole change back, and the error says which elements so it can be done another way.
        /// </summary>
        internal static class Tx
        {
            /// <summary>Also a failure preprocessor on its own, for a transaction run elsewhere (the DWG build): unjoin, never delete.</summary>
            internal static IFailuresPreprocessor Preprocessor(out Func<List<string>> notes, out Func<List<string>> blocking)
            {
                var q = new Quiet();
                notes = () => q.Notes;
                blocking = () => q.Blocking;
                return q;
            }

            public static List<string> Run(Document doc, string name, Action body)
            {
                var pre = new Quiet();
                using (var tx = new Transaction(doc, name))
                {
                    var opts = tx.GetFailureHandlingOptions();
                    opts.SetFailuresPreprocessor(pre);
                    opts.SetClearAfterRollback(true);
                    opts.SetForcedModalHandling(false);
                    tx.SetFailureHandlingOptions(opts);
                    tx.Start();
                    try { body(); }
                    catch
                    {
                        if (tx.HasStarted() && !tx.HasEnded()) tx.RollBack();
                        throw;
                    }
                    var status = tx.Commit();
                    if (status != TransactionStatus.Committed)
                        throw new RevitRefusedException("Revit refused the change, so nothing was changed. " +
                            (pre.Blocking.Count > 0 ? string.Join(" ", pre.Blocking) : "Status: " + status) +
                            " Try another way: stop the joins first (set_wall_joins), split the wall (split_wall), or move the elements named.",
                            pre.BlockingTexts, pre.FailingIds);
                }
                return pre.Notes.Distinct().Take(20).ToList();
            }

            private sealed class Quiet : IFailuresPreprocessor
            {
                public readonly List<string> Notes = new List<string>();
                public readonly List<string> Blocking = new List<string>();
                public readonly List<string> BlockingTexts = new List<string>();
                public readonly List<long> FailingIds = new List<long>();

                public FailureProcessingResult PreprocessFailures(FailuresAccessor fa)
                {
                    bool resolved = false;
                    var messages = fa.GetFailureMessages();
                    // 1.14.7: when any error can't be detached, the change is rolled back without resolving the others first.
                    // Resolving some failures and then rolling back in the same pass ("Can't keep elements joined" detached,
                    // "Element is reversed" blocking) is the pattern seen just before Revit died in the wall fallback.
                    bool blocked = messages.Any(m => m.GetSeverity() != FailureSeverity.Warning
                        && !(m.HasResolutions() && m.HasResolutionOfType(FailureResolutionType.DetachElements)));
                    foreach (var m in messages)
                    {
                        string text = m.GetDescriptionText();
                        string ids = string.Join(", ", m.GetFailingElementIds().Select(i => i.Value).Take(12));
                        if (m.GetSeverity() == FailureSeverity.Warning)
                        {
                            Notes.Add($"Warning dismissed: {text}" + (ids.Length > 0 ? $" ({ids})" : ""));
                            fa.DeleteWarning(m);
                            continue;
                        }
                        // Errors: unjoin/detach is safe (nothing is lost); deleting elements is not done silently.
                        if (!blocked && m.HasResolutions() && m.HasResolutionOfType(FailureResolutionType.DetachElements))
                        {
                            m.SetCurrentResolutionType(FailureResolutionType.DetachElements);
                            fa.ResolveFailure(m);
                            Notes.Add($"Unjoined: {text}" + (ids.Length > 0 ? $" ({ids})" : ""));
                            resolved = true;
                            continue;
                        }
                        if (blocked && m.HasResolutions() && m.HasResolutionOfType(FailureResolutionType.DetachElements)) { Notes.Add($"Not unjoined (the change is rolled back for another reason): {text}"); continue; }
                        Blocking.Add($"\"{text}\"" + (ids.Length > 0 ? $" for elements {ids}." : "."));
                        BlockingTexts.Add(text);
                        FailingIds.AddRange(m.GetFailingElementIds().Select(i => i.Value));
                    }
                    if (Blocking.Count > 0) return FailureProcessingResult.ProceedWithRollBack;
                    return resolved ? FailureProcessingResult.ProceedWithCommit : FailureProcessingResult.Continue;
                }
            }
        }

        // ================================================================ windows and doors

        /// <summary>place_inserts for one item, inside a transaction the caller runs (survey_autofix).</summary>
        internal static object PlaceInsertHere(Document doc, JsonObject it, InsertCtx ctx = null) => PlaceInsert(doc, it, ctx);

        /// <summary>set_insert's reshape and slide, inside a transaction the caller runs (survey_autofix).</summary>
        internal static void ReshapeInsert(Document doc, FamilyInstance fi, double? widthMm, double? heightMm, double? sillMm, XYZ slideTo = null, InsertCtx ctx = null)
        {
            if (widthMm != null || heightMm != null)
            {
                var (cw, ch) = InsertSize(doc, fi);
                // families whose size the parameters do not give: head minus sill, and the hosted opening's width
                double? sillNow = fi.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM)?.AsDouble() * MmPerFoot;
                double? headNow = fi.get_Parameter(BuiltInParameter.INSTANCE_HEAD_HEIGHT_PARAM)?.AsDouble() * MmPerFoot;
                if ((ch == null || ch <= 0) && sillNow != null && headNow != null && headNow > sillNow) ch = Math.Round(headNow.Value - sillNow.Value);
                if (cw == null || cw <= 0) cw = SymbolSize(fi.Symbol).w;
                double newW = widthMm ?? cw ?? 0, newH = heightMm ?? ch ?? 0;
                if (newW <= 0 || newH <= 0) throw new InvalidOperationException($"the window's current {(newW <= 0 ? "width" : "height")} cannot be read: give both width and height");
                var sym = SizedSymbol(doc, fi.Symbol, newW, newH, ctx);
                if (sym.Id != fi.Symbol.Id) fi.Symbol = sym;
                if (ctx?.Mode != TypeFallback.KeepSize)
                    SetInstanceSize(fi, widthMm ?? (ctx?.Mode == TypeFallback.PerInstanceFamily ? newW : (double?)null), heightMm ?? (ctx?.Mode == TypeFallback.PerInstanceFamily ? newH : (double?)null));
                CheckFallbackSize(doc, fi, newW, newH, ctx);
            }
            if (sillMm is double sill) SetSill(fi, sill);
            if (slideTo != null && fi.Host is Wall host && fi.Location is LocationPoint lp)
            {
                var target = Project(((LocationCurve)host.Location).Curve, new XYZ(slideTo.X, slideTo.Y, lp.Point.Z));
                var move = new XYZ(target.X - lp.Point.X, target.Y - lp.Point.Y, 0);
                if (move.GetLength() > 1e-6) ElementTransformUtils.MoveElement(doc, fi.Id, move);
            }
        }

        internal static (double? w, double? h) InsertSizeOf(Document doc, FamilyInstance fi) => InsertSize(doc, fi);

        private static object PlaceInsert(Document doc, JsonObject it, InsertCtx ctx = null)
        {
            string catName = (Str(it, "category") ?? "Windows").ToLowerInvariant();
            var bic = catName.StartsWith("door") ? BuiltInCategory.OST_Doors : catName.StartsWith("window") ? BuiltInCategory.OST_Windows : throw new ArgumentException("category is Windows or Doors.");
            double x = (Dbl(it, "x") ?? throw new ArgumentException("x is needed.")) / MmPerFoot;
            double y = (Dbl(it, "y") ?? throw new ArgumentException("y is needed.")) / MmPerFoot;

            Wall wall;
            if (Long(it, "wall_id") is long wid) wall = doc.GetElement(new ElementId(wid)) as Wall ?? throw new ArgumentException($"{wid} is not a wall.");
            else
            {
                var level = FindLevel(doc, Str(it, "level") ?? throw new ArgumentException("Give wall_id, or level to find the nearest wall."));
                wall = NearestWall(doc, level, new XYZ(x, y, 0), 1500 / MmPerFoot) ?? throw new InvalidOperationException("No wall within 1.5 m of that point on " + level.Name + ".");
            }
            var hostLevel = doc.GetElement(wall.get_Parameter(BuiltInParameter.WALL_BASE_CONSTRAINT).AsElementId()) as Level;
            double baseZ = hostLevel.Elevation + wall.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET).AsDouble();
            var at = Project(((LocationCurve)wall.Location).Curve, new XYZ(x, y, baseZ));

            FamilySymbol sym = BaseSymbol(doc, bic, Str(it, "family"), Str(it, "type_name"));
            double? w = Dbl(it, "width_mm"), h = Dbl(it, "height_mm");
            if (Str(it, "type_name") == null && (w != null || h != null))
            {
                var (bw, bh) = SymbolSize(sym);
                sym = SizedSymbol(doc, sym, w ?? bw ?? 900, h ?? bh ?? 2100, ctx);
            }
            if (!sym.IsActive) { sym.Activate(); doc.Regenerate(); }

            double sill = Dbl(it, "sill_mm") ?? (bic == BuiltInCategory.OST_Doors ? 0 : 900);
            var fi = doc.Create.NewFamilyInstance(new XYZ(at.X, at.Y, baseZ), sym, wall, hostLevel, StructuralType.NonStructural);
            SetSill(fi, sill);
            SetInstanceSize(fi, w, h);
            doc.Regenerate(); // so the size read back below is the real one
            if (w != null && h != null) CheckFallbackSize(doc, fi, w.Value, h.Value, ctx);
            if (Bool(it, "flip_facing") == true && fi.CanFlipFacing) fi.flipFacing();
            if (Bool(it, "flip_hand") == true && fi.CanFlipHand) fi.flipHand();
            if (Str(it, "mark") is string mark) fi.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.Set(mark);
            fi.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(Str(it, "comments") ?? DefaultComment);
            var phaseId = Str(it, "phase") is string ph ? FindPhase(doc, ph) : wall.get_Parameter(BuiltInParameter.PHASE_CREATED)?.AsElementId();
            if (phaseId != null && phaseId != ElementId.InvalidElementId) fi.get_Parameter(BuiltInParameter.PHASE_CREATED)?.Set(phaseId);
            var (fw, fh) = InsertSize(doc, fi);
            return new { id = fi.Id.Value, category = fi.Category.Name, type = $"{sym.FamilyName}: {sym.Name}", wall_id = wall.Id.Value, at = Pt(new XYZ(at.X, at.Y, baseZ)), sillMm = Math.Round(sill), widthMm = fw, heightMm = fh };
        }

        private static FamilySymbol BaseSymbol(Document doc, BuiltInCategory bic, string family, string typeName)
        {
            var symbols = new FilteredElementCollector(doc).OfCategory(bic).WhereElementIsElementType().OfType<FamilySymbol>().ToList();
            if (symbols.Count == 0) throw new InvalidOperationException($"The model has no {(bic == BuiltInCategory.OST_Doors ? "door" : "window")} family loaded. Load one in Revit first.");
            if (typeName != null)
                return symbols.FirstOrDefault(s => $"{s.FamilyName}: {s.Name}".Equals(typeName, StringComparison.OrdinalIgnoreCase))
                    ?? symbols.FirstOrDefault(s => s.Name.Equals(typeName, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ArgumentException($"No type called \"{typeName}\". See list_types.");
            if (family != null)
                return symbols.FirstOrDefault(s => s.FamilyName.Equals(family, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ArgumentException($"No family called \"{family}\". Families: {string.Join(", ", symbols.Select(s => s.FamilyName).Distinct())}.");
            var used = new FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType().OfType<FamilyInstance>()
                .GroupBy(f => f.Symbol.Family.Id).OrderByDescending(g => g.Count()).FirstOrDefault();
            return used != null ? symbols.First(s => s.Family.Id == used.Key) : symbols[0];
        }

        private static readonly BuiltInParameter[] WidthParams = { BuiltInParameter.WINDOW_WIDTH, BuiltInParameter.DOOR_WIDTH, BuiltInParameter.FAMILY_WIDTH_PARAM, BuiltInParameter.FAMILY_ROUGH_WIDTH_PARAM };
        private static readonly BuiltInParameter[] HeightParams = { BuiltInParameter.WINDOW_HEIGHT, BuiltInParameter.DOOR_HEIGHT, BuiltInParameter.FAMILY_HEIGHT_PARAM, BuiltInParameter.FAMILY_ROUGH_HEIGHT_PARAM };

        private static Parameter SizeParam(Element e, BuiltInParameter[] bips, string name)
        {
            foreach (var b in bips) if (e.get_Parameter(b) is Parameter p && p.StorageType == StorageType.Double && !p.IsReadOnly) return p;
            var lp = e.LookupParameter(name);
            return lp != null && lp.StorageType == StorageType.Double && !lp.IsReadOnly ? lp : null;
        }

        /// <summary>
        /// level_sheets: one plan + sheet per level, copied from a sheet laid out by hand. A view's level cannot change, so
        /// sheet_duplicate cannot make other floors: a new ViewPlan on each level takes the source plan's view type, template,
        /// phase, scale and crop box; the viewport takes the source's type and box centre, so every plan lands in the same
        /// place (same crop box + same box centre = same position; no model-to-sheet transform needed).
        /// </summary>
        private static object LevelSheets(Document doc, JsonObject a)
        {
            string srcNo = Str(a, "source_sheet") ?? throw new ArgumentException("source_sheet is needed, e.g. 10.202.");
            var sheets = new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().ToList();
            var src = sheets.FirstOrDefault(s => s.SheetNumber == srcNo) ?? throw new ArgumentException($"No sheet numbered {srcNo}.");
            var main = src.GetAllViewports().Select(i => doc.GetElement(i) as Viewport).Where(v => v != null && doc.GetElement(v.ViewId) is ViewPlan)
                .OrderByDescending(v => { var o = v.GetBoxOutline(); return (o.MaximumPoint.X - o.MinimumPoint.X) * (o.MaximumPoint.Y - o.MinimumPoint.Y); })
                .FirstOrDefault() ?? throw new ArgumentException($"Sheet {srcNo} has no plan on it.");
            var srcView = (ViewPlan)doc.GetElement(main.ViewId);
            var tb = new FilteredElementCollector(doc, src.Id).OfCategory(BuiltInCategory.OST_TitleBlocks).FirstElement()
                ?? throw new ArgumentException($"Sheet {srcNo} has no title block.");
            var centre = main.GetBoxCenter();
            string viewType = src.LookupParameter("View Type")?.AsString();
            string srcLevel = srcView.GenLevel?.Name ?? "";
            string prefix = srcLevel.Length > 0 && srcView.Name.EndsWith(srcLevel) ? srcView.Name.Substring(0, srcView.Name.Length - srcLevel.Length) : "";
            var items = (a["levels"] as JsonArray)?.OfType<JsonObject>().ToList() ?? throw new ArgumentException("levels is needed.");
            bool dry = Bool(a, "dry_run") == true;
            var placedViews = new HashSet<ElementId>(sheets.SelectMany(s => s.GetAllPlacedViews()));
            var made = new List<object>(); var failed = new List<object>();
            var pre = Tx.Preprocessor(out var notes, out var blocking);
            using (var t = new Transaction(doc, $"MCP: {items.Count} level sheets like {srcNo}"))
            {
                var fo = t.GetFailureHandlingOptions();
                fo.SetFailuresPreprocessor(pre); fo.SetClearAfterRollback(true); fo.SetForcedModalHandling(false);
                t.SetFailureHandlingOptions(fo);
                t.Start();
                foreach (var it in items)
                {
                    try
                    {
                        var level = FindLevel(doc, Str(it, "level"));
                        string number = Str(it, "number") ?? throw new ArgumentException("number is needed.");
                        if (sheets.Any(s => s.SheetNumber == number)) throw new ArgumentException($"Sheet {number} already exists.");
                        string vname = Str(it, "view_name") ?? prefix + level.Name;
                        var view = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                            .FirstOrDefault(v => !v.IsTemplate && v.Name == vname && v.GenLevel?.Id == level.Id && !placedViews.Contains(v.Id));
                        bool reused = view != null;
                        if (view == null)
                        {
                            view = ViewPlan.Create(doc, srcView.GetTypeId(), level.Id);
                            var names = new HashSet<string>(new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Select(v => v.Name));
                            string unique = vname; int n = 2;
                            while (names.Contains(unique)) unique = $"{vname} ({n++})";
                            view.Name = unique;
                        }
                        if (srcView.ViewTemplateId != ElementId.InvalidElementId) view.ViewTemplateId = srcView.ViewTemplateId;
                        else view.Scale = srcView.Scale;
                        var ph = view.get_Parameter(BuiltInParameter.VIEW_PHASE);
                        if (ph != null && !ph.IsReadOnly) ph.Set(srcView.get_Parameter(BuiltInParameter.VIEW_PHASE).AsElementId());
                        view.CropBoxActive = srcView.CropBoxActive;
                        view.CropBox = srcView.CropBox;
                        var vis = view.get_Parameter(BuiltInParameter.VIEWER_CROP_REGION_VISIBLE);
                        if (vis != null && !vis.IsReadOnly) vis.Set(srcView.CropBoxVisible ? 1 : 0);
                        var sheet = ViewSheet.Create(doc, tb.GetTypeId());
                        sheet.SheetNumber = number;
                        sheet.Name = Str(it, "name") ?? level.Name;
                        if (viewType != null) sheet.LookupParameter("View Type")?.Set(viewType);
                        var vp = Viewport.Create(doc, sheet.Id, view.Id, centre);
                        if (vp.GetTypeId() != main.GetTypeId()) vp.ChangeTypeId(main.GetTypeId());
                        doc.Regenerate();
                        vp.SetBoxCenter(centre);
                        sheets.Add(sheet); placedViews.Add(view.Id);
                        made.Add(new { sheet = number, name = sheet.Name, sheet_id = sheet.Id.Value, view = view.Name, view_id = view.Id.Value, reusedView = reused });
                    }
                    catch (Exception ex) { failed.Add(new { item = it.ToJsonString(), problem = McpServer.Unwrap(ex).Message }); }
                }
                if (dry) t.RollBack();
                else if (t.Commit() != TransactionStatus.Committed)
                    throw new InvalidOperationException("Revit refused the change, so nothing was changed. " + string.Join(" ", blocking()));
            }
            return new
            {
                source = new { sheet = srcNo, view = srcView.Name, viewType, template = doc.GetElement(srcView.ViewTemplateId)?.Name },
                made, failed, revit = notes().Concat(blocking()).Distinct().Take(15).ToList(),
                undo = dry ? "Dry run: done and undone, nothing changed." : "One undo step in Revit.",
                next = "sheet_layout source_sheet with target_sheets copies legends and keys the source sheet has.",
            };
        }

        private static (double? w, double? h) SymbolSize(FamilySymbol s) =>
            (SizeParam(s, WidthParams, "Width") is Parameter pw ? R(pw.AsDouble()) : (double?)null,
             SizeParam(s, HeightParams, "Height") is Parameter ph ? R(ph.AsDouble()) : (double?)null);

        private static (double? w, double? h) InsertSize(Document doc, FamilyInstance fi)
        {
            // 1.61.16: an instance can expose a hidden width/height parameter that reads 0 (the S2R Concept Window does): a
            // zero size is no size, so fall through to the type. Stacking took 0 and made "0x1800" types.
            double? Sized(Parameter p) => p != null && p.HasValue && p.AsDouble() > 1e-6 ? R(p.AsDouble()) : (double?)null;
            var w = Sized(SizeParam(fi, WidthParams, "Width")) ?? Sized(SizeParam(fi.Symbol, WidthParams, "Width"));
            var h = Sized(SizeParam(fi, HeightParams, "Height")) ?? Sized(SizeParam(fi.Symbol, HeightParams, "Height"));
            return (w, h);
        }

        /// <summary>A type of this family with this width and height: an existing one, or a copy of the base type named in the family's own pattern.</summary>
        private static FamilySymbol SizedSymbol(Document doc, FamilySymbol baseSym, double wMm, double hMm, InsertCtx ctx = null)
        {
            wMm = Math.Round(wMm); hMm = Math.Round(hMm);
            var family = baseSym.Family;
            foreach (var sid in family.GetFamilySymbolIds())
            {
                if (!(doc.GetElement(sid) is FamilySymbol s)) continue;
                var (sw, sh) = SymbolSize(s);
                if (sw != null && sh != null && Math.Abs(sw.Value - wMm) < 1 && Math.Abs(sh.Value - hMm) < 1) return s;
            }
            bool perInstance = SizeParam(baseSym, WidthParams, "Width") == null && SizeParam(baseSym, HeightParams, "Height") == null;
            if (perInstance) return baseSym; // sized per instance
            if (ctx != null && ctx.Mode != TypeFallback.Make) return FallbackSymbol(doc, baseSym, wMm, hMm, ctx);
            var m = Regex.Match(baseSym.Name, @"^(.*?)\s*\d+\s*x\s*\d+\s*$");
            string name = (m.Success ? m.Groups[1].Value.Trim() + " " : "") + $"{wMm:0}x{hMm:0}";
            var names = new HashSet<string>(family.GetFamilySymbolIds().Select(i => doc.GetElement(i).Name));
            string unique = name; int n = 2;
            while (names.Contains(unique)) unique = $"{name} ({n++})";
            var copy = (FamilySymbol)baseSym.Duplicate(unique);
            if (ctx != null) ctx.MadeType = $"{baseSym.FamilyName}: {unique}";
            SizeParam(copy, WidthParams, "Width")?.Set(wMm / MmPerFoot);
            SizeParam(copy, HeightParams, "Height")?.Set(hMm / MmPerFoot);
            return copy;
        }

        private static void SetInstanceSize(FamilyInstance fi, double? w, double? h)
        {
            if (w != null && SizeParam(fi, WidthParams, "Width") is Parameter pw) pw.Set(w.Value / MmPerFoot);
            if (h != null && SizeParam(fi, HeightParams, "Height") is Parameter ph) ph.Set(h.Value / MmPerFoot);
        }

        private static void SetSill(FamilyInstance fi, double sillMm)
        {
            var p = fi.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM);
            if (p != null && !p.IsReadOnly) p.Set(sillMm / MmPerFoot);
        }

        private static Wall NearestWall(Document doc, Level level, XYZ p, double maxFeet)
        {
            Wall best = null; double bestD = maxFeet;
            foreach (var w in new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>())
            {
                if (w.get_Parameter(BuiltInParameter.WALL_BASE_CONSTRAINT)?.AsElementId() != level.Id) continue;
                if (!(w.Location is LocationCurve lc)) continue;
                var c = lc.Curve;
                double d = DistToSeg(p, Flat(c.GetEndPoint(0)), Flat(c.GetEndPoint(1)));
                if (d < bestD) { bestD = d; best = w; }
            }
            return best;
        }

        // ================================================================ walls

        private static object CreateWall(Document doc, JsonObject it)
        {
            var line = Numbers(it, "line");
            if (line.Count != 4) throw new ArgumentException("line is [x1, y1, x2, y2] in mm.");
            var level = FindLevel(doc, Str(it, "level"));
            var p = new XYZ(line[0] / MmPerFoot, line[1] / MmPerFoot, level.Elevation);
            var q = new XYZ(line[2] / MmPerFoot, line[3] / MmPerFoot, level.Elevation);
            if (p.DistanceTo(q) < 50 / MmPerFoot) throw new ArgumentException("A wall must be at least 50 mm long.");
            WallType wt = Str(it, "type_name") is string tn ? TypeByName<WallType>(doc, BuiltInCategory.OST_Walls, tn)
                : WallTypeOf(doc, Dbl(it, "thickness_mm") ?? throw new ArgumentException("Give thickness_mm or type_name."));

            double height = (Dbl(it, "height_mm") ?? 3000) / MmPerFoot;
            var wall = Wall.Create(doc, Line.CreateBound(p, q), wt.Id, level.Id, height, (Dbl(it, "base_offset_mm") ?? 0) / MmPerFoot, false, false);
            if (Str(it, "top_level") is string tl) wall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE).Set(FindLevel(doc, tl).Id);
            else if (Dbl(it, "height_mm") == null)
            {
                var next = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().Where(l => l.Elevation > level.Elevation + 0.01).OrderBy(l => l.Elevation).FirstOrDefault();
                if (next != null) wall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE).Set(next.Id);
            }
            if (Dbl(it, "top_offset_mm") is double to) wall.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET).Set(to / MmPerFoot);
            if (Bool(it, "joins") == false) { WallUtils.DisallowWallJoinAtEnd(wall, 0); WallUtils.DisallowWallJoinAtEnd(wall, 1); }
            Finish(doc, wall, it, null, null);
            return new { id = wall.Id.Value, type = wt.Name, thicknessMm = R(wall.Width) };
        }

        // ================================================================ single-line walls (1.61.0)

        private sealed class SlPiece
        {
            public XYZ P, Q; public string Layer;
            public XYZ D => (Q - P).Normalize();
            public XYZ N => new XYZ(-D.Y, D.X, 0);   // left of P->Q
            public double Len => P.DistanceTo(Q);
            public XYZ Mid => (P + Q) / 2;
        }

        private static object SingleLineWalls(UIApplication app, JsonObject a)
        {
            var doc = Writable(app);
            var level = FindLevel(doc, Str(a, "level") ?? throw new ArgumentException("level is needed."));
            var imp = FindImport(doc, a);
            var layers = (a["layers"] as JsonArray)?.Select(n => n?.ToString()).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
            if (layers == null || layers.Count == 0) layers = new List<string> { "BUILDING", "PARTITION", "WALL" };
            double t = (Dbl(a, "thickness_mm") ?? 200) / MmPerFoot;
            double minLen = (Dbl(a, "min_length_mm") ?? 250) / MmPerFoot;
            double cover = (Dbl(a, "cover_mm") ?? 60) / MmPerFoot;
            double topOff = (Dbl(a, "top_offset_mm") ?? 0) / MmPerFoot;
            var box = Numbers(a, "box");
            bool dry = Bool(a, "dry_run") == true;
            double mm = 1 / MmPerFoot;

            var raw = new List<(string, XYZ, XYZ, string)>();
            CollectCad(doc, imp.get_Geometry(new Options { ComputeReferences = false, IncludeNonVisibleObjects = false }), raw, 0);
            bool IsWall(string l) => l != null && layers.Any(k => l.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0);
            var lines = raw.Select(s => (layer: s.Item1, p: Flat(s.Item2), q: Flat(s.Item3), kind: s.Item4)).Where(s => s.p.DistanceTo(s.q) > 2 * mm).ToList();
            var wallLines = lines.Where(s => IsWall(s.layer) && (s.kind == "line" || s.kind == "polyline")).ToList();
            if (box.Count == 4) wallLines = wallLines.Where(s => InBox(s.p, box) || InBox(s.q, box) || InBox((s.p + s.q) / 2, box)).ToList();

            // Walls standing on this floor (any base level), as centre segments with half widths.
            double zMid = level.Elevation + 1000 * mm;
            var walls = new List<(XYZ a, XYZ b, double half, long id)>();
            foreach (var w in new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>())
            {
                var bb = w.get_BoundingBox(null);
                if (bb == null || bb.Min.Z > zMid || bb.Max.Z < zMid || !(w.Location is LocationCurve lc)) continue;
                var c = lc.Curve; double half = w.Width / 2;
                var tp = c is Line ? new List<XYZ> { c.GetEndPoint(0), c.GetEndPoint(1) } : c.Tessellate().ToList();
                for (int i = 0; i + 1 < tp.Count; i++) walls.Add((Flat(tp[i]), Flat(tp[i + 1]), half, w.Id.Value));
            }
            bool Covered(XYZ p) => walls.Any(w => DistToSeg(p, w.a, w.b) <= w.half + cover);

            // 1. The parts of wall lines no wall covers.
            double step = 100 * mm;
            var pieces = new List<SlPiece>();
            foreach (var s in wallLines)
            {
                double len = s.p.DistanceTo(s.q); var d = (s.q - s.p) / len;
                int n = Math.Max(2, (int)Math.Ceiling(len / step) + 1);
                double U(int i) => len * i / (n - 1);
                int start = -1;
                for (int i = 0; i < n; i++)
                {
                    bool cov = Covered(s.p + d * U(i));
                    if (!cov && start < 0) start = i;
                    if (start >= 0 && (cov || i == n - 1))
                    {
                        double u0 = start == 0 ? 0 : U(start - 1), u1 = cov ? U(i) : len;   // run into the wall it meets
                        if (u1 - u0 >= minLen) pieces.Add(new SlPiece { P = s.p + d * u0, Q = s.p + d * u1, Layer = s.layer });
                        start = -1;
                    }
                }
            }

            bool Parallel(SlPiece x, SlPiece y) => Math.Abs(x.D.CrossProduct(y.D).Z) < Math.Sin(2 * Math.PI / 180);
            double Off(SlPiece x, XYZ p) => (p - x.P).DotProduct(x.N);
            double Along(SlPiece x, XYZ p) => (p - x.P).DotProduct(x.D);

            // 2. Join collinear pieces that touch; drop duplicates (the same line drawn twice).
            bool merged = true;
            while (merged)
            {
                merged = false;
                for (int i = 0; i < pieces.Count && !merged; i++)
                    for (int j = i + 1; j < pieces.Count && !merged; j++)
                    {
                        var x = pieces[i]; var y = pieces[j];
                        if (!Parallel(x, y) || Math.Abs(Off(x, y.P)) > 15 * mm || Math.Abs(Off(x, y.Q)) > 15 * mm) continue;
                        double a0 = Along(x, y.P), a1 = Along(x, y.Q), lo = Math.Min(a0, a1), hi = Math.Max(a0, a1);
                        if (hi < -20 * mm || lo > x.Len + 20 * mm) continue;
                        double nlo = Math.Min(0, lo), nhi = Math.Max(x.Len, hi);
                        pieces[i] = new SlPiece { P = x.P + x.D * nlo, Q = x.P + x.D * nhi, Layer = x.Layer };
                        pieces.RemoveAt(j); merged = true;
                    }
            }

            // 3. Next to a built wall (a face the model has elsewhere): a misfit, not a missing wall. Report it.
            var misfits = new List<object>();
            pieces = pieces.Where(pc =>
            {
                foreach (var w in walls)
                {
                    var wd = w.b - w.a; double wl = wd.GetLength(); if (wl < 1e-6) continue; wd /= wl;
                    if (Math.Abs(wd.CrossProduct(pc.D).Z) > Math.Sin(2 * Math.PI / 180)) continue;
                    double off = Math.Abs((pc.Mid - w.a).DotProduct(new XYZ(-wd.Y, wd.X, 0)));
                    double along = (pc.Mid - w.a).DotProduct(wd);
                    if (off <= w.half + 450 * mm && along > 0 && along < wl)
                    {
                        misfits.Add(new { line = new[] { R(pc.P.X), R(pc.P.Y), R(pc.Q.X), R(pc.Q.Y) }, nextToWall = w.id, faceGapMm = Math.Round((off - w.half) * MmPerFoot) });
                        return false;
                    }
                }
                return true;
            }).ToList();

            // 4. Pairs of parallel lines 50-450 apart: one wall at the measured thickness.
            var plan = new List<(XYZ p, XYZ q, double thick, string kind, string side, object why)>();
            var used = new HashSet<SlPiece>();
            foreach (var x in pieces.OrderByDescending(p => p.Len).ToList())
            {
                if (used.Contains(x)) continue;
                foreach (var y in pieces.OrderByDescending(p => p.Len))
                {
                    if (y == x || used.Contains(y) || !Parallel(x, y)) continue;
                    double o0 = Off(x, y.P), o1 = Off(x, y.Q), sep = (o0 + o1) / 2;
                    if (Math.Abs(sep) < 50 * mm || Math.Abs(sep) > 450 * mm || Math.Abs(o0 - o1) > 15 * mm) continue;
                    double a0 = Along(x, y.P), a1 = Along(x, y.Q);
                    double lo = Math.Max(0, Math.Min(a0, a1)), hi = Math.Min(x.Len, Math.Max(a0, a1));
                    if (hi - lo < minLen || hi - lo < 0.5 * Math.Min(x.Len, y.Len)) continue;
                    var c0 = x.P + x.D * lo + x.N * (sep / 2); var c1 = x.P + x.D * hi + x.N * (sep / 2);
                    plan.Add((c0, c1, Math.Abs(sep), "pair", "centre", new { measuredMm = Math.Round(Math.Abs(sep) * MmPerFoot) }));
                    used.Add(x); used.Add(y);
                    // What is left of either line beyond the overlap stays a single line.
                    void Tail(SlPiece z)
                    {
                        double b0 = Along(x, z.P), b1 = Along(x, z.Q); bool fwd = b1 > b0;
                        double zl = Math.Min(b0, b1), zh = Math.Max(b0, b1);
                        if (lo - zl >= minLen) pieces.Add(new SlPiece { P = x.P + x.D * zl + x.N * Off(x, z.P), Q = x.P + x.D * lo + x.N * Off(x, z.P), Layer = z.Layer });
                        if (zh - hi >= minLen) pieces.Add(new SlPiece { P = x.P + x.D * hi + x.N * Off(x, z.P), Q = x.P + x.D * zh + x.N * Off(x, z.P), Layer = z.Layer });
                    }
                    Tail(x); Tail(y);
                    break;
                }
            }

            // 5. Single lines: face on the line, body on the side with less linework (the side the surveyor could not reach).
            var overrides = (a["overrides"] as JsonArray)?.OfType<JsonObject>().ToList() ?? new List<JsonObject>();
            string Override(XYZ p, XYZ q)
            {
                foreach (var o in overrides)
                    if (Dbl(o, "x") is double ox && Dbl(o, "y") is double oy && DistToSeg(new XYZ(ox, oy, 0) * mm, p, q) <= 400 * mm) return Str(o, "side");
                return null;
            }
            var allSegs = lines.Where(s => s.p.DistanceTo(s.q) > 20 * mm).ToList();
            double Score(SlPiece pc, int side)
            {
                double sc = 0;
                foreach (double f in new[] { 0.15, 0.35, 0.5, 0.65, 0.85 })
                {
                    var b = pc.P + pc.D * (pc.Len * f);
                    foreach (double off in new[] { 200, 450, 750 })
                    {
                        var p = b + pc.N * (side * off * mm);
                        sc += allSegs.Count(s => DistToSeg(p, s.p, s.q) < 150 * mm);
                    }
                    var body = b + pc.N * (side * t / 2);
                    // The wall's body would cross other wall linework, or an existing wall: strongly against.
                    if (wallLines.Any(s => DistToSeg(body, s.p, s.q) < t / 2 - 15 * mm)) sc += 20;
                    if (Covered(body)) sc += 20;
                }
                return sc;
            }
            foreach (var pc in pieces.Where(p => !used.Contains(p)).OrderByDescending(p => p.Len))
            {
                string ov = Override(pc.P, pc.Q);
                if (ov == "skip") { plan.Add((pc.P, pc.Q, 0, "skipped", "skip", new { by = "overrides" })); continue; }
                double l = Score(pc, 1), r = Score(pc, -1);
                int side = ov == "left" ? 1 : ov == "right" ? -1 : ov == "centre" ? 0 : (l <= r ? 1 : -1);
                var shift = pc.N * (side * t / 2);
                var p0 = pc.P; var p1 = pc.Q;
                // Close corners: an end meeting another wall line that turns away from the body is run on by half the thickness.
                if (side != 0)
                    foreach (int end in new[] { 0, 1 })
                    {
                        var e = end == 0 ? pc.P : pc.Q; var outward = end == 0 ? -pc.D : pc.D;
                        foreach (var s in wallLines)
                        {
                            XYZ far = s.p.DistanceTo(e) < 50 * mm ? s.q : s.q.DistanceTo(e) < 50 * mm ? s.p : null;
                            if (far == null) continue;
                            var away = (far - e); if (away.GetLength() < minLen) continue; away = away.Normalize();
                            if (Math.Abs(away.DotProduct(pc.D)) > 0.2) continue;
                            if (away.DotProduct(pc.N * side) < 0) { if (end == 0) p0 = p0 + outward * (t / 2); else p1 = p1 + outward * (t / 2); }
                            break;
                        }
                    }
                plan.Add((p0 + shift, p1 + shift, t, "single", side == 0 ? "centre" : side > 0 ? "left" : "right",
                    new { faceLine = new[] { R(pc.P.X), R(pc.P.Y), R(pc.Q.X), R(pc.Q.Y) }, layer = pc.Layer, linework = new { left = l, right = r }, by = ov != null ? "overrides" : "linework" }));
            }

            var build = plan.Where(p => p.kind != "skipped").ToList();
            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).ToList();
            var next = levels.FirstOrDefault(l => l.Elevation > level.Elevation + 0.01);
            var made = new List<object>(); var failed = new List<object>();
            List<string> notes = new List<string>();
            if (!dry && build.Count > 0)
            try
            {
                notes = Tx.Run(doc, $"MCP: {build.Count} survey wall{(build.Count == 1 ? "" : "s")} from single lines", () =>
                {
                    foreach (var b in build)
                    {
                        try
                        {
                            var wt = WallTypeOf(doc, b.thick * MmPerFoot);
                            var ln = Line.CreateBound(new XYZ(b.p.X, b.p.Y, level.Elevation), new XYZ(b.q.X, b.q.Y, level.Elevation));
                            var wall = Wall.Create(doc, ln, wt.Id, level.Id, 3000 * mm, 0, false, false);
                            wall.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM)?.Set(0);
                            if (next != null) { wall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE).Set(next.Id); wall.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET).Set(topOff); }
                            string fallback = b.kind == "pair"
                                ? "Survey double line: thickness measured. MCP single_line_walls"
                                : $"Survey single line: face on line, thickness UNVERIFIED ({Math.Round(b.thick * MmPerFoot)} assumed). MCP single_line_walls";
                            Finish(doc, wall, a, fallback, null);
                            made.Add(new { id = wall.Id.Value, b.kind, b.side, thicknessMm = Math.Round(b.thick * MmPerFoot), line = new[] { R(b.p.X), R(b.p.Y), R(b.q.X), R(b.q.Y) }, b.why });
                        }
                        catch (Exception ex) { failed.Add(new { line = new[] { R(b.p.X), R(b.p.Y), R(b.q.X), R(b.q.Y) }, problem = McpServer.Unwrap(ex).Message }); }
                    }
                    if (made.Count == 0) throw new NothingDoneException();
                });
            }
            catch (NothingDoneException) { }
            return new
            {
                level = level.Name, import_id = imp.Id.Value, layers, dryRun = dry,
                built = made.Count, pairs = build.Count(b => b.kind == "pair"), singles = build.Count(b => b.kind == "single"),
                walls = dry ? build.Select(b => (object)new { b.kind, b.side, thicknessMm = Math.Round(b.thick * MmPerFoot), line = new[] { R(b.p.X), R(b.p.Y), R(b.q.X), R(b.q.Y) }, b.why }).ToList() : made,
                skipped = plan.Where(p => p.kind == "skipped").Select(p => new[] { R(p.p.X), R(p.p.Y), R(p.q.X), R(p.q.Y) }).ToList(),
                misfits, failed, revit = notes,
                next = misfits.Count > 0 ? "misfits: a wall line runs beside a built wall at another face: refit that wall (dwg_wall_fit / set_wall_line), it is not a missing wall." : null,
                undo = dry ? "Dry run: nothing built." : "One undo step in Revit.",
            };
        }

        // ================================================================ copy to levels (1.61.0)

        private static object CopyToLevels(UIApplication app, JsonObject a)
        {
            var doc = Writable(app);
            var from = FindLevel(doc, Str(a, "from_level"));
            var targets = (a["to_levels"] as JsonArray)?.Select(n => FindLevel(doc, n?.ToString())).ToList() ?? throw new ArgumentException("to_levels is needed.");
            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).ToList();
            int Idx(ElementId id) => levels.FindIndex(l => l.Id == id);
            var exclude = Numbers(a, "exclude_ids").Select(d => (long)d).ToHashSet();
            var box = Numbers(a, "box");
            List<ElementId> ids;
            if (Numbers(a, "ids") is var given && given.Count > 0) ids = given.Select(d => new ElementId((long)d)).ToList();
            else
            {
                var cats = new List<BuiltInCategory> { BuiltInCategory.OST_Walls, BuiltInCategory.OST_Floors, BuiltInCategory.OST_Ceilings, BuiltInCategory.OST_Stairs,
                    BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows, BuiltInCategory.OST_Columns, BuiltInCategory.OST_FloorOpening, BuiltInCategory.OST_SWallRectOpening };
                double z0 = from.Elevation, z1 = levels.FirstOrDefault(l => l.Elevation > from.Elevation + 0.01)?.Elevation ?? from.Elevation + 10;
                ids = new FilteredElementCollector(doc).WherePasses(new ElementMulticategoryFilter(cats)).WhereElementIsNotElementType()
                    .Where(e => !(e is ElementType) && e.ViewSpecific == false)
                    .Where(e =>
                    {
                        if (e is FamilyInstance fi && fi.Host is Wall) return false;   // hosted inserts come with their wall
                        var bb = e.get_BoundingBox(null); if (bb == null) return false;
                        double zc = (bb.Min.Z + Math.Min(bb.Max.Z, z1)) / 2;
                        if (e.LevelId != from.Id && (e.LevelId == ElementId.InvalidElementId ? (bb.Min.Z < z0 - 0.1 || bb.Min.Z > z1 - 0.1) : true)) return false;
                        if (box.Count == 4) { var c = (bb.Min + bb.Max) / 2; return InBox(c, box); }
                        return true;
                    }).Select(e => e.Id).ToList();
                // Hosted doors and windows of the chosen walls.
                var walls = ids.Select(i => doc.GetElement(i)).OfType<Wall>().ToList();
                foreach (var w in walls) ids.AddRange(Hosted(doc, w).Where(h => h is FamilyInstance).Select(h => h.Id));
            }
            ids = ids.Where(i => !exclude.Contains(i.Value) && doc.GetElement(i) != null).Distinct().ToList();
            if (ids.Count == 0) throw new ArgumentException("Nothing to copy.");
            var result = new List<object>(); var problems = new List<string>();
            // 1.61.9: wall openings that double a door's or window's own cut are not copied (Revit then refuses the copy: "not cutting anything").
            ids = ids.Where(i => !(doc.GetElement(i) is Opening op && op.Host is Wall)).ToList();
            var pre = new CopyQuiet();
            var notes = pre.Notes;
            using (var t = new Transaction(doc, $"MCP: copy {ids.Count} elements of {from.Name} to {targets.Count} level{(targets.Count == 1 ? "" : "s")}"))
            {
                var fo = t.GetFailureHandlingOptions(); fo.SetFailuresPreprocessor(pre); fo.SetClearAfterRollback(true); fo.SetForcedModalHandling(false); t.SetFailureHandlingOptions(fo);
                t.Start();
                int replaced = 0;
                if (Bool(a, "replace_previous") == true)
                {
                    // An earlier run of the same copy (same Comments) is removed first, so a copy can be redone.
                    string tag = Str(a, "comments") ?? $"STACKED from {from.Name}: UNVERIFIED";
                    var old = new FilteredElementCollector(doc).WhereElementIsNotElementType()
                        .Where(e => e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() == tag).Select(e => e.Id).ToList();
                    if (old.Count > 0) replaced = doc.Delete(old).Count;
                    doc.Regenerate();
                    var lost = ids.Where(i => doc.GetElement(i) == null).Select(i => i.Value).ToList();
                    if (lost.Count > 0) result.Add(new { goneWithPreviousCopies = lost });
                    ids = ids.Where(i => doc.GetElement(i) != null).ToList();
                }
                result.Add(new { replacedPrevious = replaced });
                foreach (var to in targets)
                {
                    double dz = to.Elevation - from.Elevation;
                    int shift = Idx(to.Id) - Idx(from.Id);
                    Level Map(ElementId lid) { int i = Idx(lid); if (i < 0) return null; int j = Math.Max(0, Math.Min(levels.Count - 1, i + shift)); return levels[j]; }
                    // Copied in place, then each copy is re-based: a copy moved up or down first would be a wall whose top is under its base.
                    // ... and away from the originals while that happens (a copy on top of its original joins it and spoils the original's inserts).
                    var away = new XYZ(1000000 / MmPerFoot, 0, 0);
                    var copies = ElementTransformUtils.CopyElements(doc, ids, away);
                    pre.Copies.UnionWith(copies.Select(c => c.Value));
                    int n = 0;
                    string note = Str(a, "comments") ?? $"STACKED from {from.Name}: UNVERIFIED";
                    foreach (var cid in copies)
                    {
                        var e = doc.GetElement(cid); if (e == null) continue;
                        try
                        {
                            switch (e)
                            {
                                case Wall w:
                                {
                                    var bp = w.get_Parameter(BuiltInParameter.WALL_BASE_CONSTRAINT); var bo = w.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET);
                                    var tp = w.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE);
                                    var nb = Map(bp.AsElementId()) ?? to;
                                    var top = tp.AsElementId(); var nt = top != ElementId.InvalidElementId ? Map(top) : null;
                                    if (nt != null && nt.Elevation <= nb.Elevation) nt = null;
                                    // Going up: raise the top first; going down: lower the base first. Offsets stay.
                                    if (shift > 0) { if (nt != null) tp.Set(nt.Id); bp.Set(nb.Id); }
                                    else { bp.Set(nb.Id); if (nt != null) tp.Set(nt.Id); }
                                    break;
                                }
                                case Floor f:
                                {
                                    var lp = f.get_Parameter(BuiltInParameter.LEVEL_PARAM);
                                    lp.Set((Map(lp.AsElementId()) ?? to).Id);
                                    break;
                                }
                                case Ceiling c:
                                {
                                    var lp = c.get_Parameter(BuiltInParameter.LEVEL_PARAM);
                                    lp.Set((Map(lp.AsElementId()) ?? to).Id);
                                    break;
                                }
                                case Autodesk.Revit.DB.Architecture.Stairs s:
                                {
                                    var bl = s.get_Parameter(BuiltInParameter.STAIRS_BASE_LEVEL_PARAM); var tl = s.get_Parameter(BuiltInParameter.STAIRS_TOP_LEVEL_PARAM);
                                    var nbl = Map(bl.AsElementId()); var ntl = Map(tl.AsElementId());
                                    if (shift > 0) { if (ntl != null) tl.Set(ntl.Id); if (nbl != null) bl.Set(nbl.Id); }
                                    else { if (nbl != null) bl.Set(nbl.Id); if (ntl != null) tl.Set(ntl.Id); }
                                    break;
                                }
                                case FamilyInstance fi when fi.Host != null:
                                {
                                    // A door or window keeps its own level: re-basing its wall leaves it behind ("not cutting anything").
                                    // Its level goes with the wall; failing that, its sill is raised by the drop between the levels.
                                    var lp = fi.get_Parameter(BuiltInParameter.FAMILY_LEVEL_PARAM) ?? fi.get_Parameter(BuiltInParameter.SCHEDULE_LEVEL_PARAM);
                                    var nl = lp != null ? Map(lp.AsElementId()) : null;
                                    bool done = false;
                                    if (lp != null && !lp.IsReadOnly && nl != null) { try { done = lp.Set(nl.Id); } catch { done = false; } }
                                    if (!done)
                                    {
                                        var sp = fi.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM) ?? fi.get_Parameter(BuiltInParameter.INSTANCE_ELEVATION_PARAM);
                                        if (sp != null && !sp.IsReadOnly) sp.Set(sp.AsDouble() + dz);
                                    }
                                    break;
                                }
                                case Opening _:
                                    break;   // follows its floor
                                default:
                                    ElementTransformUtils.MoveElement(doc, e.Id, new XYZ(0, 0, dz));
                                    break;
                            }
                            e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(note);
                            n++;
                        }
                        catch (Exception ex) { problems.Add($"{cid.Value}: {McpServer.Unwrap(ex).Message}"); }
                    }
                    doc.Regenerate();
                    var back = copies.Where(c => doc.GetElement(c) is Element ce && !(ce is FamilyInstance cfi && cfi.Host != null) && !(ce is Opening)).ToList();
                    if (back.Count > 0) ElementTransformUtils.MoveElements(doc, back, -away);
                    result.Add(new { level = to.Name, copied = copies.Count, rebased = n });
                }
                if (t.Commit() != TransactionStatus.Committed) throw new InvalidOperationException("Revit refused the copy: " + string.Join(" ", pre.Blocking.Take(10)));
            }
            return new
            {
                from = from.Name, elements = ids.Count, levels = result, problems = problems.Take(30).ToList(),
                droppedCopies = pre.Deleted.Distinct().ToList(), droppedWhy = pre.DeletedWhy.Distinct().Take(10).ToList(),
                revit = notes.Distinct().Take(25).ToList(), undo = "One undo step in Revit.",
            };
        }

        /// <summary>1.61.9: a copied door or window Revit cannot cut (it doubled an S2R opening, or a duplicate) is dropped from the copy, not the whole copy refused.</summary>
        private sealed class CopyQuiet : IFailuresPreprocessor
        {
            public readonly HashSet<long> Copies = new HashSet<long>();
            public readonly List<string> Notes = new List<string>(), Blocking = new List<string>(), DeletedWhy = new List<string>();
            public readonly List<long> Deleted = new List<long>();
            public FailureProcessingResult PreprocessFailures(FailuresAccessor fa)
            {
                bool resolved = false, block = false;
                foreach (var m in fa.GetFailureMessages())
                {
                    string text = m.GetDescriptionText();
                    var ids = m.GetFailingElementIds().Select(i => i.Value).ToList();
                    if (m.GetSeverity() == FailureSeverity.Warning) { Notes.Add("Warning dismissed: " + text); fa.DeleteWarning(m); continue; }
                    if (m.HasResolutions() && m.HasResolutionOfType(FailureResolutionType.DetachElements))
                    { m.SetCurrentResolutionType(FailureResolutionType.DetachElements); fa.ResolveFailure(m); resolved = true; Notes.Add("Unjoined: " + text); continue; }
                    var copiesHit = ids.Where(Copies.Contains).ToList();
                    if (copiesHit.Count > 0 && m.HasResolutions() && m.HasResolutionOfType(FailureResolutionType.DeleteElements))
                    { m.SetCurrentResolutionType(FailureResolutionType.DeleteElements); fa.ResolveFailure(m); resolved = true; Deleted.AddRange(copiesHit); DeletedWhy.Add(text); continue; }
                    Blocking.Add($"\"{text}\" ({string.Join(", ", ids.Take(6))})"); block = true;
                }
                if (block) return FailureProcessingResult.ProceedWithRollBack;
                return resolved ? FailureProcessingResult.ProceedWithCommit : FailureProcessingResult.Continue;
            }
        }

        // ================================================================ stairs (1.61.0)

        private sealed class StairQuiet : IFailuresPreprocessor
        {
            public readonly List<string> Notes = new List<string>();
            public FailureProcessingResult PreprocessFailures(FailuresAccessor fa)
            {
                foreach (var m in fa.GetFailureMessages())
                {
                    Notes.Add((m.GetSeverity() == FailureSeverity.Warning ? "Warning dismissed: " : "Error: ") + m.GetDescriptionText());
                    if (m.GetSeverity() == FailureSeverity.Warning) fa.DeleteWarning(m);
                }
                return fa.GetFailureMessages().Any(m => m.GetSeverity() >= FailureSeverity.Error) ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
            }
        }

        private static object CreateStairs(UIApplication app, JsonObject a)
        {
            var doc = Writable(app);
            var baseLevel = FindLevel(doc, Str(a, "base_level"));
            var topLevel = FindLevel(doc, Str(a, "top_level"));
            double baseOff = (Dbl(a, "base_offset_mm") ?? 0) / MmPerFoot, topOff = (Dbl(a, "top_offset_mm") ?? 0) / MmPerFoot;
            var runs = (a["runs"] as JsonArray)?.OfType<JsonObject>().ToList() ?? throw new ArgumentException("runs is needed.");
            if (runs.Count == 0) throw new ArgumentException("runs is empty.");
            var spec = runs.Select(r =>
            {
                var l = Numbers(r, "line"); if (l.Count != 4) throw new ArgumentException("Each run needs line [x1,y1,x2,y2].");
                int n = (int)(Dbl(r, "risers") ?? throw new ArgumentException("Each run needs risers."));
                return (p: new XYZ(l[0], l[1], 0) / MmPerFoot, q: new XYZ(l[2], l[3], 0) / MmPerFoot, w: (Dbl(r, "width_mm") ?? 1000) / MmPerFoot, n);
            }).ToList();
            int total = spec.Sum(s => s.n);
            double height = topLevel.Elevation + topOff - baseLevel.Elevation - baseOff;
            if (height <= 0) throw new ArgumentException("The top is not above the base.");
            double riser = height / total;
            double going = (Dbl(a, "going_mm") is double g ? g / MmPerFoot : spec[0].p.DistanceTo(spec[0].q) / Math.Max(1, spec[0].n - 1));
            var pre = new StairQuiet();
            ElementId sid;
            var made = new List<object>();
            using (var scope = new StairsEditScope(doc, "MCP: stair from the survey"))
            {
                sid = scope.Start(baseLevel.Id, topLevel.Id);
                using (var t = new Transaction(doc, "MCP: stair runs"))
                {
                    var fo = t.GetFailureHandlingOptions(); fo.SetFailuresPreprocessor(pre); t.SetFailureHandlingOptions(fo);
                    t.Start();
                    var st = (Autodesk.Revit.DB.Architecture.Stairs)doc.GetElement(sid);
                    st.get_Parameter(BuiltInParameter.STAIRS_BASE_OFFSET)?.Set(baseOff);
                    st.get_Parameter(BuiltInParameter.STAIRS_TOP_OFFSET)?.Set(topOff);
                    st.DesiredRisersNumber = total;
                    st.ActualTreadDepth = going;
                    doc.Regenerate();
                    double z = 0; Autodesk.Revit.DB.Architecture.StairsRun prev = null;
                    foreach (var s in spec)
                    {
                        var d = (s.q - s.p).Normalize();
                        double len = (s.n - 1) * going;   // n risers = n-1 treads between first and last riser
                        // The path is in model elevation; a run's Base/TopElevation are measured from the stair's base.
                        double za = baseLevel.Elevation + baseOff + z;
                        var line = Line.CreateBound(new XYZ(s.p.X, s.p.Y, za), new XYZ(s.p.X, s.p.Y, za) + d * len);
                        var run = Autodesk.Revit.DB.Architecture.StairsRun.CreateStraightRun(doc, sid, line, Autodesk.Revit.DB.Architecture.StairsRunJustification.Center);
                        run.ActualRunWidth = s.w;
                        doc.Regenerate();
                        if (prev != null) { try { Autodesk.Revit.DB.Architecture.StairsLanding.CreateAutomaticLanding(doc, prev.Id, run.Id); } catch (Exception ex) { made.Add(new { landing = "not made", why = ex.Message }); } }
                        made.Add(new { run = run.Id.Value, risers = run.ActualRisersNumber, baseMm = Math.Round(run.BaseElevation * MmPerFoot), topMm = Math.Round(run.TopElevation * MmPerFoot) });
                        z = run.TopElevation; prev = run;
                    }
                    st.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(Str(a, "comments") ??
                        $"Survey flights (plan). Riser {Math.Round(riser * MmPerFoot)} = storey / {total}: UNVERIFIED. MCP create_stairs");
                    var ph = FindPhase(doc, "Existing", false); var pp = st.get_Parameter(BuiltInParameter.PHASE_CREATED);
                    if (ph != null && pp != null && !pp.IsReadOnly) pp.Set(ph);
                    if (t.Commit() != TransactionStatus.Committed) throw new InvalidOperationException("Revit refused the runs: " + string.Join(" ", pre.Notes));
                }
                scope.Commit(pre);
            }
            var stairs = doc.GetElement(sid) as Autodesk.Revit.DB.Architecture.Stairs;
            return new
            {
                stairs_id = sid.Value, risers = stairs?.ActualRisersNumber, riserMm = stairs == null ? 0 : Math.Round(stairs.ActualRiserHeight * MmPerFoot, 1),
                treadMm = stairs == null ? 0 : Math.Round(stairs.ActualTreadDepth * MmPerFoot), runs = made, revit = pre.Notes.Distinct().Take(15).ToList(),
                undo = "Undo in Revit (stair edit: two steps).",
            };
        }

        // ================================================================ door swings (1.61.0)

        private static void CollectArcs(GeometryElement ge, List<Arc> arcs, int depth)
        {
            if (ge == null || depth > 6) return;
            foreach (var go in ge)
            {
                if (go is GeometryInstance gi) CollectArcs(gi.GetInstanceGeometry(), arcs, depth + 1);
                else if (go is Arc arc && arc.IsBound) arcs.Add(arc);
            }
        }

        private static object DoorSwingFit(UIApplication app, JsonObject a)
        {
            var doc = Writable(app);
            var level = FindLevel(doc, Str(a, "level") ?? throw new ArgumentException("level is needed."));
            var imp = FindImport(doc, a);
            View view = Long(a, "view_id") is long vid ? doc.GetElement(new ElementId(vid)) as View
                : imp.ViewSpecific ? doc.GetElement(imp.OwnerViewId) as View
                : new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().FirstOrDefault(v => !v.IsTemplate && v.GenLevel?.Id == level.Id);
            if (view == null) throw new InvalidOperationException("No plan view of the level: give view_id.");
            bool dry = Bool(a, "dry_run") == true;
            var only = Numbers(a, "ids").Select(d => (long)d).ToHashSet();

            var dwgArcs = new List<Arc>();
            CollectArcs(imp.get_Geometry(new Options { ComputeReferences = false }), dwgArcs, 0);
            var doors = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Doors).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>()
                .Where(d => d.LevelId == level.Id || (d.Host as Wall)?.LevelId == level.Id)
                .Where(d => only.Count == 0 || only.Contains(d.Id.Value)).ToList();

            (XYZ hinge, XYZ swing, int count)? ModelSwing(FamilyInstance d, double w)
            {
                var arcs = new List<Arc>();
                CollectArcs(d.get_Geometry(new Options { View = view }), arcs, 0);
                var big = arcs.Where(x => x.Radius > 0.3 * w).OrderByDescending(x => x.Radius).ToList();
                if (big.Count == 0) return null;
                var m = big[0];
                return (Flat(m.Center), Flat(m.Evaluate(0.5, true)), big.Count(x => x.Radius > 0.8 * m.Radius && x.Center.DistanceTo(m.Center) > 0.2 * w));
            }

            var plan = new List<(FamilyInstance d, bool facing, bool hand, object info)>();
            var report = new List<object>();
            foreach (var d in doors)
            {
                if (!(d.Host is Wall wall) || !(wall.Location is LocationCurve lc) || !(d.Location is LocationPoint lp)) { report.Add(new { id = d.Id.Value, status = "not in a straight wall" }); continue; }
                var c = lc.Curve; var p = Flat(lp.Point);
                var dir = (c is Line ? Flat(c.GetEndPoint(1)) - Flat(c.GetEndPoint(0)) : Flat(c.ComputeDerivatives(c.Project(lp.Point).Parameter, false).BasisX)).Normalize();
                var nrm = new XYZ(-dir.Y, dir.X, 0);
                double w = d.Symbol.get_Parameter(BuiltInParameter.DOOR_WIDTH)?.AsDouble() ?? d.get_Parameter(BuiltInParameter.DOOR_WIDTH)?.AsDouble() ?? 0;
                if (w <= 0) w = SizeParam(d, WidthParams, "Width")?.AsDouble() ?? 900 / MmPerFoot;
                var now = ModelSwing(d, w);
                // Survey arcs at this opening: centre near a jamb on the wall line, radius ~ a leaf.
                var cands = dwgArcs.Select(x => (arc: x, ctr: Flat(x.Center)))
                    .Where(x => x.arc.Radius > 0.35 * w && x.arc.Radius < 1.3 * w)
                    .Where(x => Math.Abs((x.ctr - p).DotProduct(nrm)) < wall.Width / 2 + 200 / MmPerFoot && Math.Abs((x.ctr - p).DotProduct(dir)) < 0.75 * w + 150 / MmPerFoot)
                    .OrderBy(x => Math.Abs(Math.Abs((x.ctr - p).DotProduct(dir)) - x.arc.Radius / 2 - 0) + Math.Abs((x.ctr - p).DotProduct(nrm)))
                    .ToList();
                if (cands.Count == 0) { report.Add(new { id = d.Id.Value, status = "no swing arc in the survey here", widthMm = Math.Round(w * MmPerFoot) }); continue; }
                if (now == null) { report.Add(new { id = d.Id.Value, status = "the door draws no swing in this view" }); continue; }
                var sv = cands[0];
                // A pair of leaves: a second arc hinged on the other jamb, the two radii adding up to the opening (not the next cubicle's door).
                bool surveyDouble = cands.Any(x => x.arc != sv.arc && Math.Sign((x.ctr - p).DotProduct(dir)) != Math.Sign((sv.ctr - p).DotProduct(dir))
                    && Math.Abs((x.ctr - p).DotProduct(dir)) > 0.3 * w && Math.Abs(x.arc.Radius + sv.arc.Radius - w) < 0.25 * w);
                int wantSide = Math.Sign((Flat(sv.arc.Evaluate(0.5, true)) - p).DotProduct(nrm));
                int haveSide = Math.Sign((now.Value.swing - p).DotProduct(nrm));
                int wantHinge = Math.Sign((sv.ctr - p).DotProduct(dir)), haveHinge = Math.Sign((now.Value.hinge - p).DotProduct(dir));
                bool modelDouble = now.Value.count > 0;
                bool flipFacing = wantSide != 0 && haveSide != 0 && wantSide != haveSide;
                bool flipHand = !surveyDouble && !modelDouble && wantHinge != 0 && haveHinge != 0 && wantHinge != haveHinge;
                var info = new
                {
                    id = d.Id.Value, family = d.Symbol.FamilyName, type = d.Symbol.Name, at = new[] { R(p.X), R(p.Y) },
                    survey = new { hinge = new[] { R(sv.ctr.X), R(sv.ctr.Y) }, radiusMm = Math.Round(sv.arc.Radius * MmPerFoot), opensTo = wantSide, isDouble = surveyDouble },
                    model = new { hinge = new[] { R(now.Value.hinge.X), R(now.Value.hinge.Y) }, opensTo = haveSide, isDouble = modelDouble },
                    flipFacing, flipHand,
                    status = flipFacing || flipHand ? "fix" : "matches",
                };
                if (flipFacing || flipHand) plan.Add((d, flipFacing, flipHand, info)); else report.Add(info);
            }

            List<string> notes = new List<string>(); var fixedList = new List<object>(); var removedOpenings = new List<long>();
            if (!dry && plan.Count > 0)
                notes = Tx.Run(doc, $"MCP: {plan.Count} door swing{(plan.Count == 1 ? "" : "s")} to the survey", () =>
                {
                    foreach (var f in plan)
                    {
                        // A wall opening from the floor up across the door doubles the door's own cut: Revit then refuses the flip
                        // ("not cutting anything"). The door is the cut; the opening goes.
                        if (f.d.Host is Wall hw && f.d.Location is LocationPoint dlp)
                        {
                            double dw = f.d.Symbol.get_Parameter(BuiltInParameter.DOOR_WIDTH)?.AsDouble() ?? 900 / MmPerFoot;
                            foreach (var op in Hosted(doc, hw).OfType<Opening>().ToList())
                            {
                                if (!op.IsValidObject || op.BoundaryRect?.Count != 2) continue;
                                var b0 = op.BoundaryRect[0]; var b1 = op.BoundaryRect[1];
                                if (Math.Min(b0.Z, b1.Z) - hw.get_BoundingBox(null).Min.Z > 100 / MmPerFoot) continue;
                                var mid = Flat((b0 + b1) / 2);
                                if (mid.DistanceTo(Flat(dlp.Point)) > dw / 2 + 100 / MmPerFoot) continue;
                                long oid = op.Id.Value;
                                doc.Delete(op.Id); removedOpenings.Add(oid);
                            }
                        }
                        if (!f.d.IsValidObject) { fixedList.Add(new { id = f.info, problem = "door gone" }); continue; }
                        if (f.facing && f.d.CanFlipFacing) f.d.flipFacing();
                        if (f.hand && f.d.CanFlipHand) f.d.flipHand();
                        fixedList.Add(f.info);
                    }
                });
            return new
            {
                level = level.Name, view = view.Name, doors = doors.Count, dryRun = dry,
                fixedCount = dry ? 0 : fixedList.Count, toFix = plan.Select(f => f.info).ToList(), removedDoorOpenings = removedOpenings,
                matches = report.Count(r => r.GetType().GetProperty("status")?.GetValue(r) as string == "matches"),
                other = report.Where(r => r.GetType().GetProperty("status")?.GetValue(r) as string != "matches").ToList(),
                revit = notes, undo = dry ? "Dry run: nothing changed." : "One undo step in Revit.",
            };
        }

        [ThreadStatic] private static string SplitKeep;

        private static long SplitWall(Document doc, Wall wall, double xMm, double yMm, double gapMm)
        {
            if (!(wall.Location is LocationCurve lc) || !(lc.Curve is Line line)) throw new InvalidOperationException("Only a straight wall can be split.");
            var p0 = line.GetEndPoint(0); var p1 = line.GetEndPoint(1);
            var dir = (p1 - p0).Normalize();
            double len = line.Length;
            double t = (new XYZ(xMm / MmPerFoot, yMm / MmPerFoot, p0.Z) - p0).DotProduct(dir);
            double gap = gapMm / MmPerFoot / 2;
            if (t - gap < 50 / MmPerFoot || t + gap > len - 50 / MmPerFoot) throw new ArgumentException("The split point must be inside the wall, at least 50 mm from each end.");

            // What sits in the wall, and on which side of the split.
            var inserts = Hosted(doc, wall);
            double Along(Element e)
            {
                if (e.Location is LocationPoint lp) return (lp.Point - p0).DotProduct(dir);
                if (e is Opening op && op.BoundaryRect?.Count == 2) return ((op.BoundaryRect[0] + op.BoundaryRect[1]) / 2 - p0).DotProduct(dir);
                var bb = e.get_BoundingBox(null);
                return bb == null ? 0 : ((bb.Min + bb.Max) / 2 - p0).DotProduct(dir);
            }
            var startPart = inserts.Where(e => Along(e) <= t).ToList();
            var endPart = inserts.Where(e => Along(e) > t).ToList();
            // 1.59.13: no rebuilding. Revit copies the wall WITH its inserts (each on the right face, every parameter kept);
            // the original keeps one part with its inserts' ids, the copy the other with Revit's copies; tags move to the copies.
            bool origStart = SplitKeep == "start" || (SplitKeep != "end" && startPart.Count >= endPart.Count);
            var copyId = ElementTransformUtils.CopyElement(doc, wall.Id, XYZ.Zero).Select(id => doc.GetElement(id)).OfType<Wall>().First(w => w.Id != wall.Id).Id;
            var copy = (Wall)doc.GetElement(copyId);
            doc.Regenerate();
            XYZ Key(Element e)
            {
                if (e.Location is LocationPoint lp) return lp.Point;
                if (e is Opening op && op.BoundaryRect?.Count == 2) return (op.BoundaryRect[0] + op.BoundaryRect[1]) / 2;
                var bb = e.get_BoundingBox(null);
                return bb == null ? XYZ.Zero : (bb.Min + bb.Max) / 2;
            }
            var copies = Hosted(doc, copy);
            var twin = new Dictionary<ElementId, Element>();
            var used = new HashSet<ElementId>();
            foreach (var o in inserts)
            {
                var c = copies.FirstOrDefault(x => !used.Contains(x.Id) && x.GetTypeId() == o.GetTypeId() && x.Category?.Id == o.Category?.Id && x.GetType() == o.GetType() && Key(x).DistanceTo(Key(o)) < 0.005);
                if (c != null) { twin[o.Id] = c; used.Add(c.Id); }
            }
            var replaced = origStart ? endPart : startPart;   // originals that go to the copy's part
            var renumbered = new List<object>();
            int tagsMoved = 0;
            var problems = new List<string>();
            var tags = new FilteredElementCollector(doc).OfClass(typeof(IndependentTag)).Cast<IndependentTag>().ToList();
            var marks = new List<(Element now, string mark)>();
            foreach (var o in replaced)
            {
                if (!twin.TryGetValue(o.Id, out var c)) { problems.Add($"{o.Id.Value} ({o.Name}): no copy found, it goes with the part it was on"); continue; }
                foreach (var tg in tags.Where(tg => tg.GetTaggedLocalElementIds().Contains(o.Id)))
                {
                    try
                    {
                        IndependentTag.Create(doc, tg.GetTypeId(), tg.OwnerViewId, new Autodesk.Revit.DB.Reference(c), tg.HasLeader, tg.TagOrientation, tg.TagHeadPosition);
                        tagsMoved++;
                    }
                    catch (Exception ex) { problems.Add($"tag {tg.Id.Value} on {o.Id.Value} in view {tg.OwnerViewId.Value}: not moved ({ex.Message})"); }
                }
                marks.Add((c, o.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString()));
                renumbered.Add(new { was = o.Id.Value, now = c.Id.Value, name = o.Name });
            }
            // originals that moved to the copy go; every copy except those twins goes
            var keepCopies = new HashSet<ElementId>(replaced.Where(o => twin.ContainsKey(o.Id)).Select(o => twin[o.Id].Id));
            var drop = replaced.Where(o => twin.ContainsKey(o.Id)).Select(o => o.Id).ToList();
            drop.AddRange(copies.Where(c => !keepCopies.Contains(c.Id)).Select(c => c.Id));
            if (drop.Count > 0) doc.Delete(drop);
            foreach (var (now, mark) in marks) if (mark != null && now.IsValidObject) now.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.Set(mark);

            // Stop the new ends joining each other, then cut the lines.
            var startWall = origStart ? wall : copy; var endWall = origStart ? copy : wall;
            WallUtils.DisallowWallJoinAtEnd(startWall, 1);
            WallUtils.DisallowWallJoinAtEnd(endWall, 0);
            ((LocationCurve)startWall.Location).Curve = Line.CreateBound(p0, p0 + dir * (t - gap));
            ((LocationCurve)endWall.Location).Curve = Line.CreateBound(p0 + dir * (t + gap), p1);
            doc.Regenerate();
            WallUtils.AllowWallJoinAtEnd(startWall, 1);
            WallUtils.AllowWallJoinAtEnd(endWall, 0);
            LastSplit = new { originalIs = origStart ? "start part" : "end part", renumbered, tagsMoved, problems };
            return copyId.Value;
        }

        [ThreadStatic] internal static object LastSplit;

        /// <summary>
        /// Everything hosted in a wall: what FindInserts gives (inserts that cut, openings) and family instances whose
        /// host is the wall but that do not cut it themselves (e.g. windows placed with a separate wall opening).
        /// </summary>
        internal static List<Element> Hosted(Document doc, Wall wall)
        {
            var ids = new HashSet<ElementId>(wall.FindInserts(true, false, false, false));
            foreach (var fi in new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>())
                if (fi.Host != null && fi.Host.Id == wall.Id) ids.Add(fi.Id);
            return ids.Select(id => doc.GetElement(id)).Where(e => e != null).ToList();
        }

        /// <summary>
        /// Changes a wall's line with its rectangular openings lifted off and put back at the same distance along the
        /// wall and the same heights. Without this, moving the line can turn an opening's sketch inside out and Revit
        /// refuses ("Element is reversed").
        /// </summary>
        internal static void SetLineKeepingOpenings(Document doc, Wall wall, Line newLine)
        {
            var lc = (LocationCurve)wall.Location;
            var old = lc.Curve;
            var p0 = old.GetEndPoint(0);
            var dir = (old.GetEndPoint(1) - p0).Normalize();
            var kept = new List<(double a0, double a1, double z0, double z1)>();
            var openings = Hosted(doc, wall).OfType<Opening>().Where(o => o.IsRectBoundary && o.BoundaryRect?.Count == 2).ToList();
            foreach (var o in openings)
            {
                var b0 = o.BoundaryRect[0]; var b1 = o.BoundaryRect[1];
                kept.Add(((b0 - p0).DotProduct(dir), (b1 - p0).DotProduct(dir), b0.Z, b1.Z));
            }
            if (openings.Count > 0) doc.Delete(openings.Select(o => o.Id).ToList());
            lc.Curve = newLine;
            doc.Regenerate();
            var n0 = newLine.GetEndPoint(0);
            var nd = (newLine.GetEndPoint(1) - n0).Normalize();
            foreach (var (a0, a1, z0, z1) in kept)
            {
                var q0 = n0 + nd * a0; var q1 = n0 + nd * a1;
                doc.Create.NewOpening(wall, new XYZ(q0.X, q0.Y, z0), new XYZ(q1.X, q1.Y, z1));
            }
        }

        internal static WallType WallTypeOf(Document doc, double mm)
        {
            mm = Math.Round(mm);
            var basics = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>().Where(w => w.Kind == WallKind.Basic).ToList();
            var hit = basics.FirstOrDefault(w => w.Name.StartsWith("Concept Wall", StringComparison.OrdinalIgnoreCase) && Math.Abs(w.Width * MmPerFoot - mm) < 0.5)
                   ?? basics.FirstOrDefault(w => Math.Abs(w.Width * MmPerFoot - mm) < 0.5 && w.GetCompoundStructure()?.LayerCount == 1);
            if (hit != null) return hit;
            var seed = basics.FirstOrDefault(w => w.Name.StartsWith("Concept Wall", StringComparison.OrdinalIgnoreCase)) ?? basics.FirstOrDefault(w => w.GetCompoundStructure()?.LayerCount == 1) ?? basics.First();
            var copy = (WallType)seed.Duplicate(UniqueTypeName(doc, typeof(WallType), $"Concept Wall {mm:0}mm"));
            SetThickness(copy.GetCompoundStructure(), mm, cs => copy.SetCompoundStructure(cs));
            return copy;
        }

        private static FloorType FloorTypeOf(Document doc, double mm)
        {
            mm = Math.Round(mm);
            var all = new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>().Where(f => f.GetCompoundStructure() != null).ToList();
            var hit = all.FirstOrDefault(f => f.Name.StartsWith("Concept", StringComparison.OrdinalIgnoreCase) && Math.Abs(f.GetCompoundStructure().GetWidth() * MmPerFoot - mm) < 0.5)
                   ?? all.FirstOrDefault(f => Math.Abs(f.GetCompoundStructure().GetWidth() * MmPerFoot - mm) < 0.5);
            if (hit != null) return hit;
            var seed = all.FirstOrDefault(f => f.Name.StartsWith("Concept", StringComparison.OrdinalIgnoreCase)) ?? doc.GetElement(doc.GetDefaultElementTypeId(ElementTypeGroup.FloorType)) as FloorType ?? all.First();
            var copy = (FloorType)seed.Duplicate(UniqueTypeName(doc, typeof(FloorType), $"Concept Floor {mm:0}mm"));
            SetThickness(copy.GetCompoundStructure(), mm, cs => copy.SetCompoundStructure(cs));
            return copy;
        }

        private static RoofType RoofTypeOf(Document doc, double mm)
        {
            mm = Math.Round(mm);
            var all = new FilteredElementCollector(doc).OfClass(typeof(RoofType)).Cast<RoofType>().Where(f => f.GetCompoundStructure() != null).ToList();
            var hit = all.FirstOrDefault(f => Math.Abs(f.GetCompoundStructure().GetWidth() * MmPerFoot - mm) < 0.5);
            if (hit != null) return hit;
            var seed = doc.GetElement(doc.GetDefaultElementTypeId(ElementTypeGroup.RoofType)) as RoofType ?? all.FirstOrDefault() ?? throw new InvalidOperationException("The model has no roof type.");
            var copy = (RoofType)seed.Duplicate(UniqueTypeName(doc, typeof(RoofType), $"Concept Roof {mm:0}mm"));
            SetThickness(copy.GetCompoundStructure(), mm, cs => copy.SetCompoundStructure(cs));
            return copy;
        }

        /// <summary>Makes a compound structure this thick by changing its thickest layer.</summary>
        private static void SetThickness(CompoundStructure cs, double mm, Action<CompoundStructure> save)
        {
            if (cs == null) return;
            var layers = cs.GetLayers();
            int thickest = 0;
            for (int i = 1; i < layers.Count; i++) if (layers[i].Width > layers[thickest].Width) thickest = i;
            double others = layers.Where((l, i) => i != thickest).Sum(l => l.Width);
            double want = mm / MmPerFoot - others;
            if (want <= 0.001) { // too thin for the other layers: one layer only
                cs.SetLayers(new List<CompoundStructureLayer> { new CompoundStructureLayer(mm / MmPerFoot, MaterialFunctionAssignment.Structure, layers[thickest].MaterialId) });
                cs.SetNumberOfShellLayers(ShellLayerType.Exterior, 0);
                cs.SetNumberOfShellLayers(ShellLayerType.Interior, 0);
                cs.StructuralMaterialIndex = 0;
            }
            else cs.SetLayerWidth(thickest, want);
            save(cs);
        }

        private static string UniqueTypeName(Document doc, Type cls, string name)
        {
            var names = new HashSet<string>(new FilteredElementCollector(doc).OfClass(cls).Select(e => e.Name));
            string n = name; int k = 2;
            while (names.Contains(n)) n = $"{name} ({k++})";
            return n;
        }

        private static T TypeByName<T>(Document doc, BuiltInCategory bic, string name) where T : ElementType
        {
            var types = new FilteredElementCollector(doc).OfCategory(bic).WhereElementIsElementType().OfType<T>().ToList();
            return types.FirstOrDefault(t => $"{t.FamilyName}: {t.Name}".Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? types.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"No type called \"{name}\". See list_types.");
        }

        // ================================================================ faÃ§ade solids

        /// <summary>model_sweep inside a transaction the caller runs: path in feet, profile in mm (u left of the path, v up). The DirectShape's id.</summary>
        internal static long SweepShape(Document doc, List<XYZ> path, List<(double u, double v)> prof, string name, string comments)
        {
            var solids = new List<GeometryObject>();
            try { solids.Add(SweepWhole(path, prof)); }
            catch { foreach (var s in SweepPieces(path, prof)) solids.Add(s); }
            return MakeShape(doc, solids, new JsonObject { ["name"] = name, ["comments"] = comments }).Id.Value;
        }

        private static Solid SweepWhole(List<XYZ> path, List<(double u, double v)> prof)
        {
            var pathLoop = new CurveLoop();
            for (int i = 0; i + 1 < path.Count; i++) pathLoop.Append(Line.CreateBound(path[i], path[i + 1]));
            var profile = ProfileAt(path[0], path[1] - path[0], prof);
            return GeometryCreationUtilities.CreateSweptGeometry(pathLoop, 0, 0, new List<CurveLoop> { profile });
        }

        /// <summary>Each straight run swept on its own, its ends cut on the mitre with the next run, so corners meet cleanly.</summary>
        private static IEnumerable<Solid> SweepPieces(List<XYZ> path, List<(double u, double v)> prof)
        {
            bool closed = path.Count > 3 && path[0].IsAlmostEqualTo(path[path.Count - 1]);
            double reach = prof.Max(p => Math.Max(Math.Abs(p.u), Math.Abs(p.v))) / MmPerFoot * 3 + 1;
            for (int i = 0; i + 1 < path.Count; i++)
            {
                var a = path[i]; var b = path[i + 1];
                var d = (b - a).Normalize();
                // extend both ends, then cut with the mitre planes
                var solid = GeometryCreationUtilities.CreateExtrusionGeometry(new List<CurveLoop> { ProfileAt(a - d * reach, d, prof) }, d, a.DistanceTo(b) + 2 * reach);
                XYZ prevDir = i > 0 ? (a - path[i - 1]).Normalize() : closed ? (path[0] - path[path.Count - 2]).Normalize() : null;
                XYZ nextDir = i + 2 < path.Count ? (path[i + 2] - b).Normalize() : closed ? (path[1] - path[0]).Normalize() : null;
                var startN = prevDir != null ? (prevDir + d).Normalize() : d;
                var endN = nextDir != null ? (d + nextDir).Normalize() : d;
                solid = BooleanOperationsUtils.CutWithHalfSpace(solid, Plane.CreateByNormalAndOrigin(startN, a)) ?? solid;
                solid = BooleanOperationsUtils.CutWithHalfSpace(solid, Plane.CreateByNormalAndOrigin(-endN, b)) ?? solid;
                yield return solid;
            }
        }

        private static CurveLoop ProfileAt(XYZ origin, XYZ along, List<(double u, double v)> prof)
        {
            var d = along.Normalize();
            XYZ up, left;
            if (Math.Abs(d.Z) > 0.99) { left = XYZ.BasisX.Negate(); up = d.CrossProduct(left).Normalize(); left = up.CrossProduct(d).Normalize(); }
            else { left = XYZ.BasisZ.CrossProduct(d).Normalize(); up = d.CrossProduct(left).Normalize(); }
            var pts = prof.Select(p => origin + left * (p.u / MmPerFoot) + up * (p.v / MmPerFoot)).ToList();
            return Loop(pts);
        }

        private static CurveLoop Loop(List<XYZ> pts)
        {
            var clean = new List<XYZ>();
            foreach (var p in pts) if (clean.Count == 0 || !clean[clean.Count - 1].IsAlmostEqualTo(p)) clean.Add(p);
            if (clean.Count > 1 && clean[0].IsAlmostEqualTo(clean[clean.Count - 1])) clean.RemoveAt(clean.Count - 1);
            if (clean.Count < 3) throw new ArgumentException("An outline needs 3 different points.");
            var loop = new CurveLoop();
            for (int i = 0; i < clean.Count; i++) loop.Append(Line.CreateBound(clean[i], clean[(i + 1) % clean.Count]));
            return loop;
        }

        private static DirectShape MakeShape(Document doc, List<GeometryObject> geometry, JsonObject a)
        {
            var cat = Str(a, "category") is string cn ? CategoryId(doc, cn) : new ElementId(BuiltInCategory.OST_GenericModel);
            if (!DirectShape.IsValidCategoryId(cat, doc)) throw new ArgumentException($"A shape cannot be made in category \"{Str(a, "category")}\". Use Generic Models, Walls, Floors, Roofs, Columns...");
            var ds = DirectShape.CreateElement(doc, cat);
            ds.ApplicationId = "BarrGazetas.MCP";
            ds.ApplicationDataId = Str(a, "name") ?? "Detail";
            ds.SetShape(geometry);
            try { ds.SetName(Str(a, "name") ?? "FaÃ§ade detail"); } catch { }
            Finish(doc, ds, a, null, null);
            return ds;
        }

        private static ElementId CategoryId(Document doc, string name)
        {
            if (Enum.TryParse(name, true, out BuiltInCategory bic)) return new ElementId(bic);
            foreach (Category c in doc.Settings.Categories)
                if (c.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || c.Name.Equals(name + "s", StringComparison.OrdinalIgnoreCase)) return c.Id;
            throw new ArgumentException($"No category called \"{name}\".");
        }

        // ================================================================ CAD

        private static ImportInstance FindImport(Document doc, JsonObject a)
        {
            var all = new FilteredElementCollector(doc).OfClass(typeof(ImportInstance)).Cast<ImportInstance>().ToList();
            if (Long(a, "import_id") is long id) return all.FirstOrDefault(i => i.Id.Value == id) ?? throw new ArgumentException($"{id} is not a CAD drawing in the model. See list_cad.");
            if (Str(a, "level") is string ln)
            {
                var level = FindLevel(doc, ln);
                var hit = all.FirstOrDefault(i => i.ViewSpecific && doc.GetElement(i.OwnerViewId) is ViewPlan vp && vp.GenLevel?.Id == level.Id)
                       ?? all.FirstOrDefault(i => !i.ViewSpecific && (doc.GetElement(i.LevelId) as Level)?.Id == level.Id);
                return hit ?? throw new InvalidOperationException($"No CAD drawing is linked into a plan of {level.Name}. See list_cad.");
            }
            throw new ArgumentException("Give import_id or level.");
        }

        private static string ImportName(Document doc, ImportInstance i)
        {
            try { return (doc.GetElement(i.GetTypeId()) as CADLinkType)?.Name ?? i.Category?.Name; } catch { return i.Category?.Name; }
        }

        private static void CollectCad(Document doc, GeometryElement ge, List<(string, XYZ, XYZ, string)> segs, int depth)
        {
            if (ge == null || depth > 6) return;
            foreach (var go in ge)
            {
                string layer = (doc.GetElement(go.GraphicsStyleId) as GraphicsStyle)?.GraphicsStyleCategory?.Name;
                switch (go)
                {
                    case GeometryInstance gi: CollectCad(doc, gi.GetInstanceGeometry(), segs, depth + 1); break;
                    case Line l when l.IsBound: segs.Add((layer, l.GetEndPoint(0), l.GetEndPoint(1), "line")); break;
                    case PolyLine pl:
                        var c = pl.GetCoordinates();
                        for (int i = 0; i + 1 < c.Count; i++) segs.Add((layer, c[i], c[i + 1], "polyline"));
                        break;
                    case Arc arc when arc.IsBound:
                        var t = arc.Tessellate();
                        for (int i = 0; i + 1 < t.Count; i++) segs.Add((layer, t[i], t[i + 1], "arc"));
                        break;
                    case Curve cv when cv.IsBound:
                        var tc = cv.Tessellate();
                        for (int i = 0; i + 1 < tc.Count; i++) segs.Add((layer, tc[i], tc[i + 1], "curve"));
                        break;
                }
            }
        }

        // ================================================================ helpers

        private static void Finish(Document doc, Element e, JsonObject a, string fallbackComment, Element phaseFrom)
        {
            e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(Str(a, "comments") ?? fallbackComment ?? DefaultComment);
            ElementId phase = Str(a, "phase") is string ph ? FindPhase(doc, ph)
                : phaseFrom?.get_Parameter(BuiltInParameter.PHASE_CREATED)?.AsElementId() ?? FindPhase(doc, "Existing", false);
            var pp = e.get_Parameter(BuiltInParameter.PHASE_CREATED);
            if (phase != null && phase != ElementId.InvalidElementId && pp != null && !pp.IsReadOnly) pp.Set(phase);
        }

        private static ElementId FindPhase(Document doc, string name, bool required = true)
        {
            foreach (Phase p in doc.Phases) if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return p.Id;
            if (required) throw new ArgumentException($"No phase called \"{name}\".");
            return null;
        }

        private static List<object> JoinedAt(LocationCurve lc, int end, ElementId self)
        {
            var list = new List<object>();
            try { foreach (Element e in lc.get_ElementsAtJoin(end)) if (e.Id != self) list.Add(e.Id.Value); } catch { }
            return list;
        }

        private static XYZ Project(Curve c, XYZ p)
        {
            var r = c.Project(new XYZ(p.X, p.Y, c.GetEndPoint(0).Z));
            return r == null ? p : new XYZ(r.XYZPoint.X, r.XYZPoint.Y, p.Z);
        }

        private static XYZ Flat(XYZ p) => new XYZ(p.X, p.Y, 0);

        private static double DistToSeg(XYZ p, XYZ a, XYZ b)
        {
            var ab = b - a; double l2 = ab.DotProduct(ab);
            double t = l2 < 1e-12 ? 0 : Math.Max(0, Math.Min(1, (p - a).DotProduct(ab) / l2));
            return p.DistanceTo(a + ab * t);
        }

        private static bool InBox(XYZ p, List<double> b)
        {
            double x = p.X * MmPerFoot, y = p.Y * MmPerFoot;
            return x >= b[0] && x <= b[2] && y >= b[1] && y <= b[3];
        }

        private static double R(double feet) => Math.Round(feet * MmPerFoot, 1);
        private static double[] Pt(XYZ p) => new[] { R(p.X), R(p.Y), R(p.Z) };
        private static double[][] Line2(Wall w) => w?.Location is LocationCurve lc ? new[] { Pt(lc.Curve.GetEndPoint(0)), Pt(lc.Curve.GetEndPoint(1)) } : null;

        private static Wall GetWall(Document doc, JsonObject a, string key) =>
            doc.GetElement(new ElementId(Long(a, key) ?? 0)) as Wall ?? throw new ArgumentException($"{key} is not a wall.");

        private static List<CurveLoop> Loops(JsonObject a, string key, double z)
        {
            var loops = new List<CurveLoop>();
            foreach (var l in (a[key] as JsonArray)?.OfType<JsonArray>() ?? Enumerable.Empty<JsonArray>())
            {
                var pts = PointList(l, z);
                if (pts.Count >= 3) loops.Add(Loop(pts));
            }
            return loops;
        }

        /// <summary>[[x,y], ...] or [[x,y,z], ...] in mm to feet. Without z the given z (feet) is used.</summary>
        /// <summary>1.60.0 (floor_openings): the outline of the area the walls enclose around (x, y) mm on a level, as a room would see it
        /// (inside faces). A temporary room in a sub-transaction that is rolled back, so nothing is left behind.</summary>
        private static List<XYZ> EnclosureAt(Document doc, Level level, double xMm, double yMm)
        {
            // Revit's NewRoom(level, uv) puts the room in the last phase and came back unbounded on a survey model (all walls
            // phase Existing): use the plan circuits of the Existing phase, as place_rooms does, and a room already there first.
            var p = new XYZ(xMm / MmPerFoot, yMm / MmPerFoot, level.Elevation + 1.0);
            using (var st = new SubTransaction(doc))
            {
                st.Start();
                try
                {
                    doc.Regenerate();
                    var room = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType()
                                   .OfType<Autodesk.Revit.DB.Architecture.Room>()
                                   .FirstOrDefault(r => r.LevelId == level.Id && r.Area > 0 && r.IsPointInRoom(p));
                    if (room == null)
                    {
                        var phases = doc.Phases.Cast<Phase>().ToList();
                        var phase = phases.FirstOrDefault(ph => ph.Name.Equals("Existing", StringComparison.OrdinalIgnoreCase)) ?? phases.Last();
                        room = RoomTools.PlaceAt(doc, level, phase, p);
                    }
                    if (room == null || room.Area <= 1e-6) throw new InvalidOperationException("the walls do not close around that point (close the gap, or give a loop)");
                    var segs = room.GetBoundarySegments(new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish });
                    if (segs == null || segs.Count == 0) throw new InvalidOperationException("no boundary found there");
                    // the outer loop is the one with the largest area (others are columns or islands inside it)
                    List<XYZ> best = null; double bestA = 0;
                    foreach (var loop in segs)
                    {
                        var pts = new List<XYZ>();
                        foreach (var s in loop)
                            foreach (var tp in s.GetCurve().Tessellate().Take(Math.Max(1, s.GetCurve().Tessellate().Count - 1))) pts.Add(tp);
                        double ar = Math.Abs(ShoelaceFt(pts));
                        if (ar > bestA) { bestA = ar; best = pts; }
                    }
                    return best ?? new List<XYZ>();
                }
                finally { if (st.HasStarted() && !st.HasEnded()) st.RollBack(); }
            }
        }

        private static double ShoelaceFt(List<XYZ> p)
        {
            double s = 0;
            for (int i = 0; i < p.Count; i++) { var q = p[(i + 1) % p.Count]; s += p[i].X * q.Y - q.X * p[i].Y; }
            return s / 2;
        }

        private static List<XYZ> PointList(JsonArray arr, double zFeet, bool needZ = false)
        {
            var list = new List<XYZ>();
            foreach (var p in arr?.OfType<JsonArray>() ?? Enumerable.Empty<JsonArray>())
            {
                if (p.Count < 2) continue;
                double z = p.Count >= 3 ? Num(p, 2) / MmPerFoot : zFeet;
                if (needZ && p.Count < 3) throw new ArgumentException("Points here are [x, y, z] in model mm.");
                list.Add(new XYZ(Num(p, 0) / MmPerFoot, Num(p, 1) / MmPerFoot, z));
            }
            return list;
        }

        private static double Num(JsonArray p, int i) =>
            i < p.Count && p[i] is JsonValue v && double.TryParse(v.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double d) ? d : 0;

        private static List<JsonObject> Objects(JsonObject a, string key) => (a[key] as JsonArray)?.OfType<JsonObject>().ToList() ?? new List<JsonObject>();

        private static Document Doc(UIApplication app) =>
            Reference.Current ?? app?.ActiveUIDocument?.Document ?? throw new NoDocumentException("No Revit project is open. Ask the user to open one.");

        private static Document Writable(UIApplication app)
        {
            var doc = Doc(app);
            if (doc.IsReadOnly) throw new InvalidOperationException("This project is read-only.");
            if (doc.IsModifiable) throw new InvalidOperationException("Another command is still changing the model. Ask the user to finish it in Revit, then try again.");
            return doc;
        }

        private static Level FindLevel(Document doc, string name)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("A level name is needed.");
            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).ToList();
            return levels.FirstOrDefault(l => l.Name == name)
                ?? levels.FirstOrDefault(l => l.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"There is no level called \"{name}\". Levels: {string.Join(", ", levels.Select(l => l.Name))}.");
        }

        private static List<ElementId> Ids(Document doc, JsonObject a, string key, out List<long> missing)
        {
            var ids = new List<ElementId>();
            missing = new List<long>();
            foreach (var node in a[key] as JsonArray ?? new JsonArray())
            {
                if (!(node is JsonValue v) || !long.TryParse(v.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out long n)) continue;
                var id = new ElementId(n);
                if (doc.GetElement(id) != null) ids.Add(id); else missing.Add(n);
            }
            return ids;
        }

        private static string Str(JsonObject a, string key) => a[key] is JsonValue v ? v.ToString() : null;
        private static bool? Bool(JsonObject a, string key) => a[key] is JsonValue v && bool.TryParse(v.ToString(), out bool b) ? b : (bool?)null;
        private static long? Long(JsonObject a, string key) =>
            a[key] is JsonValue v && double.TryParse(v.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double d) ? (long)d : (long?)null;
        private static double? Dbl(JsonObject a, string key) =>
            a[key] is JsonValue v && double.TryParse(v.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double d) ? d : (double?)null;
        private static int? Int(JsonObject a, string key) => Long(a, key) is long l ? (int)Math.Max(0, Math.Min(int.MaxValue, l)) : (int?)null;
        private static List<double> Numbers(JsonObject a, string key) =>
            (a[key] as JsonArray)?.OfType<JsonValue>().Select(v => double.TryParse(v.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double d) ? d : double.NaN)
                .Where(d => !double.IsNaN(d)).ToList() ?? new List<double>();
    }
}
