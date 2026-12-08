// 1.68.0: glass_balustrade. Mihai (1 James St 6F terrace, site photos): "the balustrade should be a glass panel balustrade family".
// The BG template has only a picket railing type and no glass panel baluster family, so this builds one parametric Generic Model
// family ("BG Glass Panel Balustrade <height>x<thickness>": one frameless glass panel, instance Panel Width, Glass material) and
// places a panel per bay along a path: equal panels no wider than panel_max_mm with gap_mm between them, turned to each segment.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;
using BarrGazetas.RevitMcp.Survey;

namespace BarrGazetas.RevitMcp
{
    internal static class GlassBalustradeTools
    {
        private const double Mm = 304.8;

        public static IEnumerable<RevitTool> All()
        {
            yield return new RevitTool
            {
                Name = "glass_balustrade",
                Write = true,
                Description = "A frameless glass panel balustrade as a family: builds (or reuses) the Generic Model family \"BG Glass Panel Balustrade <height>x<thickness>\" " +
                              "(one glass panel; instance parameter Panel Width, type Material) and places one panel per bay along path, equal panels no wider than panel_max_mm " +
                              "with gap_mm between, each turned to its segment, base_offset_mm above the level. Use it for terrace and balcony edges where the template has no glass railing type. " +
                              "dry_run (default true) lists the panels. One undo step.",
                InputSchema = ProbeTools.Schema(
                    ("path", ProbeTools.P("array", "[[x,y], ...] model mm, 2 or more points (the balustrade line, e.g. a survey HANDRAIL polyline)"), true),
                    ("level", ProbeTools.P("string", "Level"), true),
                    ("base_offset_mm", ProbeTools.P("number", "Bottom of the glass above the level (default 0)"), false),
                    ("height_mm", ProbeTools.P("number", "Glass height (default 1100)"), false),
                    ("thickness_mm", ProbeTools.P("number", "Glass thickness (default 15)"), false),
                    ("panel_max_mm", ProbeTools.P("number", "Widest panel (default 1200)"), false),
                    ("gap_mm", ProbeTools.P("number", "Gap between panels (default 20)"), false),
                    ("comments", ProbeTools.P("string", "Comments on every panel"), false),
                    ("dry_run", ProbeTools.P("boolean", "Only list (default true)"), false)),
                Run = (app, a) => Run(app, a),
            };
        }

        private static object Run(UIApplication app, JsonObject a)
        {
            var doc = app?.ActiveUIDocument?.Document ?? throw new InvalidOperationException("No Revit project is open.");
            bool dry = Args.Bool(a, "dry_run") != false;
            double h = Args.Dbl(a, "height_mm") ?? 1100, t = Args.Dbl(a, "thickness_mm") ?? 15, maxW = Args.Dbl(a, "panel_max_mm") ?? 1200, gap = Args.Dbl(a, "gap_mm") ?? 20;
            double baseOff = Args.Dbl(a, "base_offset_mm") ?? 0;
            string comments = Args.Str(a, "comments");
            if (h < 100 || t < 4 || maxW < 200 || gap < 0) throw new ArgumentException("height_mm >= 100, thickness_mm >= 4, panel_max_mm >= 200, gap_mm >= 0");
            var pts = (a["path"] as JsonArray)?.OfType<JsonArray>().Select(p => (X: p[0].GetValue<double>(), Y: p[1].GetValue<double>())).ToList()
                      ?? throw new ArgumentException("path: [[x,y], ...]");
            if (pts.Count < 2) throw new ArgumentException("path needs 2 or more points");
            string levelName = Args.Str(a, "level") ?? throw new ArgumentException("level");
            var level = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().FirstOrDefault(l => l.Name == levelName)
                        ?? throw new ArgumentException($"No level called {levelName}");

            // the panels: per segment, n equal panels with gaps between, none wider than maxW
            var panels = new List<(double X, double Y, double Ang, double W, int Seg)>();
            for (int s = 0; s + 1 < pts.Count; s++)
            {
                double dx = pts[s + 1].X - pts[s].X, dy = pts[s + 1].Y - pts[s].Y, len = Math.Sqrt(dx * dx + dy * dy);
                if (len < 50) continue;
                int n = Math.Max(1, (int)Math.Ceiling((len + gap) / (maxW + gap)));
                double w = (len - (n - 1) * gap) / n, ux = dx / len, uy = dy / len, ang = Math.Atan2(dy, dx);
                for (int k = 0; k < n; k++)
                {
                    double off = k * (w + gap);
                    panels.Add((pts[s].X + ux * off, pts[s].Y + uy * off, ang, w, s));
                }
            }
            string family = $"BG Glass Panel Balustrade {Math.Round(h)}x{Math.Round(t)}";
            var report = new JsonObject
            {
                ["family"] = family, ["panels"] = panels.Count,
                ["widths"] = new JsonArray(panels.GroupBy(p => p.Seg).Select(g => (JsonNode)$"segment {g.Key}: {g.Count()} x {Math.Round(g.First().W)}").ToArray()),
            };
            if (dry) { report["dry_run"] = true; report["next"] = "dry_run false to build/load the family and place the panels"; return report.ToJsonString(); }
            if (doc.IsReadOnly || doc.IsModifiable) throw new InvalidOperationException("The project is read-only or another command is changing it.");

