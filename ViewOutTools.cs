// 1.50.0: view_out_zones (BREEAM Hea 01 view out) and text_table (a table or key drawn as text and swatches in a drafting or legend view).
// view_out_zones, per relevant room and its plan view:
//   1. external walls = the room's boundary segments with no room beyond them (in the view's phase);
//   2. glazing % per wall = glazed area (windows, glazed doors, glazed / empty curtain panels, found up to search_mm outside the room line,
//      so a lining wall in front of the glazing does not hide it) over the wall's internal area (length x clear height), measured on a 50 mm grid
//      so overlapping inserts are not counted twice; passes at min_glazing_pct;
//   3. green = the room within zone_depth_mm of a passing wall (strips inward from each passing segment, clipped to the room by solid booleans);
//   4. the rest gets the depth check (BS 8206-2 Table 1, values editable): a wall whose glazing meets the % for the room depth measured from it
//      makes the rest it faces "T1.0" (pass); what is left fails (red);
//   5. draws it (other rooms on the level greyed), tags each zone (area, status), labels each external wall (glazing %), dimensions the 7 m
//      offset, and writes the numbers to CSV.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace BarrGazetas.RevitMcp
{
    internal static partial class SurveyTools
    {
        private const string Hea01Text = "BG Hea01 Text";
        private const string Hea01Line = "BG Hea01 Dimension Line";
        private static readonly Regex NotGlazing = new Regex("solid|clad|opaque|spandrel|louv|blank|insulated panel", RegexOptions.IgnoreCase);
        private static readonly Regex Rooflight = new Regex("skylight|rooflight|roof light|lantern", RegexOptions.IgnoreCase);

        // exact area of a union of axis-aligned rectangles (coordinate compression), so overlapping openings are counted once
        private static double UnionArea(List<(double u0, double u1, double z0, double z1)> r)
        {
            if (r.Count == 0) return 0;
            var us = r.SelectMany(x => new[] { x.u0, x.u1 }).Distinct().OrderBy(x => x).ToList();
            var zs = r.SelectMany(x => new[] { x.z0, x.z1 }).Distinct().OrderBy(x => x).ToList();
            double a = 0;
            for (int i = 0; i + 1 < us.Count; i++)
                for (int j = 0; j + 1 < zs.Count; j++)
                {
                    double cu = (us[i] + us[i + 1]) / 2, cz = (zs[j] + zs[j + 1]) / 2;
                    if (r.Any(x => cu > x.u0 && cu < x.u1 && cz > x.z0 && cz < x.z1)) a += (us[i + 1] - us[i]) * (zs[j + 1] - zs[j]);
                }
            return a;
        }

        // every vertex of an element's solids (world), for its true outline on a facade whatever its rotation
        private static List<XYZ> SolidPoints(Element e)
        {
            var pts = new List<XYZ>();
            void Walk(GeometryElement ge)
            {
                if (ge == null) return;
                foreach (var o in ge)
                    if (o is GeometryInstance gi) Walk(gi.GetInstanceGeometry());
                    else if (o is Solid s && s.Volume > 1e-9) foreach (Edge ed in s.Edges) pts.AddRange(ed.Tessellate());
            }
            try { Walk(e.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine })); } catch { }
            return pts;
        }
        private static readonly Regex GlazedName = new Regex("glaz|glass|slid|curtain|bifold|terrace|empty|vision", RegexOptions.IgnoreCase);

        private static FillPatternElement SolidFill(Document doc) =>
            new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
                .FirstOrDefault(f => f.GetFillPattern().IsSolidFill && f.GetFillPattern().Target == FillPatternTarget.Drafting);

        // a filled region type with a solid fill of this colour (made if missing, colour kept up to date)
        private static FilledRegionType SolidRegionType(Document doc, string name, Color color)
        {
            var types = new FilteredElementCollector(doc).OfClass(typeof(FilledRegionType)).Cast<FilledRegionType>().ToList();
            var t = types.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? (FilledRegionType)types[0].Duplicate(name);
            var solid = SolidFill(doc);
            if (solid != null) t.ForegroundPatternId = solid.Id;
            t.ForegroundPatternColor = color;
            t.BackgroundPatternId = ElementId.InvalidElementId;
            t.IsMasking = false;
            return t;
        }

        private static TextNoteType TextType(Document doc, string name, double sizeMm)
        {
            var all = new FilteredElementCollector(doc).OfClass(typeof(TextNoteType)).Cast<TextNoteType>().ToList();
            var t = all.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (t == null)
            {
                var basis = doc.GetElement(doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType)) as TextNoteType ?? all.First();
                t = (TextNoteType)basis.Duplicate(name);
                t.get_Parameter(BuiltInParameter.TEXT_SIZE)?.Set(sizeMm / Mm);
                // 1.71.3: the project's default text type can be coloured (Mount Row planning model: red); a new type of ours is black
                t.get_Parameter(BuiltInParameter.LINE_COLOR)?.Set(0);
            }
            // opaque (white mask) so tags read over the zone colours. Only this tool's own text types are touched, never a view template.
            t.get_Parameter(BuiltInParameter.TEXT_BACKGROUND)?.Set(0);
            return t;
        }

        private static GraphicsStyle LineStyle(Document doc, string name, Color color, int weight)
        {
            var lines = doc.Settings.Categories.get_Item(BuiltInCategory.OST_Lines);
            var sub = lines.SubCategories.Cast<Category>().FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (sub == null)
            {
                sub = doc.Settings.Categories.NewSubcategory(lines, name);
                sub.LineColor = color;
                sub.SetLineWeight(weight, GraphicsStyleType.Projection);
            }
            doc.Regenerate();
            return sub.GetGraphicsStyle(GraphicsStyleType.Projection);
        }

        // a point well inside a polygon (with holes): the grid point farthest from every edge
        private static XYZ InsidePoint(List<List<XYZ>> rings)
        {
            var outer = rings[0];
            double x0 = outer.Min(p => p.X), x1 = outer.Max(p => p.X), y0 = outer.Min(p => p.Y), y1 = outer.Max(p => p.Y);
            bool Inside(List<XYZ> poly, double x, double y)
            {
                bool c = false;
                for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
                    if ((poly[i].Y > y) != (poly[j].Y > y) && x < (poly[j].X - poly[i].X) * (y - poly[i].Y) / (poly[j].Y - poly[i].Y) + poly[i].X) c = !c;
                return c;
            }
            double SegDist(XYZ a, XYZ b, double x, double y)
            {
                double dx = b.X - a.X, dy = b.Y - a.Y, l2 = dx * dx + dy * dy;
                double t = l2 < 1e-12 ? 0 : Math.Max(0, Math.Min(1, ((x - a.X) * dx + (y - a.Y) * dy) / l2));
                double px = a.X + t * dx - x, py = a.Y + t * dy - y;
                return Math.Sqrt(px * px + py * py);
            }
            XYZ best = null; double bestD = -1;
            for (int i = 1; i < 40; i++)
                for (int j = 1; j < 40; j++)
                {
                    double x = x0 + (x1 - x0) * i / 40, y = y0 + (y1 - y0) * j / 40;
                    if (!Inside(outer, x, y) || rings.Skip(1).Any(h => Inside(h, x, y))) continue;
                    double d = rings.Min(r => Enumerable.Range(0, r.Count).Min(k => SegDist(r[k], r[(k + 1) % r.Count], x, y)));
                    if (d > bestD) { bestD = d; best = new XYZ(x, y, outer[0].Z); }
                }
            return best ?? new XYZ((x0 + x1) / 2, (y0 + y1) / 2, outer[0].Z);
        }

        private static Solid Extrude(IList<CurveLoop> loops)
        {
            // outer loop counter-clockwise, holes clockwise
            var ordered = loops.OrderByDescending(l => Math.Abs(LoopArea(l))).ToList();
            var fixedLoops = new List<CurveLoop>();
            for (int i = 0; i < ordered.Count; i++)
            {
                var l = CurveLoop.CreateViaCopy(ordered[i]);
                bool ccw = l.IsCounterclockwise(XYZ.BasisZ);
                if ((i == 0 && !ccw) || (i > 0 && ccw)) l.Flip();
                fixedLoops.Add(l);
            }
            return GeometryCreationUtilities.CreateExtrusionGeometry(fixedLoops, XYZ.BasisZ, 1);
        }

        private static double LoopArea(CurveLoop l)
        {
            var p = l.SelectMany(c => c.Tessellate().Take(c.Tessellate().Count - 1)).ToList();
            double a = 0; for (int i = 0; i < p.Count; i++) { var q = p[(i + 1) % p.Count]; a += p[i].X * q.Y - q.X * p[i].Y; }
            return a / 2;
        }

        private static Solid Bool(Solid a, Solid b, BooleanOperationsType op)
        {
            if (a == null) return op == BooleanOperationsType.Union ? b : null;
            if (b == null) return op == BooleanOperationsType.Intersect ? null : a;
            try { return BooleanOperationsUtils.ExecuteBooleanOperation(a, b, op); } catch { return op == BooleanOperationsType.Union ? a : null; }
        }

        private static Solid Rect(XYZ a, XYZ b, XYZ inward, double from, double to)
        {
            var p = new[] { a + inward * from, b + inward * from, b + inward * to, a + inward * to };
            var cl = CurveLoop.Create(Enumerable.Range(0, 4).Select(i => (Curve)Line.CreateBound(p[i], p[(i + 1) % 4])).ToList());
            if (!cl.IsCounterclockwise(XYZ.BasisZ)) cl.Flip();
            return GeometryCreationUtilities.CreateExtrusionGeometry(new List<CurveLoop> { cl }, XYZ.BasisZ, 1);
        }

        // everything within r of the segment A-B (a stadium), as a 1 ft extrusion
        private static Solid Stadium(XYZ A, XYZ B, XYZ dir, XYZ m, double r)
        {
            var curves = new List<Curve>
            {
                Line.CreateBound(A - m * r, B - m * r),
                Arc.Create(B - m * r, B + m * r, B + dir * r),
                Line.CreateBound(B + m * r, A + m * r),
                Arc.Create(A + m * r, A - m * r, A - dir * r),
            };
            var cl = CurveLoop.Create(curves);
            if (!cl.IsCounterclockwise(XYZ.BasisZ)) cl.Flip();
            return GeometryCreationUtilities.CreateExtrusionGeometry(new List<CurveLoop> { cl }, XYZ.BasisZ, 1);
        }

        // world boxes of an element's glass: solids whose material is glass (name or class "glass"/"glaz", or mostly transparent)
        private static List<BoundingBoxXYZ> GlassBoxes(Document doc, Element e)
        {
            var list = new List<BoundingBoxXYZ>();
            var cache = new Dictionary<ElementId, bool>();
            bool IsGlass(ElementId id)
            {
                if (id == null || id == ElementId.InvalidElementId) return false;
                if (cache.TryGetValue(id, out bool g)) return g;
                var mat = doc.GetElement(id) as Material;
                g = mat != null && (Regex.IsMatch(mat.Name + " " + mat.MaterialClass, "glass|glaz", RegexOptions.IgnoreCase) || mat.Transparency >= 50);
                cache[id] = g; return g;
            }
            void Walk(GeometryElement ge)
            {
                if (ge == null) return;
                foreach (var o in ge)
                {
                    if (o is GeometryInstance gi) Walk(gi.GetInstanceGeometry());
                    else if (o is Solid s && s.Volume > 1e-9 && s.Faces.Size > 0 && s.Faces.Cast<Face>().Any(f => IsGlass(f.MaterialElementId)))
                    {
                        var pts = s.Edges.Cast<Edge>().SelectMany(ed => ed.Tessellate()).ToList();
                        if (pts.Count == 0) continue;
                        list.Add(new BoundingBoxXYZ { Min = new XYZ(pts.Min(p => p.X), pts.Min(p => p.Y), pts.Min(p => p.Z)), Max = new XYZ(pts.Max(p => p.X), pts.Max(p => p.Y), pts.Max(p => p.Z)) });
                    }
                }
            }
            try { Walk(e.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine })); } catch { }
            return list;
        }

        // each arc-keeping zone loop's polygon twin, for when Revit refuses the arcs
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CurveLoop, CurveLoop> _polyOf = new System.Runtime.CompilerServices.ConditionalWeakTable<CurveLoop, CurveLoop>();

        // bottom faces of a zone solid as (loops, area ft2)
        private static List<(List<CurveLoop> loops, double area, List<List<XYZ>> rings)> Pieces(Solid s, Func<XYZ, XYZ> flat)
        {
            var list = new List<(List<CurveLoop>, double, List<List<XYZ>>)>();
            if (s == null || s.Volume < 1e-6) return list;
            foreach (var f in s.Faces.OfType<PlanarFace>().Where(f => f.FaceNormal.DotProduct(XYZ.BasisZ) < -0.999))
            {
                // keep the arcs (7 m radii) as arcs: a region of 330 mm chords is a pain to edit by hand (Mihai). Polygon only as a fallback.
                var edges = f.GetEdgesAsCurveLoops().ToList();
                var loops = edges.Select(l =>
                {
                    var poly = PolyLoop(l, flat, 5 / Mm);
                    var arc = RingLoop(l.ToList(), flat, 2 / Mm);
                    if (arc == null) return poly;
                    if (poly != null) _polyOf.AddOrUpdate(arc, poly);
                    return arc;
                }).Where(l => l != null).ToList();
                if (loops.Count == 0) continue;
                // rings (for placing tags) from the polygon version, so they follow the arcs
                var rings = edges.Select(l => PolyLoop(l, flat, 5 / Mm)).Where(l => l != null)
                                 .OrderByDescending(l => Math.Abs(LoopArea(l))).Select(l => l.Select(c => c.GetEndPoint(0)).ToList()).ToList();
                if (rings.Count == 0) continue;
                list.Add((loops, f.Area, rings));
            }
            return list;
        }

        public static IEnumerable<RevitTool> ViewOut()
        {
            // 1.56.0: sheet_layout. Read a sheet a person has laid out (where each viewport sits, its type, which annotation the main
            // view still carries) and copy that layout to other sheets: same box positions for the same (or mapped) views, the
            // source's viewport types, viewports the source does not have removed (their views are kept), and annotation the person
            // deleted from the source's main view (by category + family) deleted from the targets' main views too.
            yield return new RevitTool
            {
                Name = "sheet_layout",
                Write = true,
                Description = "Read or copy a sheet layout. Without targets: lists the sheet's viewports (view, view type, viewport type, box in sheet mm) and the main view's annotation by category/family. " +
                              "With target_sheets: each target viewport whose view has the same name as a source viewport (or is mapped in view_map {source view name: target view name}) gets the source's box position (top-left corner) and viewport type; " +
                              "the main views (largest viewport) are matched too; remove_unmatched removes target viewports of legends/schedules the source does not have (views kept); place_missing puts mapped legends that the target lacks; " +
                              "strip_annotation [{category, family?}] deletes those annotation elements from the targets' main views (e.g. the keynote tags the person removed from the source). dry_run (default true). One undo step. Does not save.",
                InputSchema = Schema(
                    ("source_sheet", S("string", "Sheet number laid out by a person"), true),
                    ("target_sheets", Arr("string", "Sheet numbers to make like it"), false),
                    ("view_map", Obj("{ source view name: target view name } for views that differ by name (e.g. one facade key per facade)"), false),
                    ("remove_unmatched", S("boolean", "Remove target legend/schedule viewports the source has no match for (default false)"), false),
                    ("place_missing", S("boolean", "Place mapped views the target lacks (default true)"), false),
                    ("strip_annotation", new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "object" }, ["description"] = "[{ category, family? (family or type name), text? (regex on a text note's text) }] annotation to delete from the targets' main views and sheets" }, false),
                    ("dry_run", S("boolean", "Do it, report, undo (default true)"), false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    var cmp = StringComparison.OrdinalIgnoreCase;
                    bool dry = Args.Bool(a, "dry_run") ?? true;
                    var sheets = new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().ToList();
                    ViewSheet Sheet(string n) => sheets.FirstOrDefault(s => s.SheetNumber.Equals(n ?? "", cmp)) ?? throw new ArgumentException($"No sheet \"{n}\".");
                    var src = Sheet(Args.Str(a, "source_sheet"));
                    List<Viewport> Vps(ViewSheet s) => s.GetAllViewports().Select(i => doc.GetElement(i) as Viewport).Where(v => v != null).ToList();
                    Viewport Main(ViewSheet s) => Vps(s).Where(v => { var t = (doc.GetElement(v.ViewId) as View)?.ViewType; return t != ViewType.Legend && t != ViewType.Schedule; })
                        .OrderByDescending(v => { var o = v.GetBoxOutline(); return (o.MaximumPoint.X - o.MinimumPoint.X) * (o.MaximumPoint.Y - o.MinimumPoint.Y); }).FirstOrDefault();
                    object Describe(ViewSheet s)
                    {
                        var main = Main(s);
                        var vps = Vps(s).Select(v =>
                        {
                            var o = v.GetBoxOutline(); var vw = doc.GetElement(v.ViewId) as View;
                            return new { view = vw?.Name, view_type = vw?.ViewType.ToString(), viewport_type = doc.GetElement(v.GetTypeId())?.Name, main = main != null && v.Id == main.Id,
                                         min_mm = new[] { Math.Round(o.MinimumPoint.X * Mm, 1), Math.Round(o.MinimumPoint.Y * Mm, 1) }, max_mm = new[] { Math.Round(o.MaximumPoint.X * Mm, 1), Math.Round(o.MaximumPoint.Y * Mm, 1) } };
                        }).ToList();
                        var ann = main == null ? null : new FilteredElementCollector(doc, main.ViewId).WhereElementIsNotElementType().ToElements()
                            .Where(e => e.Category != null && e.Category.CategoryType == CategoryType.Annotation && e.OwnerViewId == main.ViewId)
                            .GroupBy(e => $"{e.Category.Name} | {(e as FamilyInstance)?.Symbol?.FamilyName ?? (doc.GetElement(e.GetTypeId()) as ElementType)?.FamilyName}")
                            .Select(g => $"{g.Key}: {g.Count()}").OrderBy(x => x).ToList();
                        var onSheet = new FilteredElementCollector(doc, s.Id).WhereElementIsNotElementType().ToElements()
                            .Where(e => e.Category != null && e.OwnerViewId == s.Id && !(e is Viewport) && e.Category.Id.Value != (long)BuiltInCategory.OST_TitleBlocks)
                            .GroupBy(e => $"{e.Category.Name} | {(e as FamilyInstance)?.Symbol?.FamilyName ?? (doc.GetElement(e.GetTypeId()) as ElementType)?.FamilyName} | {doc.GetElement(e.GetTypeId())?.Name}")
                            .Select(g => $"{g.Key}: {g.Count()}").OrderBy(x => x).ToList();
                        return new { sheet = s.SheetNumber, name = s.Name, viewports = vps, main_view_annotation = ann, sheet_annotation = onSheet };
                    }
                    var targets = Args.Strings(a, "target_sheets").Select(Sheet).ToList();
                    if (targets.Count == 0) return Describe(src);

                    var map = (a?["view_map"] as JsonObject)?.ToDictionary(kv => kv.Key, kv => kv.Value?.ToString() ?? "", StringComparer.OrdinalIgnoreCase) ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    bool removeUnmatched = Args.Bool(a, "remove_unmatched") ?? false, placeMissing = Args.Bool(a, "place_missing") ?? true;
                    var strip = (a?["strip_annotation"] as JsonArray)?.OfType<JsonObject>().Select(o => (cat: Args.Str(o, "category"), fam: Args.Str(o, "family"), txt: Args.Str(o, "text"), where: Args.Str(o, "where") ?? "both")).ToList() ?? new List<(string, string, string, string)>();
                    var report = new JsonArray();
                    List<string> revit = null;
                    try
                    {
                        revit = BuildTools.Tx.Run(doc, "MCP: copy sheet layout", () =>
                        {
                            var srcVps = Vps(src); var srcMain = Main(src);
                            var allViews = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate).ToList();
                            foreach (var t in targets)
                            {
                                var row = new JsonObject { ["sheet"] = t.SheetNumber }; var done = new JsonArray();
                                var tMain = Main(t);
                                // positions are taken relative to each sheet's title block (top-right corner): the plan and elevation sheets
                                // of one project can have their title blocks at different sheet coordinates
                                // and the sheets' title blocks can differ in height: anchor a viewport in the top half to the top-right corner,
                                // one in the bottom half to the bottom-right corner
                                BoundingBoxXYZ Tb(ViewSheet s) => new FilteredElementCollector(doc, s.Id).OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsNotElementType().FirstOrDefault()?.get_BoundingBox(s);
                                var sTb = Tb(src); var tTb = Tb(t);
                                XYZ ShiftFor(Viewport from)
                                {
                                    if (sTb == null || tTb == null) return XYZ.Zero;
                                    bool top = from.GetBoxCenter().Y > (sTb.Min.Y + sTb.Max.Y) / 2;
                                    return top ? new XYZ(tTb.Max.X - sTb.Max.X, tTb.Max.Y - sTb.Max.Y, 0) : new XYZ(tTb.Max.X - sTb.Max.X, tTb.Min.Y - sTb.Min.Y, 0);
                                }
                                var matched = new HashSet<ElementId>();
                                void Put(Viewport from, Viewport to)
                                {
                                    if (to.GetTypeId() != from.GetTypeId()) try { to.ChangeTypeId(from.GetTypeId()); } catch { }
                                    doc.Regenerate();
                                    // same top-left corner as on the source
                                    var fo = from.GetBoxOutline(); var too = to.GetBoxOutline();
                                    to.SetBoxCenter(to.GetBoxCenter() + new XYZ(fo.MinimumPoint.X - too.MinimumPoint.X, fo.MaximumPoint.Y - too.MaximumPoint.Y, 0) + ShiftFor(from));
                                    matched.Add(to.Id);
                                    done.Add($"{(doc.GetElement(to.ViewId) as View)?.Name}: moved/typed like {(doc.GetElement(from.ViewId) as View)?.Name}");
                                }
                                if (srcMain != null && tMain != null) { matched.Add(tMain.Id); if (tMain.GetTypeId() != srcMain.GetTypeId()) try { tMain.ChangeTypeId(srcMain.GetTypeId()); } catch { } }
                                foreach (var sv in srcVps.Where(v => srcMain == null || v.Id != srcMain.Id))
                                {
                                    string sName = (doc.GetElement(sv.ViewId) as View)?.Name ?? "";
                                    string want = map.TryGetValue(sName, out var mapped) ? mapped : sName;
                                    var tv = Vps(t).FirstOrDefault(v => (doc.GetElement(v.ViewId) as View)?.Name.Equals(want, cmp) == true);
                                    if (tv == null && placeMissing)
                                    {
                                        var view = allViews.FirstOrDefault(v => v.Name.Equals(want, cmp));
                                        if (view != null && Viewport.CanAddViewToSheet(doc, t.Id, view.Id)) { tv = Viewport.Create(doc, t.Id, view.Id, sv.GetBoxCenter() + ShiftFor(sv)); doc.Regenerate(); }
                                        else { done.Add($"{want}: not on the sheet and cannot be placed"); continue; }
                                    }
                                    if (tv != null) Put(sv, tv);
                                }
                                if (removeUnmatched)
                                    foreach (var v in Vps(t).Where(v => !matched.Contains(v.Id)).ToList())
                                    {
                                        var vt = (doc.GetElement(v.ViewId) as View)?.ViewType;
                                        if (vt != ViewType.Legend && vt != ViewType.Schedule) continue;
                                        done.Add($"{(doc.GetElement(v.ViewId) as View)?.Name}: removed from the sheet (view kept)");
                                        doc.Delete(v.Id);
                                    }
                                if (strip.Count > 0)
                                    // in the main view and on the sheet itself (notes lists and keynote leaders are often drawn on the sheet)
                                    foreach (var owner in new[] { tMain?.ViewId, t.Id }.Where(i => i != null))
                                    {
                                        var del = new FilteredElementCollector(doc, owner).WhereElementIsNotElementType().ToElements()
                                            .Where(e => e.Category != null && e.OwnerViewId == owner && !(e is Viewport) && strip.Any(s => e.Category.Name.Equals(s.cat ?? "", cmp)
                                                && (s.where.Equals("both", cmp) || (s.where.Equals("sheet", cmp) == (owner == t.Id)))
                                                && (s.fam == null || ((e as FamilyInstance)?.Symbol?.FamilyName ?? (doc.GetElement(e.GetTypeId()) as ElementType)?.FamilyName ?? "").Equals(s.fam, cmp)
                                                    || (doc.GetElement(e.GetTypeId())?.Name ?? "").Equals(s.fam, cmp))
                                                // text: only notes whose text matches (e.g. "^\d+$" = the numbered keynotes, not the building names)
                                                && (s.txt == null || (e is TextNote tn && Regex.IsMatch(tn.Text.Trim(), s.txt)))))
                                            .Select(e => e.Id).ToList();
                                        if (del.Count > 0)
                                        {
                                            var what = del.Select(i => doc.GetElement(i)).Select(e => e is TextNote tn ? $"\"{tn.Text.Trim()}\"" : e.Category.Name).GroupBy(x => x).Select(g => g.Count() > 1 ? $"{g.Key} x{g.Count()}" : g.Key);
                                            done.Add($"{del.Count} removed from the {(owner == t.Id ? "sheet" : "view")}: {string.Join(", ", what.Take(25))}");
                                            doc.Delete(del);
                                        }
                                    }
                                row["done"] = done; report.Add(row);
                            }
                            if (dry) throw new DryRunDone();
                        });
                    }
                    catch (DryRunDone) { }
                    return new { dry_run = dry, source = src.SheetNumber, targets = report, revit, undo = dry ? "Nothing changed (dry run)." : "One undo step in Revit. Not saved." };
                }
            };

            // 1.54.0: facade_glazing. The BREEAM view-out glazing % the way Mihai draws it: the facade is the building's whole face on an
            // elevation (party wall to party wall), cut into one band per floor from that level to the next; the glass is EVERY glazed
            // opening on that face in the band (shopfronts of other rooms, set-back curtain walls), whatever room is behind it.
            yield return new RevitTool
            {
                Name = "facade_glazing",
                Write = true,
                Description = "Glazing % of a facade, per floor and in total, drawn on an elevation: each floor's band = the facade's full width (party wall to party wall, found from the external walls of every room on those floors that face the view) x that level to the next one up; " +
                              "glass = every window, glazed door and glazed curtain panel on the face (from front_offset_mm in front of to setback_mm behind the facade line, so set-back glazing counts and internal partitions don't), clipped to the band, union area. " +
                              "Draws the bands (solid red) and the openings (blue) with 'facade m2 / glass m2 = %' per floor and a whole-facade total; clears this tool's and view_out_zones' earlier mark-up in the view. dry_run (default true). One undo step. Does not save.",
                InputSchema = Schema(
                    ("elevation_view_id", S("integer", "The elevation view"), true),
                    ("levels", Arr("string", "Floors to assess, bottom up (level names); each band runs to the next level above in the model"), true),
                    ("top_level", S("string", "Level the top band runs to (default the next level above the last floor)"), false),
                    ("setback_mm", S("number", "Glazing up to this far behind the facade line counts (default 4000)"), false),
                    ("front_offset_mm", S("number", "...and this far in front of it (default 1000)"), false),
                    ("min_pct", S("number", "Pass mark (default 20)"), false),
                    ("from_regions", S("boolean", "Count the bands and glass regions as they are drawn (after a person corrected them) instead of finding them; only the labels are redrawn"), false),
                    ("openings", S("boolean", "Blue = each window / glazed door / curtain panel's whole opening, frame included (BREEAM 'window/opening'), instead of the glass panes only"), false),
                    ("keep_bands", S("boolean", "Keep the facade band regions already drawn (hand-corrected), one per level bottom up; redraw only the blue and the labels"), false),
                    ("dry_run", S("boolean", "Do it, report, undo (default true)"), false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    var cmp = StringComparison.OrdinalIgnoreCase;
                    bool dry = Args.Bool(a, "dry_run") ?? true;
                    var ev = doc.GetElement(new ElementId(Args.Long(a, "elevation_view_id") ?? -1)) as View ?? throw new ArgumentException("No such view.");
                    double setback = (Args.Dbl(a, "setback_mm") ?? 4000) / Mm, front = (Args.Dbl(a, "front_offset_mm") ?? 1000) / Mm, minPct = Args.Dbl(a, "min_pct") ?? 20;
                    var allLevels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).ToList();
                    var floorNames = Args.Strings(a, "levels");
                    var floors = floorNames.Select(n => allLevels.FirstOrDefault(l => l.Name.Equals(n, cmp)) ?? throw new ArgumentException($"No level \"{n}\".")).OrderBy(l => l.Elevation).ToList();
                    var topLevel = Args.Str(a, "top_level") is string tl ? allLevels.FirstOrDefault(l => l.Name.Equals(tl, cmp)) : null;
                    var vd = ev.ViewDirection; var eo = ev.Origin; var right = ev.RightDirection;
                    XYZ EF(XYZ p) => p - vd.Multiply((p - eo).DotProduct(vd));
                    var phase = doc.GetElement(ev.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId() ?? ElementId.InvalidElementId) as Phase;
                    var rows = new JsonArray(); var notes = new List<string>();
                    double totF = 0, totG = 0;
                    List<string> revit = null;
                    try
                    {
                        revit = BuildTools.Tx.Run(doc, "MCP: facade glazing", () =>
                        {
                            var text = TextType(doc, Hea01Text, 2.5);
                            var tGlaze = SolidRegionType(doc, "BG Hea01 Blue - window opening", new Color(0, 112, 192));
                            var frts = new FilteredElementCollector(doc).OfClass(typeof(FilledRegionType)).Cast<FilledRegionType>().ToList();
                            var tBand = frts.FirstOrDefault(x => x.Name == "BG Hea01 Facade Band") ?? (FilledRegionType)frts[0].Duplicate("BG Hea01 Facade Band");
                            tBand.ForegroundPatternId = ElementId.InvalidElementId; tBand.BackgroundPatternId = ElementId.InvalidElementId; tBand.IsMasking = false;
                            var bandLine = LineStyle(doc, "BG Hea01 Facade Band", new Color(255, 0, 0), 6);
                            if (Args.Bool(a, "from_regions") == true)
                            {
                                // the person has corrected the regions by hand: count what is drawn. Bands = "BG Hea01 Facade Band" regions,
                                // glass = "BG Hea01 Blue - window opening" regions; each blue counts in the band holding its centre; areas are
                                // Revit's own region areas. Only the labels are redrawn.
                                double A(FilledRegion fr) => fr.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED)?.AsDouble() ?? 0;
                                var regs = new FilteredElementCollector(doc, ev.Id).OfClass(typeof(FilledRegion)).Cast<FilledRegion>().ToList();
                                (double u0, double u1, double z0, double z1) Ext(Element e)
                                {
                                    var b = e.get_BoundingBox(ev);
                                    var cs = new[] { b.Min, b.Max, new XYZ(b.Min.X, b.Max.Y, b.Min.Z), new XYZ(b.Max.X, b.Min.Y, b.Max.Z) }.Select(p => b.Transform.OfPoint(p)).ToList();
                                    return (cs.Min(p => p.DotProduct(right)), cs.Max(p => p.DotProduct(right)), cs.Min(p => p.Z), cs.Max(p => p.Z));
                                }
                                var bands = regs.Where(r => r.GetTypeId() == tBand.Id).Select(r => (r, e: Ext(r))).OrderBy(x => x.e.z0).ToList();
                                var blues = regs.Where(r => r.GetTypeId() == tGlaze.Id).Select(r => (r, e: Ext(r))).ToList();
                                var others = regs.Where(r => r.GetTypeId() != tBand.Id && r.GetTypeId() != tGlaze.Id).GroupBy(r => doc.GetElement(r.GetTypeId())?.Name).Select(g => $"{g.Count()} x \"{g.Key}\"").ToList();
                                if (others.Count > 0) notes.Add("Other filled regions in the view, not counted: " + string.Join(", ", others));
                                var oldText = new FilteredElementCollector(doc, ev.Id).OfClass(typeof(TextNote)).Where(t => t.GetTypeId() == text.Id).Select(t => t.Id).ToList();
                                if (oldText.Count > 0) doc.Delete(oldText);
                                double ft2r = 0.09290304, zTopR = double.MinValue, uMid = 0;
                                var used = new HashSet<long>();
                                for (int k = 0; k < bands.Count; k++)
                                {
                                    var (br, be) = bands[k];
                                    var mine = blues.Where(x => !used.Contains(x.r.Id.Value)).Where(x =>
                                    {
                                        double cu = (x.e.u0 + x.e.u1) / 2, cz = (x.e.z0 + x.e.z1) / 2;
                                        return cu >= be.u0 && cu <= be.u1 && cz >= be.z0 && cz <= be.z1;
                                    }).ToList();
                                    foreach (var x in mine) used.Add(x.r.Id.Value);
                                    double fa = A(br), ga = mine.Sum(x => A(x.r)), pct = fa > 0 ? 100 * ga / fa : 0;
                                    totF += fa; totG += ga; zTopR = Math.Max(zTopR, be.z1); uMid = (be.u0 + be.u1) / 2;
                                    string nm = k < floors.Count ? floors[k].Name : $"Band {k + 1}";
                                    var at = EF(eo + right * (uMid - eo.DotProduct(right)) + XYZ.BasisZ * ((be.z0 + be.z1) / 2 - eo.Z));
                                    TextNote.Create(doc, ev.Id, at, $"{nm}\nfacade {fa * ft2r:0.0} m² / glass {ga * ft2r:0.0} m²\n= {pct:0}% - {(pct >= minPct ? "PASS" : "FAIL")}",
                                        new TextNoteOptions(text.Id) { HorizontalAlignment = HorizontalTextAlignment.Center });
                                    rows.Add(new JsonObject { ["floor"] = nm, ["facade_m2"] = Math.Round(fa * ft2r, 2), ["glass_m2"] = Math.Round(ga * ft2r, 2), ["pct"] = Math.Round(pct, 1), ["pass"] = pct >= minPct, ["glass_regions"] = mine.Count, ["band_id"] = br.Id.Value });
                                }
                                int stray = blues.Count(x => !used.Contains(x.r.Id.Value));
                                if (stray > 0) notes.Add($"{stray} blue region(s) outside every band, not counted.");
                                if (bands.Count > 0)
                                {
                                    double tpr = totF > 0 ? 100 * totG / totF : 0;
                                    var atT = EF(eo + right * (uMid - eo.DotProduct(right)) + XYZ.BasisZ * (zTopR + 1500 / Mm - eo.Z));
                                    TextNote.Create(doc, ev.Id, atT, $"WHOLE FACADE: facade {totF * ft2r:0.0} m² / glass {totG * ft2r:0.0} m² = {tpr:0}% - {(tpr >= minPct ? "PASS" : "FAIL")} (≥{minPct:0}%)",
                                        new TextNoteOptions(text.Id) { HorizontalAlignment = HorizontalTextAlignment.Center });
                                }
                                if (dry) throw new DryRunDone();
                                return;
                            }
                            bool keepBands = Args.Bool(a, "keep_bands") == true;
                            var oldBand = frts.FirstOrDefault(x => x.Name == "BG Hea01 Elevation Band");
                            var keptBands = new List<(double u0, double u1, double z0, double z1)>();
                            if (keepBands)
                            {
                                // the person's hand-corrected bands stay; only the blue and the labels are redrawn
                                foreach (var r in new FilteredElementCollector(doc, ev.Id).OfClass(typeof(FilledRegion)).Cast<FilledRegion>().Where(r => r.GetTypeId() == tBand.Id))
                                {
                                    var b = r.get_BoundingBox(ev);
                                    var cs = new[] { b.Min, b.Max, new XYZ(b.Min.X, b.Max.Y, b.Min.Z), new XYZ(b.Max.X, b.Min.Y, b.Max.Z) }.Select(p => b.Transform.OfPoint(p)).ToList();
                                    keptBands.Add((cs.Min(p => p.DotProduct(right)), cs.Max(p => p.DotProduct(right)), cs.Min(p => p.Z), cs.Max(p => p.Z)));
                                }
                                keptBands = keptBands.OrderBy(x => x.z0).ToList();
                                if (keptBands.Count != floors.Count) throw new InvalidOperationException($"keep_bands: {keptBands.Count} band regions in the view but {floors.Count} levels given.");
                            }
                            var clear = new FilteredElementCollector(doc, ev.Id).WhereElementIsNotElementType().ToElements()
                                .Where(e => (e is FilledRegion fr && ((!keepBands && fr.GetTypeId() == tBand.Id) || fr.GetTypeId() == tGlaze.Id || (oldBand != null && fr.GetTypeId() == oldBand.Id))) || (e is TextNote tn && tn.GetTypeId() == text.Id))
                                .Select(e => e.Id).ToList();
                            if (clear.Count > 0) doc.Delete(clear);
                            bool wholeOpenings = Args.Bool(a, "openings") == true;

                            // facade line and width: external room boundary segments facing the view, every room on the floors assessed
                            double dFront = double.MinValue, u0 = double.MaxValue, u1 = double.MinValue;
                            var floorFront = new Dictionary<long, double>();
                            var rooms = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>()
                                .Where(r => r.Area > 0 && floors.Any(f => f.Id == r.LevelId) && (phase == null || r.get_Parameter(BuiltInParameter.ROOM_PHASE)?.AsElementId() == phase.Id)).ToList();
                            foreach (var room in rooms)
                            {
                                double zt = room.get_BoundingBox(null).Min.Z + 1000 / Mm;
                                foreach (var ring in room.GetBoundarySegments(new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish }) ?? new List<IList<BoundarySegment>>())
                                    foreach (var s in ring)
                                    {
                                        var c = s.GetCurve(); XYZ pa = c.GetEndPoint(0), pb = c.GetEndPoint(1);
                                        var dir = new XYZ(pb.X - pa.X, pb.Y - pa.Y, 0); if (dir.GetLength() < 1000 / Mm) continue; dir = dir.Normalize();
                                        var nrm = new XYZ(-dir.Y, dir.X, 0); if (nrm.DotProduct(vd) < 0) nrm = -nrm;
                                        if (nrm.DotProduct(vd) < 0.95) continue;
                                        var mid = (pa + pb) / 2;
                                        XYZ P(double mm) => new XYZ(mid.X + nrm.X * mm / Mm, mid.Y + nrm.Y * mm / Mm, zt);
                                        if (!room.IsPointInRoom(P(-300))) continue; // the room must be behind this edge
                                        if (new[] { 400.0, 800.0, 1500.0, 3000.0, 6000.0 }.Any(mm => doc.GetRoomAtPoint(P(mm), phase) != null)) continue; // a room in front: not the facade
                                        dFront = Math.Max(dFront, mid.DotProduct(vd));
                                        // each floor has its own facade line (Mount Row rear: GF projects, the floors above step back behind terraces)
                                        floorFront[room.LevelId.Value] = Math.Max(floorFront.TryGetValue(room.LevelId.Value, out var ff) ? ff : double.MinValue, mid.DotProduct(vd));
                                        foreach (var p in new[] { pa, pb }) { double u = p.DotProduct(right); u0 = Math.Min(u0, u); u1 = Math.Max(u1, u); }
                                    }
                            }
                            if (dFront == double.MinValue) throw new InvalidOperationException("No external room edge faces this elevation on those floors.");
                            // party wall to party wall: rooms stop at the party walls' inner faces; carry the band out over the party walls
                            // (walls square to the facade, near either end, reaching the front) to their outer faces
                            {
                                double reach = 1500 / Mm; double nu0 = u0, nu1 = u1;
                                foreach (var w in new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>())
                                {
                                    if (!(w.Location is LocationCurve lc) || !(lc.Curve is Line ln)) continue;
                                    if (Math.Abs(ln.Direction.DotProduct(vd)) < 0.95) continue;
                                    var wb = w.get_BoundingBox(null); if (wb == null) continue;
                                    if (wb.Max.Z < rooms.Min(r => r.get_BoundingBox(null).Min.Z) || wb.Min.Z > rooms.Max(r => r.get_BoundingBox(null).Max.Z)) continue;
                                    var cs = new[] { wb.Min, wb.Max, new XYZ(wb.Min.X, wb.Max.Y, 0), new XYZ(wb.Max.X, wb.Min.Y, 0) };
                                    double wu0 = cs.Min(p => p.DotProduct(right)), wu1 = cs.Max(p => p.DotProduct(right)), wd1 = cs.Max(p => p.DotProduct(vd));
                                    if (wd1 < dFront - 1000 / Mm) continue;
                                    if (wu1 <= u0 + 100 / Mm && wu1 >= u0 - 300 / Mm && wu0 >= u0 - reach) nu0 = Math.Min(nu0, wu0);
                                    if (wu0 >= u1 - 100 / Mm && wu0 <= u1 + 300 / Mm && wu1 <= u1 + reach) nu1 = Math.Max(nu1, wu1);
                                }
                                if (nu0 < u0 || nu1 > u1) notes.Add($"Band carried over the party walls: {(u0 - nu0) * Mm:0} mm left, {(nu1 - u1) * Mm:0} mm right.");
                                u0 = nu0; u1 = nu1;
                            }
                            // Level.Elevation is from the elevation base (Mount Row: GF 24,490 mm) while geometry is in internal coordinates
                            // (GF doors at about 0): take the offset from a room on an assessed level (its bottom less its base offset)
                            double dz = 0;
                            var r0 = rooms.FirstOrDefault();
                            if (r0 != null)
                            {
                                var lv0 = (Level)doc.GetElement(r0.LevelId);
                                dz = r0.get_BoundingBox(null).Min.Z - (r0.get_Parameter(BuiltInParameter.ROOM_LOWER_OFFSET)?.AsDouble() ?? 0) - lv0.Elevation;
                            }

                            // openings on the face
                            var cats = new[] { BuiltInCategory.OST_Windows, BuiltInCategory.OST_Doors, BuiltInCategory.OST_CurtainWallPanels };
                            var cands = new List<(double u0, double u1, double z0, double z1, string what, double dmin, double dmax)>();
                            double dBack = floorFront.Count > 0 ? floorFront.Values.Min() : dFront;
                            foreach (var e in new FilteredElementCollector(doc).WherePasses(new ElementMulticategoryFilter(cats.ToList())).WhereElementIsNotElementType().ToElements())
                            {
                                string what = $"{e.Id.Value} {e.Category?.Name}: {(e as FamilyInstance)?.Symbol?.FamilyName} {e.Name}".Trim();
                                string all = what + " " + (doc.GetElement(e.GetTypeId())?.Name ?? "");
                                if (Rooflight.IsMatch(all)) continue;
                                var cat = (BuiltInCategory)e.Category.Id.Value;
                                bool glassName = Regex.IsMatch(all, "glass|glaz|vision", RegexOptions.IgnoreCase);
                                var bb = e.get_BoundingBox(null); if (bb == null) continue;
                                // quick reject on depth before the geometry walk
                                var bc = new[] { bb.Min, bb.Max, new XYZ(bb.Min.X, bb.Max.Y, 0), new XYZ(bb.Max.X, bb.Min.Y, 0) }.Select(p => p.DotProduct(vd)).ToList();
                                if (bc.Max() < dBack - setback || bc.Min() > dFront + front) continue;
                                if (cat != BuiltInCategory.OST_Windows && !glassName && (NotGlazing.IsMatch(all) || GlassBoxes(doc, e).Count == 0)) continue;
                                var pts = SolidPoints(e); if (pts.Count == 0) continue;
                                double dmax = pts.Max(p => p.DotProduct(vd)), dmin = pts.Min(p => p.DotProduct(vd));
                                if (dmax < dBack - setback || dmin > dFront + front) continue;
                                double pu0 = pts.Min(p => p.DotProduct(right)), pu1 = pts.Max(p => p.DotProduct(right));
                                // glazing square to the facade (internal screens, side returns) shows edge-on as a thin strip: not on this face
                                if (pu1 - pu0 < dmax - dmin) continue;
                                // blue = the glass itself, pane by pane (the element's outline overshot: frames, thresholds and tracks below the
                                // floor, sliding-door rails); an element with no glass material keeps its outline
                                // openings: true = the whole opening, frame included (BREEAM's "window/opening"); clipped to the band later,
                                // so thresholds and tracks below the floor fall away (Mihai 03.12.26: panes only read 34% on Mount Row 1F)
                                var panes = wholeOpenings ? new List<BoundingBoxXYZ>() : GlassBoxes(doc, e);
                                if (panes.Count == 0) { cands.Add((pu0, pu1, pts.Min(p => p.Z), pts.Max(p => p.Z), what, dmin, dmax)); continue; }
                                foreach (var g in panes)
                                {
                                    var gc = new[] { g.Min, g.Max, new XYZ(g.Min.X, g.Max.Y, g.Min.Z), new XYZ(g.Max.X, g.Min.Y, g.Min.Z) };
                                    double gu0 = gc.Min(p => p.DotProduct(right)), gu1 = gc.Max(p => p.DotProduct(right));
                                    if (gu1 - gu0 < 25 / Mm) continue; // a pane seen edge-on
                                    cands.Add((gu0, gu1, g.Min.Z, g.Max.Z, what, dmin, dmax));
                                }
                            }

                            XYZ Pt(double u, double z) { var q = eo + right * (u - eo.DotProduct(right)); return EF(new XYZ(q.X, q.Y, z)); }
                            CurveLoop Box(double ua, double ub, double za, double zb)
                            {
                                var c4 = new[] { Pt(ua, za), Pt(ub, za), Pt(ub, zb), Pt(ua, zb) };
                                return CurveLoop.Create(Enumerable.Range(0, 4).Select(k => (Curve)Line.CreateBound(c4[k], c4[(k + 1) % 4])).ToList());
                            }
                            double ft2 = 0.09290304, zTop = double.MinValue;
                            for (int f = 0; f < floors.Count; f++)
                            {
                                var lv = floors[f];
                                var next = f + 1 < floors.Count ? floors[f + 1] : (topLevel ?? allLevels.FirstOrDefault(l => l.Elevation > lv.Elevation + 1));
                                if (next == null) { notes.Add($"{lv.Name}: no level above"); continue; }
                                double za = lv.Elevation + dz, zb = next.Elevation + dz;
                                double bu0 = u0, bu1 = u1;
                                if (keepBands) { (bu0, bu1, za, zb) = keptBands[f]; }
                                zTop = Math.Max(zTop, zb);
                                double fFront = floorFront.TryGetValue(lv.Id.Value, out var lf) ? lf : dFront;
                                var onFace = cands.Where(c => c.dmax >= fFront - setback && c.dmin <= fFront + front).ToList();
                                var rects = onFace.Where(c => c.u1 > bu0 && c.u0 < bu1 && c.z1 > za && c.z0 < zb)
                                    .Select(c => (Math.Max(c.u0, bu0), Math.Min(c.u1, bu1), Math.Max(c.z0, za), Math.Min(c.z1, zb))).Where(r => r.Item2 - r.Item1 > 25 / Mm && r.Item4 - r.Item3 > 25 / Mm).ToList();
                                double fa = (bu1 - bu0) * (zb - za), ga = UnionArea(rects);
                                totF += fa; totG += ga;
                                if (!keepBands)
                                {
                                    var band = FilledRegion.Create(doc, tBand.Id, ev.Id, new List<CurveLoop> { Box(u0, u1, za, zb) });
                                    if (FilledRegion.IsValidLineStyleIdForFilledRegion(doc, bandLine.Id)) band.SetLineStyleId(bandLine.Id);
                                    ev.SetElementOverrides(band.Id, new OverrideGraphicSettings().SetSurfaceTransparency(100));
                                }
                                foreach (var r in rects)
                                {
                                    var bl = FilledRegion.Create(doc, tGlaze.Id, ev.Id, new List<CurveLoop> { Box(r.Item1, r.Item2, r.Item3, r.Item4) });
                                    ev.SetElementOverrides(bl.Id, new OverrideGraphicSettings().SetSurfaceTransparency(50));
                                }
                                double pct = fa > 0 ? 100 * ga / fa : 0;
                                string gw = wholeOpenings ? "openings" : "glass";
                                TextNote.Create(doc, ev.Id, Pt((bu0 + bu1) / 2, (za + zb) / 2), $"{lv.Name}\nfacade {fa * ft2:0.0} m² / {gw} {ga * ft2:0.0} m²\n= {pct:0}% - {(pct >= minPct ? "PASS" : "FAIL")}",
                                    new TextNoteOptions(text.Id) { HorizontalAlignment = HorizontalTextAlignment.Center });
                                rows.Add(new JsonObject
                                {
                                    ["floor"] = lv.Name, ["to_level"] = next.Name, ["width_m"] = Math.Round((bu1 - bu0) * Mm / 1000, 2), ["height_m"] = Math.Round((zb - za) * Mm / 1000, 2),
                                    ["facade_m2"] = Math.Round(fa * ft2, 2), ["glass_m2"] = Math.Round(ga * ft2, 2), ["pct"] = Math.Round(pct, 1), ["pass"] = pct >= minPct,
                                    ["openings"] = onFace.Count(c => c.u1 > u0 && c.u0 < u1 && c.z1 > za && c.z0 < zb),
                                });
                            }
                            double tp = totF > 0 ? 100 * totG / totF : 0;
                            TextNote.Create(doc, ev.Id, Pt((u0 + u1) / 2, zTop + 1500 / Mm), $"WHOLE FACADE: facade {totF * ft2:0.0} m² / {(wholeOpenings ? "openings" : "glass")} {totG * ft2:0.0} m² = {tp:0}% - {(tp >= minPct ? "PASS" : "FAIL")} (≥{minPct:0}%)",
                                new TextNoteOptions(text.Id) { HorizontalAlignment = HorizontalTextAlignment.Center });
                            if (dry) throw new DryRunDone();
                        });
                    }
                    catch (DryRunDone) { }
                    double tot = totF > 0 ? 100 * totG / totF : 0;
                    return new { dry_run = dry, elevation = ev.Name, floors = rows, facade_m2 = Math.Round(totF * 0.09290304, 2), glass_m2 = Math.Round(totG * 0.09290304, 2), pct = Math.Round(tot, 1), notes, revit, undo = dry ? "Nothing changed (dry run)." : "One undo step in Revit. Not saved." };
                }
            };

            yield return new RevitTool
            {
                Name = "view_out_zones",
                Write = true,
                Description = "BREEAM Hea 01 view out on plans. For each { room_id, view_id }: finds the room's external walls (no room beyond), measures each wall's glazing % (glazed area of windows, glazed doors and glazed/empty curtain panels within clear_height_mm of the floor, over length x clear height), " +
                              "draws green = within zone_depth_mm (7 m) of a wall with >= min_glazing_pct (20%), green 'T1.0' = deeper area that passes the depth table (BS 8206-2 Table 1: depth_table [[max depth m, % glazing], ...]), red = fails; greys the other rooms on the level; tags each zone with area and status, labels each external wall with its glazing %, dimensions the 7 m offset. " +
                              "Returns per floor NIA (room area), compliant area and %, per wall glazing and the depth check; csv_folder also writes them as CSV. draw: false only reports. replace (default true) clears this tool's earlier drawing in those views. dry_run (default true). One undo step. Does not save.",
                InputSchema = Schema(
                    ("rooms", new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "object" }, ["description"] = "[{ room_id, view_id, floor? (name for the tables) }]" }, true),
                    ("clear_height_mm", S("number", "Floor to ceiling used for the wall area and the glazing band (default 2525)"), false),
                    ("min_glazing_pct", S("number", "Glazing a wall needs for the 7 m zone (default 20)"), false),
                    ("zone_depth_mm", S("number", "Zone depth from a passing wall (default 7000)"), false),
                    ("depth_table", new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" } }, ["description"] = "Room depth check: [[max depth m, minimum glazing %], ...] (default BS 8206-2 Table 1: [[8,20],[11,25],[14,30],[999,35]])" }, false),
                    ("search_mm", S("number", "How far outside the room line glazing is looked for (default 1200)"), false),
                    ("side_tolerance_mm", S("number", "Segments facing the same way within this distance of one line are one side, one 'surrounding wall' (default 1000)"), false),
                    ("facades", new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "object" }, ["description"] = "Facade glazing measured on elevations (facade_glazing): [{ elevation_view_id, name, pct?, pct_by_level? {level name: %}, setback_mm? }]; sides facing it and short returns within its depth take that %" }, false),
                    ("draw", S("boolean", "Draw zones, grey areas, tags, labels and dimensions (default true)"), false),
                    ("grey_others", S("boolean", "Grey the other rooms on the level (default true)"), false),
                    ("dimensions", S("integer", "7 m dimensions per floor (default 2)"), false),
                    ("verify_grid_mm", S("number", "Independent check: sample the room on this grid (e.g. 200), class each point by its distance to the glazed walls and compare with the drawn zones; reports mismatches (default 0 = off)"), false),
                    ("zones_from_glazed_only",S("boolean", "Only walls with glass of their own throw a 7 m / Table 1 zone; blank returns keep their facade % on the label only (default true, as BG precedents)"), false),
                    ("text_size_mm", S("number", "Tag text size on paper (default 2.5)"), false),
                    ("csv_folder", S("string", "Write walls.csv, zones.csv and depth-check.csv here"), false),
                    ("elevation_views", Arr("integer", "Elevation views to mark: each external wall facing the view gets a dashed band floor to clear height, labelled floor, wall, glazing %"), false),
                    ("replace", S("boolean", "Clear this tool's earlier drawing in those views first (default true)"), false),
                    ("dry_run", S("boolean", "Do it, report, undo (default true)"), false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    bool dry = Args.Bool(a, "dry_run") ?? true, draw = Args.Bool(a, "draw") ?? true, grey = Args.Bool(a, "grey_others") ?? true, replace = Args.Bool(a, "replace") ?? true;
                    double H = (Args.Dbl(a, "clear_height_mm") ?? 2525) / Mm, minPct = Args.Dbl(a, "min_glazing_pct") ?? 20, D = (Args.Dbl(a, "zone_depth_mm") ?? 7000) / Mm, search = (Args.Dbl(a, "search_mm") ?? 1200) / Mm;
                    int nDims = Args.Int(a, "dimensions", 2);
                    double sideTol = (Args.Dbl(a, "side_tolerance_mm") ?? 1000) / Mm;
                    var facadeArgs = (a?["facades"] as JsonArray)?.OfType<JsonObject>().ToList() ?? new List<JsonObject>();
                    double textMm = Args.Dbl(a, "text_size_mm") ?? 2.5;
                    bool glassOnly = Args.Bool(a, "zones_from_glazed_only") ?? true;
                    double verifyGrid = Args.Dbl(a, "verify_grid_mm") ?? 0;
                    var table = (a?["depth_table"] as JsonArray)?.OfType<JsonArray>().Select(r => (depth: (double)r[0], pct: (double)r[1])).OrderBy(r => r.depth).ToList();
                    if (table == null || table.Count == 0) table = new List<(double, double)> { (8, 20), (11, 25), (14, 30), (999, 35) };
                    double Required(double depthM) => table.FirstOrDefault(r => depthM <= r.depth + 1e-9).pct is double p && p > 0 ? p : table.Last().pct;
                    var asks = (a?["rooms"] as JsonArray)?.OfType<JsonObject>().ToList() ?? new List<JsonObject>();
                    if (asks.Count == 0) throw new ArgumentException("Give rooms: [{ room_id, view_id }].");

                    var floors = new JsonArray(); var notes = new List<string>();
                    var facade = new Dictionary<long, (double wall, double win, XYZ top)>();
                    var facadeJson = new JsonArray();
                    var wallCsv = new StringBuilder("floor,wall,element_id,length_m,wall_area_m2,glazed_m2,glazing_pct,head_height_m,result\n");
                    var zoneCsv = new StringBuilder("floor,nia_m2,within_7m_m2,table_1_m2,fail_m2,compliant_m2,compliant_pct\n");
                    var depthCsv = new StringBuilder("floor,wall,room_depth_m,head_height_m,glazing_pct,required_pct,result\n");
                    double totNia = 0, totOk = 0;
                    List<string> revit = null;
                    try
                    {
                        revit = BuildTools.Tx.Run(doc, "MCP: Hea 01 view out zones", () =>
                        {
                            var tGreen = SolidRegionType(doc, "BG Hea01 Green - within 7m", new Color(0, 176, 80));
                            var tT1 = SolidRegionType(doc, "BG Hea01 Green - Table 1.0", new Color(146, 208, 80));
                            var tRed = SolidRegionType(doc, "BG Hea01 Red - fails", new Color(255, 0, 0));
                            var tGrey = SolidRegionType(doc, "BG Hea01 Grey - excluded", new Color(160, 160, 160));
                            var ourTypes = new HashSet<ElementId> { tGreen.Id, tT1.Id, tRed.Id, tGrey.Id };
                            var text = TextType(doc, Hea01Text, textMm);
                            var dimLine = LineStyle(doc, Hea01Line, new Color(0, 112, 192), 1);
                            // elevation mark-up: outline-only bands with a dashed red edge, cleared once per run
                            var elevs = Args.Numbers(a, "elevation_views").Select(d => doc.GetElement(new ElementId((long)d)) as View).Where(v => v != null).ToList();
                            FilledRegionType tBand = null; GraphicsStyle bandLine = null;
                            var tGlaze = SolidRegionType(doc, "BG Hea01 Blue - window opening", new Color(0, 112, 192));
                            if (elevs.Count > 0)
                            {
                                var frts = new FilteredElementCollector(doc).OfClass(typeof(FilledRegionType)).Cast<FilledRegionType>().ToList();
                                tBand = frts.FirstOrDefault(x => x.Name == "BG Hea01 Elevation Band") ?? (FilledRegionType)frts[0].Duplicate("BG Hea01 Elevation Band");
                                tBand.ForegroundPatternId = ElementId.InvalidElementId; tBand.BackgroundPatternId = ElementId.InvalidElementId; tBand.IsMasking = false;
                                bandLine = LineStyle(doc, "BG Hea01 Elevation Band", new Color(255, 0, 0), 3);
                                var dash = new FilteredElementCollector(doc).OfClass(typeof(LinePatternElement)).Cast<LinePatternElement>().FirstOrDefault(p => p.Name.Equals("Dash", StringComparison.OrdinalIgnoreCase));
                                var cat = doc.Settings.Categories.get_Item(BuiltInCategory.OST_Lines).SubCategories.Cast<Category>().First(c => c.Name == "BG Hea01 Elevation Band");
                                if (dash != null) cat.SetLinePatternId(dash.Id, GraphicsStyleType.Projection);
                                if (replace)
                                    foreach (var ev in elevs)
                                    {
                                        var old = new FilteredElementCollector(doc, ev.Id).WhereElementIsNotElementType().ToElements()
                                            .Where(e => (e is FilledRegion fr && (fr.GetTypeId() == tBand.Id || fr.GetTypeId() == tGlaze.Id)) || (e is TextNote tn && tn.GetTypeId() == text.Id)).Select(e => e.Id).ToList();
                                        if (old.Count > 0) doc.Delete(old);
                                    }
                            }

                            foreach (var ask in asks)
                            {
                                var room = doc.GetElement(new ElementId(Args.Long(ask, "room_id") ?? -1)) as Room;
                                var view = doc.GetElement(new ElementId(Args.Long(ask, "view_id") ?? -1)) as View;
                                if (room == null || view == null) { notes.Add($"{ask.ToJsonString()}: room or view not found"); continue; }
                                string floor = Args.Str(ask, "floor") ?? room.Level?.Name ?? view.Name;
                                var n = view.ViewDirection; var o = view.Origin;
                                XYZ Flat(XYZ p) => p - n.Multiply((p - o).DotProduct(n));
                                var phase = doc.GetElement(view.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId() ?? ElementId.InvalidElementId) as Phase;

                                if (replace)
                                {
                                    var old = new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType().ToElements()
                                        .Where(e => (e is FilledRegion fr && ourTypes.Contains(fr.GetTypeId()))
                                                    || (e is TextNote tn && tn.GetTypeId() == text.Id)
                                                    || (e is DetailCurve dc && dc.LineStyle?.Id == dimLine.Id))
                                        .Select(e => e.Id).ToList();
                                    if (old.Count > 0) doc.Delete(old);
                                }

                                var rbb = room.get_BoundingBox(null);
                                double zf = rbb.Min.Z, zt = zf + 1000 / Mm;
                                var outline = RoomOutline(doc, room, tGreen.Id, view, Flat, notes, $"{floor} room {room.Number}");
                                if (outline == null) { notes.Add($"{floor}: room not placed"); continue; }
                                var roomSolid = Extrude(outline);
                                var outlinePts = outline.SelectMany(l => l.Select(c => c.GetEndPoint(0))).ToList();

                                // 1. external segments
                                var ext = new List<(XYZ a, XYZ b, XYZ dir, XYZ inward, ElementId el, double len)>();
                                foreach (var ring in room.GetBoundarySegments(new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish }))
                                    foreach (var s in ring)
                                    {
                                        var c = s.GetCurve();
                                        XYZ pa = Flat(c.GetEndPoint(0)), pb = Flat(c.GetEndPoint(1));
                                        double len = pa.DistanceTo(pb);
                                        if (len < 300 / Mm) continue;
                                        var dir = (pb - pa).Normalize(); var perp = new XYZ(-dir.Y, dir.X, 0); var mid = (pa + pb) / 2;
                                        XYZ At(XYZ p, XYZ d, double mm) => new XYZ(p.X + d.X * mm / Mm, p.Y + d.Y * mm / Mm, zt);
                                        XYZ inward = room.IsPointInRoom(At(mid, perp, 300)) ? perp : room.IsPointInRoom(At(mid, -perp, 300)) ? -perp : null;
                                        if (inward == null) continue;
                                        // any room beyond (another, or this one again past a column casing or across a stair void) means it is not
                                        // an external wall. Looked for up to 12 m out: a room-separation box round a void (Mount Row GF feature stair)
                                        // has no room just beyond it but floor plate again a few metres on, and read as a 0% "facade".
                                        bool roomBeyond = new[] { 400.0, 800.0, 1500.0, 3000.0, 5000.0, 8000.0, 12000.0 }.Any(mm => doc.GetRoomAtPoint(At(mid, -inward, mm), phase) != null);
                                        if (roomBeyond) continue;
                                        ext.Add((pa, pb, dir, inward, s.ElementId, len));
                                    }

                                // 2. window/opening area per segment, the BREEAM way (RFO 2014 Hea 01 criterion 5: the window/opening >= 20% of the
                                // "surrounding wall area" = the internal wall the window is in, including the window; BG Bonhill Street: facade length x
                                // floor-to-ceiling height, window area = window sizes). So each window, glazed door and glazed curtain panel counts at
                                // its whole opening (its outline on the facade, frame included), clipped to the wall band floor to clear height, and the
                                // union of those rectangles over the band area is the %. The same rectangles are drawn blue on the elevations.
                                // Not counted: rooflights (no view out), solid / clad / spandrel panels; doors and panels only when glazed (glass in the
                                // name or a glass material) - "Glass_Panel-12mm_Thickness Solid" doors are glass, so the name test looks for glass first.
                                var cats = new[] { BuiltInCategory.OST_Windows, BuiltInCategory.OST_Doors, BuiltInCategory.OST_CurtainWallPanels };
                                double far = Math.Max(search, 3000 / Mm);
                                var box = new Outline(new XYZ(rbb.Min.X - far - 1, rbb.Min.Y - far - 1, zf - 1), new XYZ(rbb.Max.X + far + 1, rbb.Max.Y + far + 1, zf + H + 1));
                                var cands = new List<(List<XYZ> pts, long id, string what)>();
                                foreach (var e in new FilteredElementCollector(doc).WherePasses(new ElementMulticategoryFilter(cats.ToList())).WhereElementIsNotElementType()
                                             .WherePasses(new BoundingBoxIntersectsFilter(box)).ToElements())
                                {
                                    string what = $"{e.Category?.Name}: {(e as FamilyInstance)?.Symbol?.FamilyName} {e.Name}".Trim();
                                    string all = what + " " + (doc.GetElement(e.GetTypeId())?.Name ?? "");
                                    if (Rooflight.IsMatch(all)) continue;
                                    var cat = (BuiltInCategory)e.Category.Id.Value;
                                    bool glassName = Regex.IsMatch(all, "glass|glaz|vision", RegexOptions.IgnoreCase);
                                    if (cat != BuiltInCategory.OST_Windows && !glassName && (NotGlazing.IsMatch(all) || GlassBoxes(doc, e).Count == 0)) continue;
                                    var pts = SolidPoints(e);
                                    if (pts.Count == 0 && e.get_BoundingBox(null) is BoundingBoxXYZ bb) pts = new List<XYZ> { bb.Min, bb.Max, new XYZ(bb.Min.X, bb.Max.Y, bb.Min.Z), new XYZ(bb.Max.X, bb.Min.Y, bb.Max.Z) };
                                    if (pts.Count > 0) cands.Add((pts, e.Id.Value, what));
                                }
                                var segInfo = new List<(int i, double glazed, double head)>();
                                var segSources = new List<HashSet<string>>();
                                var segRects = new List<List<(double u0, double u1, double z0, double z1)>>();
                                for (int i = 0; i < ext.Count; i++)
                                {
                                    var (pa, pb, dir, inward, el, len) = ext[i];
                                    // a room separation line has no wall in it: the glazing is further out, look up to 3 m beyond it
                                    double reach = doc.GetElement(el)?.Category?.Id.Value == (long)BuiltInCategory.OST_RoomSeparationLines ? far : search;
                                    var rects = new List<(double, double, double, double)>(); segRects.Add(rects);
                                    var srcs = new HashSet<string>(); segSources.Add(srcs);
                                    double head = 0;
                                    foreach (var (pts, cid, cwhat) in cands)
                                    {
                                        double umin = double.MaxValue, umax = double.MinValue, omin = double.MaxValue, omax = double.MinValue, zmin = double.MaxValue, zmax = double.MinValue;
                                        foreach (var p in pts)
                                        {
                                            var d = new XYZ(p.X - pa.X, p.Y - pa.Y, 0);
                                            double u = d.DotProduct(dir), off = -d.DotProduct(inward);
                                            umin = Math.Min(umin, u); umax = Math.Max(umax, u); omin = Math.Min(omin, off); omax = Math.Max(omax, off);
                                            zmin = Math.Min(zmin, p.Z - zf); zmax = Math.Max(zmax, p.Z - zf);
                                        }
                                        if (omax < -300 / Mm || omin > reach) continue;
                                        // a window seen edge-on from this wall (narrower along it than it is deep) sits in another wall: the
                                        // window of Mount Row 2F side F gave its return, side D, a false 16%
                                        if (umax - umin < omax - omin) continue;
                                        double u0 = Math.Max(0, umin), u1 = Math.Min(len, umax), z0 = Math.Max(0, zmin), z1 = Math.Min(H, zmax);
                                        if (u1 - u0 < 25 / Mm || z1 - z0 < 25 / Mm) continue;
                                        head = Math.Max(head, zmax);
                                        srcs.Add($"{cid} {cwhat}");
                                        rects.Add((u0, u1, z0, z1));
                                    }
                                    segInfo.Add((i, Math.Min(UnionArea(rects), len * H), head));
                                }

                                // per SIDE, not per Revit wall: the "surrounding wall" is the room's whole wall on that side (BG Bonhill Street: "Side A =
                                // facade length x H", windows summed; assessor on The Pinnacle: the % "for that room, based on the internal elevation,
                                // floor to ceiling"). Segments facing the same way on (nearly) the same line - a facade broken by piers, a brick end bay,
                                // a small jog - are one side. Wall area = the side's full length (end to end) x clear height; window area = the union of
                                // all its openings in the side's own coordinates. Per-element walls scored the window bays high and the brick bay 0%.
                                var sideOf = new int[ext.Count]; var sides = new List<List<int>>();
                                foreach (var i in Enumerable.Range(0, ext.Count).OrderByDescending(i => ext[i].len))
                                {
                                    var g = ext[i]; var mid = (g.a + g.b) / 2; int found = -1;
                                    for (int k = 0; k < sides.Count && found < 0; k++)
                                    {
                                        var m = ext[sides[k][0]];
                                        if (m.inward.DotProduct(g.inward) > 0.996 && Math.Abs((mid - m.a).DotProduct(m.inward)) < sideTol) found = k;
                                    }
                                    if (found < 0) { sides.Add(new List<int>()); found = sides.Count - 1; }
                                    sides[found].Add(i); sideOf[i] = found;
                                }
                                var sideRects = new List<List<(double u0, double u1, double z0, double z1)>>();
                                var walls = sides.Select((idx, k) =>
                                {
                                    var longest = idx[0]; var w = ext[longest];
                                    var pts = idx.SelectMany(i => new[] { ext[i].a, ext[i].b }).ToList();
                                    double su0 = pts.Min(p => (p - w.a).DotProduct(w.dir)), su1 = pts.Max(p => (p - w.a).DotProduct(w.dir));
                                    double len = su1 - su0;
                                    // openings in side coordinates (u from the side's start)
                                    var rects = new List<(double u0, double u1, double z0, double z1)>();
                                    foreach (var i in idx)
                                    {
                                        double shift = (ext[i].a - w.a).DotProduct(w.dir) - su0; double sgn = ext[i].dir.DotProduct(w.dir) >= 0 ? 1 : -1;
                                        foreach (var r in segRects[i])
                                        {
                                            double a1 = shift + sgn * r.u0, a2 = shift + sgn * r.u1;
                                            rects.Add((Math.Min(a1, a2), Math.Max(a1, a2), r.z0, r.z1));
                                        }
                                    }
                                    sideRects.Add(rects);
                                    double glazed = Math.Min(UnionArea(rects), len * H), head = idx.Max(i => segInfo[i].head);
                                    double pct = len * H > 0 ? 100 * glazed / (len * H) : 0;
                                    double depth = outlinePts.Max(p => (p - w.a).DotProduct(w.inward));
                                    string name = k < 26 ? ((char)('A' + k)).ToString() : $"S{k + 1}";
                                    return new { name = "Side " + name, id = w.el.Value, idx, len, glazed, head, pct, pass = pct >= minPct, longest, depth, req = Required(depth * Mm / 1000), su0, basis = "own wall" };
                                }).ToList();

                                // facades measured on the elevations (facade_glazing: the whole face per floor, level to level) override the
                                // per-side %: a side facing that elevation takes the facade's figure for this floor, and so does a short return
                                // set back within the facade's depth (Mount Row 2F side D, the brick return in the recess beside the rear
                                // terrace, 0% on its own but part of the rear facade at 35%). Party walls run the full depth and keep their own.
                                if (facadeArgs.Count > 0)
                                    walls = walls.Select(w =>
                                    {
                                        var s = ext[w.longest]; var outward = -s.inward;
                                        var pts = w.idx.SelectMany(i => new[] { ext[i].a, ext[i].b }).ToList();
                                        foreach (var fa in facadeArgs)
                                        {
                                            var fev = doc.GetElement(new ElementId(Args.Long(fa, "elevation_view_id") ?? -1)) as View; if (fev == null) continue;
                                            var fvd = fev.ViewDirection;
                                            double? fp = (fa["pct_by_level"] as JsonObject)?[room.Level?.Name ?? ""] is JsonValue jv ? (double)jv : Args.Dbl(fa, "pct");
                                            if (fp == null) continue;
                                            string fname = Args.Str(fa, "name") ?? fev.Name;
                                            // this floor's front line on that facade: the outermost side facing it
                                            var facing = walls.Where(x => (-ext[x.longest].inward).DotProduct(fvd) > 0.7).ToList();
                                            if (facing.Count == 0) continue;
                                            double front = facing.Max(x => x.idx.SelectMany(i => new[] { ext[i].a, ext[i].b }).Max(p => p.DotProduct(fvd)));
                                            double setbackF = (Args.Dbl(fa, "setback_mm") ?? 5000) / Mm;
                                            // facing it is not enough: a 0.46 m nib in the GF party wall 17 m behind the rear facade faced the same
                                            // way, took the rear's 26% and drew a 7 m zone from a blank wall. On the face (within setback) or own glass.
                                            bool faces = outward.DotProduct(fvd) > 0.7 && (w.glazed > 0 || pts.Max(p => p.DotProduct(fvd)) >= front - setbackF);
                                            bool isReturn = Math.Abs(outward.DotProduct(fvd)) < 0.3 && pts.Min(p => p.DotProduct(fvd)) >= front - setbackF && pts.Max(p => p.DotProduct(fvd)) <= front + 100 / Mm;
                                            if (!faces && !isReturn) continue;
                                            double pct2 = fp.Value;
                                            return new { w.name, w.id, w.idx, w.len, w.glazed, w.head, pct = pct2, pass = pct2 >= minPct, w.longest, w.depth, w.req, w.su0, basis = $"{fname}{(isReturn ? " (return)" : "")}" };
                                        }
                                        return w;
                                    }).ToList();

                                // 3-4. zones = everything within the distance of a passing wall (a 7 m offset of the wall line, round at its ends),
                                // not a strip square to the wall: square strips left corners next to a glazed facade red or "T1.0" where the
                                // facade turned into a short blank wall (Mount Row 1F/GF corners). One zone per wall across its whole extent,
                                // from its main face (a facade broken by piers is several segments).
                                Solid Strip(dynamic w, double depth)
                                {
                                    var s = ext[(int)w.longest];
                                    var pts = ((List<int>)w.idx).SelectMany(i => new[] { ext[i].a, ext[i].b }).ToList();
                                    double u0 = pts.Min(p => (p - s.a).DotProduct(s.dir)), u1 = pts.Max(p => (p - s.a).DotProduct(s.dir));
                                    double o0 = Math.Min(0, pts.Min(p => (p - s.a).DotProduct(s.inward)));
                                    var A = s.a + s.dir * u0 + s.inward * o0; var B = s.a + s.dir * u1 + s.inward * o0;
                                    return Stadium(A, B, s.dir, s.inward, depth);
                                }
                                // only walls with glass of their own throw a zone (BG precedents Whittington House / Project Newton draw the 7 m
                                // from the glazed facade line only): a blank return or party-wall nib may carry its facade's % on its label but
                                // gives no view out (Mount Row GF, "there's no window on the party wall")
                                bool Gen(dynamic w) => w.pass && (!glassOnly || w.glazed > 0);
                                Solid near = null;
                                foreach (var w in walls.Where(w => Gen(w))) near = Bool(near, Strip(w, D), BooleanOperationsType.Union);
                                var green = Bool(roomSolid, near, BooleanOperationsType.Intersect);
                                var rest = near == null ? roomSolid : Bool(roomSolid, near, BooleanOperationsType.Difference);
                                Solid deep = null;
                                foreach (var w in walls.Where(w => Gen(w) && w.pct >= w.req)) deep = Bool(deep, Strip(w, w.depth + 200 / Mm), BooleanOperationsType.Union);
                                var t1 = deep == null ? null : Bool(rest, deep, BooleanOperationsType.Intersect);
                                var red = deep == null ? rest : Bool(rest, deep, BooleanOperationsType.Difference);
                                var pGreen = Pieces(green, Flat); var pT1 = Pieces(t1, Flat); var pRed = Pieces(red, Flat);
                                double ft2 = 0.09290304, aG = pGreen.Sum(p => p.area) * ft2, aT = pT1.Sum(p => p.area) * ft2, aR = pRed.Sum(p => p.area) * ft2;
                                double nia = room.Area * ft2, ok = aG + aT, pctOk = nia > 0 ? 100 * Math.Min(ok, nia) / nia : 0;
                                totNia += nia; totOk += Math.Min(ok, nia);

                                // 4b. independent check (verify_grid_mm): sample the room on a grid with Revit's own room test, class each point by its
                                // plain distance to the generating wall lines (green <= 7 m, T1.0 <= that wall's room depth), and compare with the
                                // drawn pieces (point in polygon) and with the boolean areas. Points within two grid steps of a 7 m / depth line or
                                // of a piece edge are left out of the mismatch count (they sit on a boundary). Mihai: "very important, no error".
                                JsonObject verifyJson = null;
                                if (verifyGrid > 0)
                                {
                                    (XYZ A, XYZ B) Line2(dynamic w)
                                    {
                                        var s = ext[(int)w.longest];
                                        var pts = ((List<int>)w.idx).SelectMany(i => new[] { ext[i].a, ext[i].b }).ToList();
                                        double u0 = pts.Min(p => (p - s.a).DotProduct(s.dir)), u1 = pts.Max(p => (p - s.a).DotProduct(s.dir));
                                        double o0 = Math.Min(0, pts.Min(p => (p - s.a).DotProduct(s.inward)));
                                        return (s.a + s.dir * u0 + s.inward * o0, s.a + s.dir * u1 + s.inward * o0);
                                    }
                                    double SegDist(XYZ p, XYZ a, XYZ b)
                                    {
                                        double ax = b.X - a.X, ay = b.Y - a.Y, l2 = ax * ax + ay * ay;
                                        double t = l2 < 1e-12 ? 0 : Math.Max(0, Math.Min(1, ((p.X - a.X) * ax + (p.Y - a.Y) * ay) / l2));
                                        double dx = p.X - (a.X + t * ax), dy = p.Y - (a.Y + t * ay); return Math.Sqrt(dx * dx + dy * dy);
                                    }
                                    bool InRing(List<XYZ> r, double x, double y)
                                    {
                                        bool c = false;
                                        for (int i = 0, j = r.Count - 1; i < r.Count; j = i++)
                                            if ((r[i].Y > y) != (r[j].Y > y) && x < (r[j].X - r[i].X) * (y - r[i].Y) / (r[j].Y - r[i].Y) + r[i].X) c = !c;
                                        return c;
                                    }
                                    double RingEdgeDist(List<XYZ> r, XYZ p) { double m = double.MaxValue; for (int i = 0, j = r.Count - 1; i < r.Count; j = i++) m = Math.Min(m, SegDist(p, r[j], r[i])); return m; }
                                    bool InPieces(List<(List<CurveLoop> loops, double area, List<List<XYZ>> rings)> ps, XYZ p, out double edge)
                                    {
                                        edge = double.MaxValue; bool inside = false;
                                        foreach (var pc in ps)
                                        {
                                            foreach (var r in pc.rings) edge = Math.Min(edge, RingEdgeDist(r, p));
                                            // even-odd over all loops, as a filled region draws them: one face can hold two separate outer loops
                                            // (1F green = Mount Row band + rear band in one face), so "first loop outer, rest holes" is wrong
                                            if (pc.rings.Count(r => InRing(r, p.X, p.Y)) % 2 == 1) inside = true;
                                        }
                                        return inside;
                                    }
                                    var gens = walls.Where(w => Gen(w)).Select(w => (seg: Line2(w), name: (string)w.name)).ToList();
                                    var t1g = walls.Where(w => Gen(w) && w.pct >= w.req).Select(w => (seg: Line2(w), r: (double)w.depth + 200 / Mm)).ToList();
                                    double step = verifyGrid / Mm, tol = 2 * step, zs = zt;
                                    int nIn = 0, nG = 0, nT = 0, nR = 0, bad = 0, skipped2 = 0, gap = 0; double worst = 0; var badPts = new JsonArray();
                                    for (double x = rbb.Min.X + step / 2; x < rbb.Max.X; x += step)
                                        for (double y = rbb.Min.Y + step / 2; y < rbb.Max.Y; y += step)
                                        {
                                            var p = new XYZ(x, y, zs);
                                            if (!room.IsPointInRoom(p)) continue;
                                            nIn++;
                                            double dG = gens.Count == 0 ? double.MaxValue : gens.Min(g => SegDist(p, g.seg.A, g.seg.B));
                                            double mT = t1g.Count == 0 ? double.MinValue : t1g.Max(g => g.r - SegDist(p, g.seg.A, g.seg.B));
                                            char want = dG <= D ? 'G' : mT >= 0 ? 'T' : 'R';
                                            if (want == 'G') nG++; else if (want == 'T') nT++; else nR++;
                                            var fp = Flat(p);
                                            bool inG = InPieces(pGreen, fp, out double eG), inT = InPieces(pT1, fp, out double eT), inR = InPieces(pRed, fp, out double eR);
                                            char got = inG ? 'G' : inT ? 'T' : inR ? 'R' : '-';
                                            double margin = Math.Min(Math.Abs(dG - D), t1g.Count == 0 ? double.MaxValue : Math.Abs(mT));
                                            double edgeMin = Math.Min(eG, Math.Min(eT, eR));
                                            if (got == want) continue;
                                            if (margin < tol || edgeMin < tol) { skipped2++; continue; }
                                            if (got == '-') gap++;
                                            bad++; worst = Math.Max(worst, Math.Min(margin, edgeMin));
                                            if (badPts.Count < 10) badPts.Add(new JsonObject { ["x_mm"] = Math.Round(x * Mm), ["y_mm"] = Math.Round(y * Mm), ["want"] = want.ToString(), ["drawn"] = got.ToString(), ["dist_to_glazed_wall_m"] = Math.Round(dG * Mm / 1000, 2) });
                                        }
                                    double cell = step * step * ft2;
                                    verifyJson = new JsonObject
                                    {
                                        ["grid_mm"] = verifyGrid, ["points_in_room"] = nIn,
                                        ["sampled_within_7m_m2"] = Math.Round(nG * cell, 1), ["sampled_table_1_m2"] = Math.Round(nT * cell, 1), ["sampled_fail_m2"] = Math.Round(nR * cell, 1),
                                        ["drawn_within_7m_m2"] = Math.Round(aG, 1), ["drawn_table_1_m2"] = Math.Round(aT, 1), ["drawn_fail_m2"] = Math.Round(aR, 1),
                                        ["mismatched_points"] = bad, ["of_which_not_drawn"] = gap, ["boundary_points_skipped"] = skipped2,
                                        ["worst_mismatch_depth_mm"] = Math.Round(worst * Mm), ["mismatch_examples"] = badPts,
                                        ["generating_walls"] = new JsonArray(gens.Select(g => (JsonNode)g.name).ToArray()),
                                        ["pieces"] = new JsonArray(new[] { ("G", pGreen), ("T", pT1), ("R", pRed) }.SelectMany(t => t.Item2.Select(pc => (JsonNode)new JsonObject
                                        {
                                            ["kind"] = t.Item1, ["area_m2"] = Math.Round(pc.area * ft2, 1), ["rings"] = pc.rings.Count,
                                            ["ring_points"] = new JsonArray(pc.rings.Select(r => (JsonNode)r.Count).ToArray()),
                                            ["ring_areas_m2"] = new JsonArray(pc.rings.Select(r => { double s2 = 0; for (int i = 0, j = r.Count - 1; i < r.Count; j = i++) s2 += r[j].X * r[i].Y - r[i].X * r[j].Y; return (JsonNode)Math.Round(Math.Abs(s2) / 2 * ft2, 1); }).ToArray()),
                                        })).ToArray())
                                    };
                                }

                                // 5. drawing
                                int drawn = 0, greyed = 0;
                                if (draw)
                                {
                                    void Region(FilledRegionType t, List<CurveLoop> loops, int transparency)
                                    {
                                        var acc = AcceptedLoops(doc, t.Id, view.Id, loops, out _);
                                        // arcs kept from the boolean can meet at a sliver Revit refuses (GF T1.0, 1.57.11): fall back to the polygon
                                        if (acc.Count == 0)
                                            acc = AcceptedLoops(doc, t.Id, view.Id, loops.Select(l => _polyOf.TryGetValue(l, out var pl) ? pl : l).ToList(), out _);
                                        if (acc.Count == 0) { notes.Add($"{floor}: a {t.Name} piece could not be drawn ({_lastLoopError})"); return; }
                                        var fr = FilledRegion.Create(doc, t.Id, view.Id, acc);
                                        view.SetElementOverrides(fr.Id, new OverrideGraphicSettings().SetSurfaceTransparency(transparency));
                                        drawn++;
                                    }
                                    void Tag(List<List<XYZ>> rings, string s) =>
                                        TextNote.Create(doc, view.Id, InsidePoint(rings), s, new TextNoteOptions(text.Id) { HorizontalAlignment = HorizontalTextAlignment.Center });

                                    if (grey)
                                        foreach (var other in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>()
                                                     .Where(r => r.LevelId == room.LevelId && r.Id != room.Id && r.Area > 0
                                                                 && (phase == null || r.get_Parameter(BuiltInParameter.ROOM_PHASE)?.AsElementId() == phase.Id)).ToList())
                                        {
                                            try { var gl = RoomOutline(doc, other, tGrey.Id, view, Flat, null, ""); if (gl != null) { Region(tGrey, gl, 55); greyed++; } }
                                            catch { }
                                        }
                                    foreach (var p in pGreen) { Region(tGreen, p.loops, 55); if (p.area * ft2 >= 1) Tag(p.rings, $"WITHIN 7m\n{p.area * ft2:0.0} m²\nPASS"); }
                                    foreach (var p in pT1) { Region(tT1, p.loops, 55); if (p.area * ft2 >= 1) Tag(p.rings, $"T1.0\n{p.area * ft2:0.0} m²\nPASS"); }
                                    foreach (var p in pRed) { Region(tRed, p.loops, 55); if (p.area * ft2 >= 1) Tag(p.rings, $"{p.area * ft2:0.0} m²\nFAIL"); }

                                    bool InCrop(XYZ p, double halfW)
                                    {
                                        var bb = view.CropBox; var q = bb.Transform.Inverse.OfPoint(p);
                                        return q.X - halfW >= bb.Min.X && q.X + halfW <= bb.Max.X && q.Y >= bb.Min.Y && q.Y <= bb.Max.Y;
                                    }
                                    // label walls of a metre or more, and any with glazing (short blank returns would only clutter the plan)
                                    foreach (var w in walls.Where(w => w.len >= 1000 / Mm || w.glazed > 0))
                                    {
                                        var s = ext[w.longest];
                                        var at = (s.a + s.b) / 2 - s.inward * (900 / Mm);
                                        string lbl = w.basis == "own wall" ? $"{w.name}: {w.pct:0}% glazed - {(w.pass ? "PASS" : "FAIL")}" : $"{w.name}: {w.basis} {w.pct:0}% glazed - {(w.pass ? "PASS" : "FAIL")}";
                                        // outside the crop the annotation crop hides it (Mount Row GF Side F, the entrance): put it just inside the room
                                        double halfW = lbl.Length * 1.1 * view.Scale / 2 / Mm;
                                        if (view.CropBoxActive && !InCrop(at, halfW))
                                            at = (s.a + s.b) / 2 + s.inward * (Math.Abs(s.inward.X) * halfW + 400 / Mm);
                                        TextNote.Create(doc, view.Id, at, lbl, new TextNoteOptions(text.Id) { HorizontalAlignment = HorizontalTextAlignment.Center });
                                    }
                                    foreach (var w in walls.Where(w => w.pass && (!glassOnly || w.glazed > 0)).OrderByDescending(w => w.len).Take(nDims))
                                    {
                                        var s = ext[w.longest];
                                        var p0 = (s.a + s.b) / 2; var p1 = p0 + s.inward * D;
                                        try
                                        {
                                            var dc = doc.Create.NewDetailCurve(view, Line.CreateBound(p0, p1));
                                            dc.LineStyle = dimLine;
                                            var refs = new ReferenceArray();
                                            refs.Append(dc.GeometryCurve.GetEndPointReference(0));
                                            refs.Append(dc.GeometryCurve.GetEndPointReference(1));
                                            var side = s.dir * (400 / Mm);
                                            doc.Create.NewDimension(view, Line.CreateBound(p0 + side, p1 + side), refs);
                                        }
                                        catch (Exception ex) { notes.Add($"{floor}: 7 m dimension: {ex.Message}"); }
                                    }
                                }

                                // elevations: each wall of a metre or more facing the view, as a band floor to clear height
                                foreach (var ev in elevs)
                                {
                                    var en = ev.ViewDirection; var eo = ev.Origin;
                                    XYZ EF(XYZ p) => p - en.Multiply((p - eo).DotProduct(en));
                                    foreach (var w in walls.Where(w => w.len >= 1000 / Mm || w.glazed > 0))
                                    {
                                        var s = ext[w.longest];
                                        if (Math.Abs(s.dir.DotProduct(en)) > 0.15 || (-s.inward).DotProduct(en) < 0.5) continue;
                                        try
                                        {
                                            // per side: the whole wall area (dashed band, full length, floor to clear height) and its openings (blue);
                                            // the label gives wall m2, window m2 and the %, the same numbers the plan zones use
                                            XYZ Q(double u, double z) { var q = s.a + s.dir * (w.su0 + u); return EF(new XYZ(q.X, q.Y, zf + z)); }
                                            CurveLoop Box(double u0, double u1, double z0, double z1)
                                            {
                                                var c4 = new[] { Q(u0, z0), Q(u1, z0), Q(u1, z1), Q(u0, z1) };
                                                return CurveLoop.Create(Enumerable.Range(0, 4).Select(k => (Curve)Line.CreateBound(c4[k], c4[(k + 1) % 4])).ToList());
                                            }
                                            var band = FilledRegion.Create(doc, tBand.Id, ev.Id, new List<CurveLoop> { Box(0, w.len, 0, H) });
                                            if (FilledRegion.IsValidLineStyleIdForFilledRegion(doc, bandLine.Id)) band.SetLineStyleId(bandLine.Id);
                                            ev.SetElementOverrides(band.Id, new OverrideGraphicSettings().SetSurfaceTransparency(100));
                                            foreach (var r in sideRects[walls.IndexOf(w)])
                                            {
                                                var blue = FilledRegion.Create(doc, tGlaze.Id, ev.Id, new List<CurveLoop> { Box(r.u0, r.u1, r.z0, r.z1) });
                                                ev.SetElementOverrides(blue.Id, new OverrideGraphicSettings().SetSurfaceTransparency(50));
                                            }
                                            var mid = s.a + s.dir * (w.su0 + w.len / 2);
                                            // whole facade: every side on this elevation, all floors, added up (window area against the entire facade)
                                            var tot = facade.TryGetValue(ev.Id.Value, out var f0) ? f0 : (wall: 0.0, win: 0.0, top: (XYZ)null);
                                            var topPt = EF(new XYZ(mid.X, mid.Y, zf + H));
                                            facade[ev.Id.Value] = (tot.wall + w.len * H * ft2, tot.win + w.glazed * ft2, tot.top == null || topPt.Z > tot.top.Z ? topPt : tot.top);
                                            TextNote.Create(doc, ev.Id, EF(new XYZ(mid.X, mid.Y, zf + H * 0.55)),
                                                $"{floor} {w.name}\nwall {w.len * H * ft2:0.0} m² / window {w.glazed * ft2:0.0} m²\n= {w.pct:0}% - {(w.pass ? "PASS" : "FAIL")}",
                                                new TextNoteOptions(text.Id) { HorizontalAlignment = HorizontalTextAlignment.Center });
                                        }
                                        catch (Exception ex) { notes.Add($"{floor} {w.name} on {ev.Name}: {ex.Message}"); }
                                    }
                                }

                                var wallsJson = new JsonArray();
                                foreach (var w in walls)
                                {
                                    wallsJson.Add(new JsonObject
                                    {
                                        ["wall"] = w.name, ["element_id"] = w.id, ["length_m"] = Math.Round(w.len * Mm / 1000, 2), ["glazed_m2"] = Math.Round(w.glazed * ft2, 2),
                                        ["glazing_pct"] = Math.Round(w.pct, 1), ["head_m"] = Math.Round(w.head * Mm / 1000, 2), ["pass"] = w.pass,
                                        ["room_depth_m"] = Math.Round(w.depth * Mm / 1000, 2), ["table_required_pct"] = w.req, ["table_pass"] = w.pass && w.pct >= w.req, ["basis"] = w.basis,
                                        ["glass_from"] = new JsonArray(w.idx.SelectMany(i => segSources[i]).Distinct().Take(8).Select(x => (JsonNode)x).ToArray()),
                                    });
                                    wallCsv.AppendLine($"{floor},{w.name},{w.id},{w.len * Mm / 1000:0.00},{w.len * H * ft2:0.00},{w.glazed * ft2:0.00},{w.pct:0.0},{w.head * Mm / 1000:0.00},{(w.pass ? "Passes (>=20%)" : "Fails")}");
                                    if (w.pass) depthCsv.AppendLine($"{floor},{w.name},{w.depth * Mm / 1000:0.00},{w.head * Mm / 1000:0.00},{w.pct:0.0},{w.req:0},{(w.pct >= w.req ? "Pass" : "Fail")}");
                                }
                                zoneCsv.AppendLine($"{floor},{nia:0.00},{aG:0.00},{aT:0.00},{aR:0.00},{ok:0.00},{pctOk:0.0}");
                                floors.Add(new JsonObject
                                {
                                    ["floor"] = floor, ["room"] = $"{room.Number} {room.Name}", ["view"] = view.Name, ["nia_m2"] = Math.Round(nia, 2),
                                    ["within_7m_m2"] = Math.Round(aG, 2), ["table_1_m2"] = Math.Round(aT, 2), ["fail_m2"] = Math.Round(aR, 2),
                                    ["compliant_m2"] = Math.Round(ok, 2), ["compliant_pct"] = Math.Round(pctOk, 1), ["external_walls"] = wallsJson,
                                    ["regions_drawn"] = drawn, ["rooms_greyed"] = greyed, ["verify"] = verifyJson,
                                });
                            }
                            // whole-facade totals, written above each elevation's highest band
                            foreach (var kv in facade)
                            {
                                var ev = (View)doc.GetElement(new ElementId(kv.Key));
                                double fp = kv.Value.wall > 0 ? 100 * kv.Value.win / kv.Value.wall : 0;
                                facadeJson.Add(new JsonObject { ["elevation"] = ev.Name, ["wall_m2"] = Math.Round(kv.Value.wall, 2), ["window_m2"] = Math.Round(kv.Value.win, 2), ["pct"] = Math.Round(fp, 1), ["pass"] = fp >= minPct });
                                try
                                {
                                    TextNote.Create(doc, ev.Id, kv.Value.top + XYZ.BasisZ * (1500 / Mm),
                                        $"WHOLE FACADE (office walls, all floors): wall {kv.Value.wall:0.0} m² / window {kv.Value.win:0.0} m² = {fp:0}% - {(fp >= minPct ? "PASS" : "FAIL")} (≥{minPct:0}%)",
                                        new TextNoteOptions(text.Id) { HorizontalAlignment = HorizontalTextAlignment.Center });
                                }
                                catch (Exception ex) { notes.Add($"facade total on {ev.Name}: {ex.Message}"); }
                            }
                            if (dry) throw new DryRunDone();
                        });
                    }
                    catch (DryRunDone) { }

                    double overall = totNia > 0 ? 100 * totOk / totNia : 0;
                    zoneCsv.AppendLine($"TOTAL,{totNia:0.00},,,,{totOk:0.00},{overall:0.0}");
                    var written = new List<string>();
                    if (Args.Str(a, "csv_folder") is string folder)
                    {
                        Directory.CreateDirectory(folder);
                        foreach (var (nm, sb) in new[] { ("Hea01 walls.csv", wallCsv), ("Hea01 zones.csv", zoneCsv), ("Hea01 depth check.csv", depthCsv) })
                        { var p = Path.Combine(folder, nm); File.WriteAllText(p, sb.ToString(), new UTF8Encoding(true)); written.Add(p); }
                    }
                    return new
                    {
                        dry_run = dry, facades = facadeJson, floors, total_nia_m2 = Math.Round(totNia, 2), total_compliant_m2 = Math.Round(totOk, 2), overall_pct = Math.Round(overall, 1),
                        depth_table = table.Select(t => $"<= {t.depth} m: {t.pct}%").ToList(), csv = written, notes = notes.Take(40).ToList(), revit,
                        undo = dry ? "Nothing changed (dry run)." : "One undo step in Revit. Not saved.",
                    };
                }
            };

            yield return new RevitTool
            {
                Name = "text_table",
                Write = true,
                Description = "Draw a table (or a key) as text and lines in a drafting view or a legend view, made if missing (a legend is made by duplicating any legend), at 1:1 so sizes are paper mm. rows = [[cell, ...], ...]; a cell may start with a swatch: \"#RRGGBB \" solid fill, \"[#RRGGBB] \" outline box, \"~#RRGGBB \" dashed line, \"-#RRGGBB \" line; \"## \" makes it a heading. " +
                              "place_on = [{ sheet_number, x_mm?, y_mm?, in_place_of? }]: the view is put on those sheets (a legend can go on many, a drafting view on one), at x/y (sheet mm, box centre) or in place of the viewport of the view named in_place_of (that viewport is removed, its view kept). " +
                              "Redrawing the same view replaces its contents. dry_run (default true). One undo step. Does not save.",
                InputSchema = Schema(
                    ("view_name", S("string", "Drafting or legend view to draw in (made if missing)"), true),
                    ("kind", S("string", "drafting (default) or legend"), false),
                    ("title", S("string", "Title line above the table"), false),
                    ("rows", new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } }, ["description"] = "Rows of cells; the first row is the header" }, true),
                    ("col_widths_mm", Arr("number", "Column widths on paper (default 30 each)"), false),
                    ("row_height_mm", S("number", "Row height on paper (default 7)"), false),
                    ("text_size_mm", S("number", "Text size (default 2.5)"), false),
                    ("grid", S("boolean", "Draw the table lines (default true)"), false),
                    ("notes", Arr("string", "Lines of text under the table (\"## \" = bold); one item may hold several lines with \\n (1.71.6): one text note per item, so keep a heading and its paragraph as two items, not one per sentence"), false),
                    ("notes_box", S("boolean", "Frame the notes (default false)"), false),
                    ("no_title", S("boolean", "Give the view's viewports a type that shows no title (default false)"), false),
                    ("notes_width_mm", S("number", "Width of the notes frame (default the table width)"), false),
                    ("place_on", new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "object" }, ["description"] = "[{ sheet_number, x_mm?, y_mm?, in_place_of? }]" }, false),
                    ("dry_run", S("boolean", "Do it, report, undo (default true)"), false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    var cmp = StringComparison.OrdinalIgnoreCase;
                    bool dry = Args.Bool(a, "dry_run") ?? true, gridOn = Args.Bool(a, "grid") ?? true;
                    string name = Args.Str(a, "view_name"), kind = Args.Str(a, "kind") ?? "drafting", title = Args.Str(a, "title");
                    var rows = (a?["rows"] as JsonArray)?.OfType<JsonArray>().Select(r => r.Select(c => c?.ToString() ?? "").ToList()).ToList() ?? new List<List<string>>();
                    int cols = rows.Count == 0 ? 0 : rows.Max(r => r.Count);
                    var widths = Args.Numbers(a, "col_widths_mm"); while (widths.Count < cols) widths.Add(30);
                    double rh = Args.Dbl(a, "row_height_mm") ?? 7, ts = Args.Dbl(a, "text_size_mm") ?? 2.5;
                    var places = (a?["place_on"] as JsonArray)?.OfType<JsonObject>().ToList() ?? new List<JsonObject>();
                    var placed = new JsonArray(); var notes = new List<string>(); long viewId = 0; bool made = false;
                    List<string> revit = null;
                    try
                    {
                        revit = BuildTools.Tx.Run(doc, "MCP: text table", () =>
                        {
                            var views = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate).ToList();
                            var view = views.FirstOrDefault(v => v.Name.Equals(name, cmp) && (v.ViewType == ViewType.DraftingView || v.ViewType == ViewType.Legend));
                            if (view == null)
                            {
                                if (kind.Equals("legend", cmp))
                                {
                                    var any = views.FirstOrDefault(v => v.ViewType == ViewType.Legend) ?? throw new InvalidOperationException("The project has no legend view to copy; use kind: drafting.");
                                    view = (View)doc.GetElement(any.Duplicate(ViewDuplicateOption.Duplicate));
                                }
                                else
                                {
                                    var vft = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().First(t => t.ViewFamily == ViewFamily.Drafting);
                                    view = ViewDrafting.Create(doc, vft.Id);
                                }
                                view.Name = name; made = true;
                            }
                            try { view.Scale = 1; } catch { }
                            viewId = view.Id.Value;
                            // replace earlier contents
                            var old = new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType().ToElements()
                                .Where(e => e is TextNote || e is DetailCurve || e is FilledRegion).Select(e => e.Id).ToList();
                            if (old.Count > 0) doc.Delete(old);

                            var text = TextType(doc, $"BG Table Text {ts:0.#}mm", ts);
                            var bold = TextType(doc, $"BG Table Title {ts * 1.4:0.#}mm", ts * 1.4);
                            double mm = 1 / Mm;
                            double totalW = widths.Take(cols).Sum();
                            double y = 0;
                            if (title != null) { TextNote.Create(doc, view.Id, new XYZ(0, 2 * rh * mm, 0), title, bold.Id); }
                            for (int r = 0; r < rows.Count; r++)
                            {
                                double x = 0;
                                for (int c = 0; c < cols; c++)
                                {
                                    string cell = c < rows[r].Count ? rows[r][c] : "";
                                    double tx = x + 1.5;
                                    // swatches (as in the office's legends: a 4:1 sample, then the text):
                                    //   "#RRGGBB text"  solid fill      "[#RRGGBB] text"  outline box      "~#RRGGBB text"  dashed line      "-#RRGGBB text"  solid line
                                    // a cell starting "## " is a heading (bold)
                                    var m = Regex.Match(cell, "^(\\[#|~#|-#|#)([0-9A-Fa-f]{6})\\]?\\s*(.*)$", RegexOptions.Singleline);
                                    bool heading = cell.StartsWith("## ");
                                    if (heading) cell = cell.Substring(3);
                                    if (m.Success)
                                    {
                                        string kindS = m.Groups[1].Value, hex = m.Groups[2].Value.ToUpperInvariant();
                                        var col = new Color(Convert.ToByte(hex.Substring(0, 2), 16), Convert.ToByte(hex.Substring(2, 2), 16), Convert.ToByte(hex.Substring(4, 2), 16));
                                        double s = Math.Min(rh - 2.4, 5), sw = 4 * s, sx = x + 1.5, sy = y - rh / 2 - s / 2;
                                        var pts = new[] { new XYZ(sx, sy, 0), new XYZ(sx + sw, sy, 0), new XYZ(sx + sw, sy + s, 0), new XYZ(sx, sy + s, 0) }.Select(p => p * mm).ToList();
                                        var loop = CurveLoop.Create(Enumerable.Range(0, 4).Select(i => (Curve)Line.CreateBound(pts[i], pts[(i + 1) % 4])).ToList());
                                        if (kindS == "#") FilledRegion.Create(doc, SolidRegionType(doc, "BG Swatch " + hex, col).Id, view.Id, new List<CurveLoop> { loop });
                                        else if (kindS == "[#")
                                        {
                                            var frts = new FilteredElementCollector(doc).OfClass(typeof(FilledRegionType)).Cast<FilledRegionType>().ToList();
                                            var ot = frts.FirstOrDefault(t => t.Name == "BG Swatch Outline") ?? (FilledRegionType)frts[0].Duplicate("BG Swatch Outline");
                                            ot.ForegroundPatternId = ElementId.InvalidElementId; ot.BackgroundPatternId = ElementId.InvalidElementId; ot.IsMasking = false;
                                            var fr = FilledRegion.Create(doc, ot.Id, view.Id, new List<CurveLoop> { loop });
                                            var ls = LineStyle(doc, "BG Swatch Line " + hex, col, 6);
                                            if (FilledRegion.IsValidLineStyleIdForFilledRegion(doc, ls.Id)) fr.SetLineStyleId(ls.Id);
                                        }
                                        else
                                        {
                                            string lsName = (kindS == "~#" ? "BG Swatch Dashed " : "BG Swatch Line ") + hex;
                                            var ls = LineStyle(doc, lsName, col, 5);
                                            if (kindS == "~#")
                                            {
                                                var dash = new FilteredElementCollector(doc).OfClass(typeof(LinePatternElement)).Cast<LinePatternElement>().FirstOrDefault(p => p.Name.Equals("Dash", StringComparison.OrdinalIgnoreCase));
                                                var catL = doc.Settings.Categories.get_Item(BuiltInCategory.OST_Lines).SubCategories.Cast<Category>().First(cc => cc.Name == lsName);
                                                if (dash != null) catL.SetLinePatternId(dash.Id, GraphicsStyleType.Projection);
                                            }
                                            var dl = doc.Create.NewDetailCurve(view, Line.CreateBound(new XYZ(sx, sy + s / 2, 0) * mm, new XYZ(sx + sw, sy + s / 2, 0) * mm));
                                            dl.LineStyle = ls;
                                        }
                                        cell = m.Groups[3].Value; tx = x + 4 + sw;
                                    }
                                    if (cell.Length > 0) TextNote.Create(doc, view.Id, new XYZ(tx * mm, (y - rh / 2 + ts / 2) * mm, 0), cell, (heading ? bold : text).Id);
                                    x += widths[c];
                                }
                                y -= rh;
                            }
                            if (gridOn && rows.Count > 0)
                            {
                                for (int r = 0; r <= rows.Count; r++) doc.Create.NewDetailCurve(view, Line.CreateBound(new XYZ(0, -r * rh * mm, 0), new XYZ(totalW * mm, -r * rh * mm, 0)));
                                double x = 0;
                                for (int c = 0; c <= cols; c++) { doc.Create.NewDetailCurve(view, Line.CreateBound(new XYZ(x * mm, 0, 0), new XYZ(x * mm, -rows.Count * rh * mm, 0))); if (c < cols) x += widths[c]; }
                            }
                            // notes: plain lines under the table (long text that would spill across the columns); notes_box draws a frame
                            // round them, as the office's legends do for "GENERAL NOTES"
                            double ny = y - rh * 0.8; var noteLines = Args.Strings(a, "notes");
                            double top = ny + ts * 1.2;
                            foreach (var line in noteLines)
                            {
                                bool h = line.StartsWith("## ");
                                // 1.71.6: a note may hold several lines ("\n"): one text note, and room left for every line
                                string body = (h ? line.Substring(3) : line).Replace("\r\n", "\r").Replace("\n", "\r");
                                int nLines = body.Split('\r').Length;
                                TextNote.Create(doc, view.Id, new XYZ(1.5 * mm, ny * mm, 0), body, (h ? bold : text).Id);
                                ny -= ts * 2 + ts * 1.85 * (nLines - 1);
                            }
                            if (noteLines.Count > 0 && Args.Bool(a, "notes_box") == true)
                            {
                                double w = Math.Max(totalW, Args.Dbl(a, "notes_width_mm") ?? totalW), bot = ny - ts * 0.4;
                                var bx = new[] { new XYZ(0, top, 0), new XYZ(w, top, 0), new XYZ(w, bot, 0), new XYZ(0, bot, 0) }.Select(p => p * mm).ToList();
                                for (int k = 0; k < 4; k++) doc.Create.NewDetailCurve(view, Line.CreateBound(bx[k], bx[(k + 1) % 4]));
                            }
                            doc.Regenerate();

                            var sheets = new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().ToList();
                            foreach (var p in places)
                            {
                                var sheet = sheets.FirstOrDefault(s => s.SheetNumber.Equals(Args.Str(p, "sheet_number") ?? "", cmp));
                                if (sheet == null) { notes.Add($"{Args.Str(p, "sheet_number")}: no such sheet"); continue; }
                                XYZ at = null;
                                if (Args.Str(p, "in_place_of") is string other)
                                {
                                    var vp = sheet.GetAllViewports().Select(i => doc.GetElement(i) as Viewport)
                                        .FirstOrDefault(v => v != null && (doc.GetElement(v.ViewId) as View)?.Name.Equals(other, cmp) == true);
                                    if (vp != null) { var o = vp.GetBoxOutline(); at = new XYZ(o.MinimumPoint.X, o.MaximumPoint.Y, 0); doc.Delete(vp.Id); }
                                    else notes.Add($"{sheet.SheetNumber}: no viewport of \"{other}\"");
                                }
                                if (at == null && Args.Dbl(p, "x_mm") is double xm && Args.Dbl(p, "y_mm") is double ym) at = new XYZ(xm / Mm, ym / Mm, 0);
                                if (at == null) { notes.Add($"{sheet.SheetNumber}: give x_mm/y_mm or in_place_of"); continue; }
                                // already on this sheet: move it there instead of placing it twice
                                var mine = sheet.GetAllViewports().Select(i => doc.GetElement(i) as Viewport).FirstOrDefault(v => v != null && v.ViewId == view.Id);
                                if (mine != null) { mine.SetBoxCenter(at); placed.Add(new JsonObject { ["sheet"] = sheet.SheetNumber, ["viewport_id"] = mine.Id.Value, ["moved"] = true }); continue; }
                                if (!Viewport.CanAddViewToSheet(doc, sheet.Id, view.Id)) { notes.Add($"{sheet.SheetNumber}: Revit will not put \"{name}\" there (a drafting view goes on one sheet only)"); continue; }
                                var nvp = Viewport.Create(doc, sheet.Id, view.Id, at);
                                doc.Regenerate();
                                // in place of another: its top-left corner where the old one's was
                                if (Args.Str(p, "in_place_of") != null)
                                {
                                    var bo = nvp.GetBoxOutline();
                                    nvp.SetBoxCenter(nvp.GetBoxCenter() + (at - new XYZ(bo.MinimumPoint.X, bo.MaximumPoint.Y, 0)));
                                }
                                placed.Add(new JsonObject { ["sheet"] = sheet.SheetNumber, ["viewport_id"] = nvp.Id.Value });
                            }
                            // legends sit without a viewport title on the office's sheets: give every viewport of this view a no-title type
                            if (Args.Bool(a, "no_title") == true)
                            {
                                var vps = new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>().Where(v => v.ViewId == view.Id).ToList();
                                var noTitle = vps.SelectMany(v => v.GetValidTypes()).Distinct().Select(i => doc.GetElement(i) as ElementType)
                                    .Where(t => t?.get_Parameter(BuiltInParameter.VIEWPORT_ATTR_SHOW_LABEL)?.AsInteger() == 0)
                                    .OrderByDescending(t => Regex.IsMatch(t.Name, "no title|none", RegexOptions.IgnoreCase)).FirstOrDefault();
                                if (noTitle == null) notes.Add("No viewport type without a title in the project: titles left on.");
                                else foreach (var v in vps) v.ChangeTypeId(noTitle.Id);
                            }
                            if (dry) throw new DryRunDone();
                        });
                    }
                    catch (DryRunDone) { }
                    return new { dry_run = dry, view = name, view_id = dry ? (long?)null : viewId, made, rows = rows.Count, placed, notes, revit, undo = dry ? "Nothing changed (dry run)." : "One undo step in Revit. Not saved." };
                }
            };
        }
    }
}
