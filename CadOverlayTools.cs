// 1.59.1: cad_overlay. Link any DWG into one view only and place it by matching points (a point of the drawing ->
// the model point it shows), so a person's markup sits on the model to trace. One pair moves it; two pairs also turn
// it in the view's plane (a plan exported from a turned view comes back square to the sheet, the model is not).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using BarrGazetas.RevitMcp.Survey;

namespace BarrGazetas.RevitMcp
{
    internal static partial class SurveyTools
    {
        public static IEnumerable<RevitTool> CadOverlay()
        {
            yield return new RevitTool
            {
                Name = "cad_overlay",
                Write = true,
                Description = "Link a DWG into ONE view (plan, elevation, section, drafting) and place it by matching points: pairs [{dwg: [x, y] drawing mm, model: [x, y, z] model mm}], one pair to move it, two to also turn it in the view's plane. " +
                              "front_mm moves the drawing's plane towards the viewer from the first model point (elevations/sections: keep it small, 10-50: past the elevation marker it is clipped and does not show). Drawn in the foreground.Refuses a drawing that would read mirrored or at another scale. replace: true relinks where the view already has that file. One undo step. " +
                              "Read the drawing's own coordinates first with dwg_read path:... to pick the pairs.",
                InputSchema = Schema(
                    ("path", S("string", "The DWG file"), true),
                    ("view_id", S("integer", "The view to put it in"), true),
                    ("pairs", Arr("object", "[{dwg: [x, y], model: [x, y, z]}], 1 or 2 (not with placement shared)"), false),
                    ("placement", S("string", "shared: place by the project's shared coordinates (a survey in OS/site coordinates once the model is georeferenced; no pairs). Pairs do not work on a drawing far from its origin (OS grid): Revit recentres it"), false),
                    ("front_mm", S("number", "Plane this far towards the viewer from the first model point (default 0: through it)"), false),
                    ("replace", S("boolean", "Relink where the view already has this file (default false)"), false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    string path = Args.Str(a, "path") ?? throw new ArgumentException("Give path.");
                    if (!System.IO.File.Exists(path)) throw new ArgumentException("No such file: " + path);
                    var view = doc.GetElement(new ElementId(Args.Long(a, "view_id") ?? 0)) as View ?? throw new ArgumentException("view_id is not a view.");
                    var pairs = (a?["pairs"] as JsonArray)?.OfType<JsonObject>().Select(p =>
                    {
                        var d = (p["dwg"] as JsonArray).Select(v => (double)v).ToArray();
                        var m = (p["model"] as JsonArray).Select(v => (double)v).ToArray();
                        return (d: new XYZ(d[0] / Mm, d[1] / Mm, 0), m: new XYZ(m[0] / Mm, m[1] / Mm, (m.Length > 2 ? m[2] : 0) / Mm));
                    }).ToList();
                    bool shared = string.Equals(Args.Str(a, "placement"), "shared", StringComparison.OrdinalIgnoreCase);
                    if (!shared && (pairs == null || pairs.Count < 1 || pairs.Count > 2)) throw new ArgumentException("Give one or two pairs.");
                    double front = (Args.Dbl(a, "front_mm") ?? 0) / Mm;
                    bool isPlan = view is ViewPlan;
                    var existing = CadLink.All(doc).Where(i => i.OwnerViewId == view.Id && string.Equals(SafePath(doc, i), path, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (existing.Count > 0 && Args.Bool(a, "replace") != true) throw new ArgumentException($"The view already has this drawing (link {existing[0].Id.Value}); pass replace: true to place it again.");
                    var file = DwgFile.Read(path);
                    long linkId = 0; double turnDeg = 0, scale = 1, residualMm = 0; string problem = null, normalWas = null; bool stoodUp = false, unhid = false;
                    var revit = BuildTools.Tx.Run(doc, "MCP: CAD overlay", () =>
                    {
                        if (existing.Count > 0) doc.Delete(existing.Select(i => i.Id).ToList());
                        var opt = new DWGImportOptions { ThisViewOnly = true, Placement = shared ? ImportPlacement.Shared : ImportPlacement.Centered, Unit = UnitFor(file.MmPerUnit) };
                        if (!doc.Link(path, opt, view, out ElementId id)) throw new InvalidOperationException("Revit would not link " + path);
                        var imp = (ImportInstance)doc.GetElement(id); linkId = id.Value;
                        if (shared)
                        {
                            imp.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set("MCP|cad_overlay shared");
                            var lay = imp.get_Parameter(BuiltInParameter.IMPORT_BACKGROUND);
                            if (lay != null && !lay.IsReadOnly) lay.Set(0);
                            return;
                        }
                        doc.Regenerate();
                        var vd = view.ViewDirection;
                        XYZ Flat(XYZ v) => v - vd.Multiply(v.DotProduct(vd));
                        XYZ At(XYZ d) => imp.GetTotalTransform().OfPoint(d);
                        // 1.59.1: in an elevation/section the link can come in lying flat (its plane horizontal): stand it up
                        // in the view's plane, the drawing's up along the view's up
                        var T0 = imp.GetTotalTransform();
                        normalWas = $"{T0.BasisZ.X:0.###},{T0.BasisZ.Y:0.###},{T0.BasisZ.Z:0.###}";
                        if (Math.Abs(T0.BasisZ.DotProduct(vd)) < 0.999)
                        {
                            var axis = T0.BasisZ.CrossProduct(vd);
                            if (axis.GetLength() > 1e-9)
                            {
                                double tilt = T0.BasisZ.AngleTo(vd);
                                ElementTransformUtils.RotateElement(doc, id, Line.CreateBound(T0.Origin, T0.Origin + axis.Normalize()), tilt);
                                doc.Regenerate();
                                stoodUp = true;
                            }
                        }
                        var T1 = imp.GetTotalTransform();
                        if (T1.BasisY.DotProduct(view.UpDirection) < -0.5)
                        {
                            ElementTransformUtils.RotateElement(doc, id, Line.CreateBound(T1.Origin, T1.Origin + vd), Math.PI);
                            doc.Regenerate();
                        }
                        // the drawing must show in this view: unhide imported drawings here (the view's own setting, never a template)
                        if (imp.Category != null && view.ViewTemplateId == ElementId.InvalidElementId && view.CanCategoryBeHidden(imp.Category.Id) && view.GetCategoryHidden(imp.Category.Id))
                        { view.SetCategoryHidden(imp.Category.Id, false); unhid = true; }
                        // ...and the view-wide "Show imported categories in this view" switch (V/G, Imported Categories tab)
                        if (view.ViewTemplateId == ElementId.InvalidElementId && view.AreImportCategoriesHidden) { view.AreImportCategoriesHidden = false; unhid = true; }
                        if (pairs.Count == 2)
                        {
                            XYZ c = Flat(At(pairs[1].d) - At(pairs[0].d)), m = Flat(pairs[1].m - pairs[0].m);
                            scale = m.GetLength() / Math.Max(1e-9, c.GetLength());
                            if (Math.Abs(scale - 1) > 0.01) { doc.Delete(id); linkId = 0; problem = $"the pairs give a scale of {scale:0.000}, not 1: check them (not placed)"; return; }
                            double ang = Math.Atan2(c.CrossProduct(m).DotProduct(vd), c.DotProduct(m));
                            if (Math.Abs(ang) > Math.PI / 2) { doc.Delete(id); linkId = 0; problem = "the drawing would read mirrored or upside down in this view (not placed)"; return; }
                            if (Math.Abs(ang) > 1e-6)
                            {
                                var p0 = At(pairs[0].d);
                                ElementTransformUtils.RotateElement(doc, id, Line.CreateBound(p0, p0 + vd), ang);
                                turnDeg = ang * 180 / Math.PI;
                                doc.Regenerate();
                            }
                        }
                        var move = Flat(pairs[0].m - At(pairs[0].d));
                        if (move.GetLength() > 1e-9) ElementTransformUtils.MoveElement(doc, id, move);
                        if (!isPlan)
                        {
                            doc.Regenerate();
                            // the drawing's plane: through the first model point, then front_mm towards the viewer
                            double now = (At(pairs[0].d) - pairs[0].m).DotProduct(vd);
                            double by = front - now;
                            if (Math.Abs(by) > 1e-6) ElementTransformUtils.MoveElement(doc, id, vd.Multiply(by));
                        }
                        doc.Regenerate();
                        if (pairs.Count == 2) residualMm = Flat(At(pairs[1].d) - pairs[1].m).GetLength() * Mm;
                        imp.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set("MCP|cad_overlay");
                        // over the model, not under its wall fills (Draw Layer: Foreground)
                        var layer = imp.get_Parameter(BuiltInParameter.IMPORT_BACKGROUND);
                        if (layer != null && !layer.IsReadOnly) layer.Set(0);
                    });
                    return new
                    {
                        link = linkId == 0 ? (long?)null : linkId, view = view.Name, placed = linkId != 0, problem,
                        turnedDeg = Math.Round(turnDeg, 4), scale = Math.Round(scale, 4), secondPairOffMm = Math.Round(residualMm, 1),
                        replaced = existing.Count, stoodUp, normalWas, unhidImports = unhid,
                        hiddenByTemplate = view.ViewTemplateId != ElementId.InvalidElementId ? "the view has a template: if the drawing doesn't show, the template hides imported categories (not changed)" : null, revit,
                        next = "view_image the view to check the lines sit on the model. If the view's template hides imported categories, the drawing won't show: say so rather than changing the template.",
                    };
                }
            };

            // 1.65.0 (1 James St 6F, 2026-12-07): a survey on the OS grid (528 km from the origin) cannot be linked by shared
            // coordinates (Revit drops it) and point pairs miss (Revit recentres it). Write a COPY moved into the model's own
            // frame, then link or build from that copy at its origin.
            yield return new RevitTool
            {
                Name = "dwg_rebase",
                Description = "Write a COPY of a DWG with every model-space entity moved: first by -from (the point that becomes 'to'), then turned by rotate_deg (anticlockwise) about it, then onto 'to'. Coordinates in mm as dwg_read reports them. For an OS-grid survey: from = an OS point, to = where it sits in the model (fit it first), rotate = minus the model's angle to true north. Never overwrites: out must not exist. Changes nothing in Revit.",
                InputSchema = Schema(
                    ("path", S("string", "The DWG to copy"), true),
                    ("out", S("string", "The new DWG (must not exist)"), true),
                    ("from_mm", Arr("number", "[x, y] in the drawing (mm)"), true),
                    ("to_mm", Arr("number", "[x, y] where it goes (mm)"), true),
                    ("rotate_deg", S("number", "Turn about it, anticlockwise (default 0)"), false)),
                Run = (app, a) =>
                {
                    string path = Args.Str(a, "path") ?? throw new ArgumentException("Give path.");
                    string outp = Args.Str(a, "out") ?? throw new ArgumentException("Give out.");
                    if (!System.IO.File.Exists(path)) throw new ArgumentException("No such file: " + path);
                    if (System.IO.File.Exists(outp)) throw new ArgumentException("out exists; never overwritten: " + outp);
                    var f = Args.Numbers(a, "from_mm"); var t = Args.Numbers(a, "to_mm");
                    if (f.Count != 2 || t.Count != 2) throw new ArgumentException("from_mm and to_mm are [x, y].");
                    double k = DwgFile.Read(path).MmPerUnit;
                    var cad = ACadSharp.IO.DwgReader.Read(path);
                    var one = new CSMath.XYZ(1, 1, 1);
                    var T1 = new CSMath.Transform(new CSMath.XYZ(-f[0] / k, -f[1] / k, 0), one, new CSMath.XYZ(0, 0, 0));
                    var T2 = new CSMath.Transform(new CSMath.XYZ(t[0] / k, t[1] / k, 0), one, new CSMath.XYZ(0, 0, (Args.Dbl(a, "rotate_deg") ?? 0) * Math.PI / 180));
                    int moved = 0; var failed = new Dictionary<string, int>();
                    foreach (var e in cad.ModelSpace.Entities.ToList())
                    {
                        try { e.ApplyTransform(T1); e.ApplyTransform(T2); moved++; }
                        catch { string n = e.GetType().Name; failed[n] = failed.TryGetValue(n, out int c) ? c + 1 : 1; }
                    }
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(outp));
                    ACadSharp.IO.DwgWriter.Write(outp, cad);
                    return new { written = outp, moved, failed, mmPerUnit = k, next = "dwg_read path:<out> to check one known point, then link it (cad_overlay) or build from it." };
                }
            };
        }
    }
}