            Family Find() => new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().FirstOrDefault(f => f.Name == family);
            string path = Path.Combine(CallLog.Folder, "families", family + ".rfa");
            if (Find() == null) Build(app, h, t, path);
            var made = new JsonArray();
            using (var tr = new Transaction(doc, "Glass balustrade"))
            {
                tr.Start();
                // loaded inside the transaction, as the other family tools do (outside one LoadFamily returned false under the hub's warning guard)
                var fam = Find();
                if (fam == null && !doc.LoadFamily(path, new LoadOver(), out fam)) fam = Find();
                if (fam == null) throw new InvalidOperationException("Revit would not load " + path);
                var sym = fam.GetFamilySymbolIds().Select(id => doc.GetElement(id)).OfType<FamilySymbol>().First();
                if (!sym.IsActive) { sym.Activate(); doc.Regenerate(); }
                foreach (var p in panels)
                {
                    var at = new XYZ(p.X / Mm, p.Y / Mm, 0);
                    var fi = doc.Create.NewFamilyInstance(at, sym, level, StructuralType.NonStructural);
                    fi.LookupParameter("Panel Width")?.Set(p.W / Mm);
                    fi.get_Parameter(BuiltInParameter.INSTANCE_ELEVATION_PARAM)?.Set(baseOff / Mm);
                    if (comments != null) fi.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(comments);
                    if (Math.Abs(p.Ang) > 1e-9) ElementTransformUtils.RotateElement(doc, fi.Id, Line.CreateBound(at, at + XYZ.BasisZ), p.Ang);
                    made.Add(fi.Id.Value);
                }
                if (tr.Commit() != TransactionStatus.Committed) throw new InvalidOperationException("Revit would not keep the panels");
            }
            report["made"] = made;
            report["undo"] = "One undo step in Revit.";
            return report.ToJsonString();
        }

        private class LoadOver : IFamilyLoadOptions
        {
            public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues) { overwriteParameterValues = true; return true; }
            public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues)
            { source = FamilySource.Family; overwriteParameterValues = true; return true; }
        }

        /// <summary>One frameless glass panel: section thickness x height in the YZ plane at the origin, extruded along +X to Panel Width (instance).</summary>
        private static void Build(UIApplication app, double h, double t, string path)
        {
            var fdoc = app.Application.NewFamilyDocument(ProfileFamilyBuilder.Template(app, "Metric Generic Model.rft"));
            try
            {
                using (var tr = new Transaction(fdoc, "glass panel"))
                {
                    tr.Start();
                    var fm = fdoc.FamilyManager;
                    if (fm.CurrentType == null) fm.NewType("Default");
                    var mat = fm.get_Parameter("Material") ?? fm.AddParameter("Material", GroupTypeId.Materials, SpecTypeId.Reference.Material, false);
                    fm.Set(mat, WindowFamilyBuilder.MaterialNamed(fdoc, "Glass", new Color(190, 220, 230), 70));
                    var wp = fm.AddParameter("Panel Width", GroupTypeId.Geometry, SpecTypeId.Length, true);
                    var hp = fm.AddParameter("Glass Height", GroupTypeId.Geometry, SpecTypeId.Length, false);
                    var tp = fm.AddParameter("Glass Thickness", GroupTypeId.Geometry, SpecTypeId.Length, false);
                    fm.Set(hp, h / Mm); fm.Set(tp, t / Mm);
                    var sp = SketchPlane.Create(fdoc, Plane.CreateByNormalAndOrigin(XYZ.BasisX, XYZ.Zero));
                    double y = t / 2 / Mm, z = h / Mm;
                    var c = new[] { new XYZ(0, -y, 0), new XYZ(0, y, 0), new XYZ(0, y, z), new XYZ(0, -y, z) };
                    var loop = new CurveArray();
                    for (int i = 0; i < 4; i++) loop.Append(Line.CreateBound(c[i], c[(i + 1) % 4]));
                    var prof = new CurveArrArray(); prof.Append(loop);
                    var ex = fdoc.FamilyCreate.NewExtrusion(true, prof, sp, 1000 / Mm);
                    ex.get_Parameter(BuiltInParameter.EXTRUSION_START_PARAM).Set(0);
                    fm.Set(wp, 1000 / Mm);
                    fm.AssociateElementParameterToFamilyParameter(ex.get_Parameter(BuiltInParameter.EXTRUSION_END_PARAM), wp);
                    fm.AssociateElementParameterToFamilyParameter(ex.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM), mat);
                    if (tr.Commit() != TransactionStatus.Committed) throw new InvalidOperationException("Revit would not keep the family");
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                fdoc.SaveAs(path, new SaveAsOptions { OverwriteExistingFile = true });
            }
            finally { fdoc.Close(false); }
        }
    }
}
