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

        // bottom faces of a zone solid as (loops, area ft2)
        private static List<(List<CurveLoop> loops, double area, List<List<XYZ>> rings)> Pieces(Solid s, Func<XYZ, XYZ> flat)
        {
            var list = new List<(List<CurveLoop>, double, List<List<XYZ>>)>();
            if (s == null || s.Volume < 1e-6) return list;
            foreach (var f in s.Faces.OfType<PlanarFace>().Where(f => f.FaceNormal.DotProduct(XYZ.BasisZ) < -0.999))
            {
                var loops = f.GetEdgesAsCurveLoops().Select(l => PolyLoop(l, flat, 5 / Mm)).Where(l => l != null).ToList();
                if (loops.Count == 0) continue;
                var rings = loops.OrderByDescending(l => Math.Abs(LoopArea(l))).Select(l => l.Select(c => c.GetEndPoint(0)).ToList()).ToList();
                list.Add((loops, f.Area, rings));
            }
            return list;
        }

        public static IEnumerable<RevitTool> ViewOut()
        {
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
                    ("draw", S("boolean", "Draw zones, grey areas, tags, labels and dimensions (default true)"), false),
                    ("grey_others", S("boolean", "Grey the other rooms on the level (default true)"), false),
                    ("dimensions", S("integer", "7 m dimensions per floor (default 2)"), false),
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
                    double textMm = Args.Dbl(a, "text_size_mm") ?? 2.5;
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
                                    return new { name = "Side " + name, id = w.el.Value, idx, len, glazed, head, pct, pass = pct >= minPct, longest, depth, req = Required(depth * Mm / 1000), su0 };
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
                                Solid near = null;
                                foreach (var w in walls.Where(w => w.pass)) near = Bool(near, Strip(w, D), BooleanOperationsType.Union);
                                var green = Bool(roomSolid, near, BooleanOperationsType.Intersect);
                                var rest = near == null ? roomSolid : Bool(roomSolid, near, BooleanOperationsType.Difference);
                                Solid deep = null;
                                foreach (var w in walls.Where(w => w.pass && w.pct >= w.req)) deep = Bool(deep, Strip(w, w.depth + 200 / Mm), BooleanOperationsType.Union);
                                var t1 = deep == null ? null : Bool(rest, deep, BooleanOperationsType.Intersect);
                                var red = deep == null ? rest : Bool(rest, deep, BooleanOperationsType.Difference);
                                var pGreen = Pieces(green, Flat); var pT1 = Pieces(t1, Flat); var pRed = Pieces(red, Flat);
                                double ft2 = 0.09290304, aG = pGreen.Sum(p => p.area) * ft2, aT = pT1.Sum(p => p.area) * ft2, aR = pRed.Sum(p => p.area) * ft2;
                                double nia = room.Area * ft2, ok = aG + aT, pctOk = nia > 0 ? 100 * Math.Min(ok, nia) / nia : 0;
                                totNia += nia; totOk += Math.Min(ok, nia);

                                // 5. drawing
                                int drawn = 0, greyed = 0;
                                if (draw)
                                {
                                    void Region(FilledRegionType t, List<CurveLoop> loops, int transparency)
                                    {
                                        var acc = AcceptedLoops(doc, t.Id, view.Id, loops, out _);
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

                                    // label walls of a metre or more, and any with glazing (short blank returns would only clutter the plan)
                                    foreach (var w in walls.Where(w => w.len >= 1000 / Mm || w.glazed > 0))
                                    {
                                        var s = ext[w.longest];
                                        var at = (s.a + s.b) / 2 - s.inward * (900 / Mm);
                                        TextNote.Create(doc, view.Id, at, $"{w.name}: {w.pct:0}% glazed - {(w.pass ? "PASS" : "FAIL")}", new TextNoteOptions(text.Id) { HorizontalAlignment = HorizontalTextAlignment.Center });
                                    }
                                    foreach (var w in walls.Where(w => w.pass).OrderByDescending(w => w.len).Take(nDims))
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
                                        ["room_depth_m"] = Math.Round(w.depth * Mm / 1000, 2), ["table_required_pct"] = w.req, ["table_pass"] = w.pass && w.pct >= w.req,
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
                                    ["regions_drawn"] = drawn, ["rooms_greyed"] = greyed,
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
                Description = "Draw a table (or a key) as text and lines in a drafting view or a legend view, made if missing (a legend is made by duplicating any legend), at 1:1 so sizes are paper mm. rows = [[cell, ...], ...]; a cell starting \"#RRGGBB \" gets a colour swatch before its text. " +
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
                    ("notes", Arr("string", "Lines of text under the table"), false),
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
                                    var m = Regex.Match(cell, "^#([0-9A-Fa-f]{6})\\s*(.*)$", RegexOptions.Singleline);
                                    if (m.Success)
                                    {
                                        var hex = m.Groups[1].Value;
                                        var col = new Color(Convert.ToByte(hex.Substring(0, 2), 16), Convert.ToByte(hex.Substring(2, 2), 16), Convert.ToByte(hex.Substring(4, 2), 16));
                                        var st = SolidRegionType(doc, "BG Swatch " + hex.ToUpperInvariant(), col);
                                        double sx = x + 1.5, sy = y - rh + 1.2, s = rh - 2.4;
                                        var pts = new[] { new XYZ(sx, sy, 0), new XYZ(sx + 2 * s, sy, 0), new XYZ(sx + 2 * s, sy + s, 0), new XYZ(sx, sy + s, 0) }.Select(p => p * mm).ToList();
                                        FilledRegion.Create(doc, st.Id, view.Id, new List<CurveLoop> { CurveLoop.Create(Enumerable.Range(0, 4).Select(i => (Curve)Line.CreateBound(pts[i], pts[(i + 1) % 4])).ToList()) });
                                        cell = m.Groups[2].Value; tx = x + 3 + 2 * s;
                                    }
                                    if (cell.Length > 0) TextNote.Create(doc, view.Id, new XYZ(tx * mm, (y - rh / 2 + ts / 2) * mm, 0), cell, text.Id);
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
                            // notes: plain lines under the table (long text that would spill across the columns)
                            double ny = y - rh * 0.8;
                            foreach (var line in Args.Strings(a, "notes")) { TextNote.Create(doc, view.Id, new XYZ(0, ny * mm, 0), line, text.Id); ny -= ts * 2; }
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
