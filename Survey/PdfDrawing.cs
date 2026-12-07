// Revit-free. 1.63.0: a vector PDF drawing (planning elevations, plans, sections exported from CAD) turned into a DWG at
// true size, so every tool that reads survey DWGs (dwg_read, dwg_elevation, elevation_index, cad_overlay, Survey to
// Revit) can read it. PdfPig (Apache-2.0) reads the page's vector paths and words; ACadSharp (MIT) writes the DWG.
// A PDF has no layers or units: lines go on layers by colour and pen width, and the size comes from the drawing's
// stated scale (1:100 @ A1) or from two points a known distance apart (calibration), checked against a third.
// The same file is copied into Survey to Revit (keep them the same).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.Tables;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Graphics;

namespace BarrGazetas.RevitMcp.Survey
{
    public sealed class PdfDrawingOptions
    {
        /// <summary>1-based page.</summary>
        public int Page = 1;
        /// <summary>Drawing scale denominator: 100 for 1:100. Real mm = sheet mm x Scale.</summary>
        public double Scale = 100;
        /// <summary>Calibration: two points on the sheet (sheet mm, as Info reports them) and their real distance; overrides Scale.</summary>
        public (double x, double y)? CalA, CalB;
        public double? CalDistanceMm;
        /// <summary>Optional: this sheet point (sheet mm) lands on this real point (mm). Default: sheet origin = 0,0.</summary>
        public (double x, double y)? OriginSheet, OriginReal;
        /// <summary>Optional crop on the sheet [x1, y1, x2, y2] sheet mm: only what is inside (one elevation of a sheet).</summary>
        public double[] Crop;
        public bool Text = true;
        /// <summary>Outlines of filled shapes too (hatches, solid tones); off by default: they swamp an elevation.</summary>
        public bool Fills;
        /// <summary>Straight pieces per Bezier curve.</summary>
        public int CurvePieces = 8;
    }

    public sealed class PdfDrawingResult
    {
        public string Output;
        public string Format;
        public double SheetWidthMm, SheetHeightMm;
        public int Rotation;
        public double MmPerSheetMm;
        public int Lines, Texts, SkippedFills, Duplicates;
        public Dictionary<string, int> Layers = new Dictionary<string, int>();
        public double[] ExtentsMm;
        public List<string> Notes = new List<string>();
    }

    public sealed class PdfWord
    {
        public string Text;
        public double X, Y, HeightMm; // sheet mm, page as displayed (rotation applied), origin bottom-left
    }

    public static class PdfDrawing
    {
        private const double PtToMm = 25.4 / 72.0;

        /// <summary>Page size, rotation, how much vector work there is, scale notes ("1:100", "@ A1") and words with their sheet positions.</summary>
        public static object Info(string pdfPath, int page = 1, string contains = null, int maxWords = 200)
        {
            using (var pdf = PdfDocument.Open(pdfPath))
            {
                var p = pdf.GetPage(page);
                var (w, h, rot) = Size(p);
                var words = Words(p).ToList();
                var scaleNotes = words.Where(x => Regex.IsMatch(x.Text, @"^1:\d+|^@|^A[0-4]$", RegexOptions.IgnoreCase))
                    .Select(x => new { x.Text, at = new[] { Math.Round(x.X, 1), Math.Round(x.Y, 1) } }).Take(30).ToList();
                var shown = (contains == null ? words : words.Where(x => x.Text.IndexOf(contains, StringComparison.OrdinalIgnoreCase) >= 0))
                    .Take(maxWords).Select(x => new { x.Text, at = new[] { Math.Round(x.X, 1), Math.Round(x.Y, 1) }, h = Math.Round(x.HeightMm, 2) }).ToList();
                int stroked = 0, filled = 0, segs = 0;
                foreach (var path in p.Paths)
                {
                    if (path.IsStroked) stroked++; else if (path.IsFilled) filled++;
                    segs += path.Sum(sp => sp.Commands.Count);
                }
                return new
                {
                    pages = pdf.NumberOfPages, page, sheetMm = new[] { Math.Round(w, 1), Math.Round(h, 1) }, rotation = rot,
                    paths = new { stroked, filledOnly = filled, segments = segs },
                    vector = stroked + filled > 0 ? "yes" : "no: a scanned/raster page cannot be converted to lines",
                    scaleNotes, words = shown, wordsTotal = words.Count,
                };
            }
        }

        public static IEnumerable<PdfWord> Words(UglyToad.PdfPig.Content.Page p)
        {
            var (_, _, rot) = Size(p);
            double W = p.Width, H = p.Height;
            foreach (var wd in p.GetWords())
            {
                var bb = wd.BoundingBox;
                var (x, y) = Rot(bb.BottomLeft.X, bb.BottomLeft.Y, W, H, rot);
                double hmm = (wd.Letters.Count > 0 ? wd.Letters.Max(l => l.PointSize) : bb.Height) * PtToMm;
                yield return new PdfWord { Text = wd.Text, X = x * PtToMm, Y = y * PtToMm, HeightMm = hmm };
            }
        }

        /// <summary>
        /// Write the page's lines (and words) to outPath (.dwg, or .dxf) in real millimetres. Never overwrites: a taken
        /// name gets " (2)", " (3)"... If the DWG writer refuses, a DXF is written instead and said so.
        /// </summary>
        public static PdfDrawingResult Convert(string pdfPath, string outPath, PdfDrawingOptions o)
        {
            o = o ?? new PdfDrawingOptions();
            var res = new PdfDrawingResult();
            using (var pdf = PdfDocument.Open(pdfPath))
            {
                var p = pdf.GetPage(o.Page);
                var (w, h, rot) = Size(p);
                res.SheetWidthMm = Math.Round(w, 1); res.SheetHeightMm = Math.Round(h, 1); res.Rotation = rot;
                double W = p.Width, H = p.Height;

                // sheet mm -> real mm
                double k = o.Scale;
                if (o.CalA is (double, double) ca && o.CalB is (double, double) cb && o.CalDistanceMm is double dist)
                {
                    double sheetD = Math.Sqrt((cb.x - ca.x) * (cb.x - ca.x) + (cb.y - ca.y) * (cb.y - ca.y));
                    if (sheetD < 1) throw new ArgumentException("The two calibration points are less than 1 mm apart on the sheet.");
                    k = dist / sheetD;
                    double nearest = new[] { 1, 2, 5, 10, 20, 25, 50, 75, 100, 125, 200, 250, 500, 1000, 1250, 2500 }.OrderBy(s => Math.Abs(s - k)).First();
                    res.Notes.Add($"Calibrated: 1:{k:0.###} (nearest usual scale 1:{nearest}, {Math.Abs(k / nearest - 1) * 100:0.##}% off: a PDF printed 'fit to page' is at no usual scale).");
                }
                res.MmPerSheetMm = k;
                double ox = 0, oy = 0;
                if (o.OriginSheet is (double, double) os && o.OriginReal is (double, double) orl) { ox = orl.x - os.x * k; oy = orl.y - os.y * k; }
                (double, double) Real(double sx, double sy) => (sx * k + ox, sy * k + oy);
                bool InCrop(double sx, double sy) => o.Crop == null || o.Crop.Length < 4 ||
                    (sx >= Math.Min(o.Crop[0], o.Crop[2]) && sx <= Math.Max(o.Crop[0], o.Crop[2]) && sy >= Math.Min(o.Crop[1], o.Crop[3]) && sy <= Math.Max(o.Crop[1], o.Crop[3]));

                var cad = new CadDocument();
                cad.Header.InsUnits = ACadSharp.Types.Units.UnitsType.Millimeters;
                var layers = new Dictionary<string, Layer>();
                Layer LayerFor(string name, (byte r, byte g, byte b) rgb)
                {
                    if (layers.TryGetValue(name, out var l)) return l;
                    l = new Layer(name) { Color = new Color(rgb.r, rgb.g, rgb.b) };
                    cad.Layers.Add(l); layers[name] = l; return l;
                }
                var seen = new HashSet<(long, long, long, long)>();
                double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;

                void Seg(double x1, double y1, double x2, double y2, Layer layer)
                {
                    // x/y here are PDF points in user space: rotate to the page as shown, then sheet mm, then real mm
                    var (a1, b1) = Rot(x1, y1, W, H, rot); var (a2, b2) = Rot(x2, y2, W, H, rot);
                    double s1x = a1 * PtToMm, s1y = b1 * PtToMm, s2x = a2 * PtToMm, s2y = b2 * PtToMm;
                    if (!InCrop(s1x, s1y) || !InCrop(s2x, s2y)) return;
                    var (r1x, r1y) = Real(s1x, s1y); var (r2x, r2y) = Real(s2x, s2y);
                    if (Math.Abs(r1x - r2x) + Math.Abs(r1y - r2y) < 0.5) return;
                    long q(double v) => (long)Math.Round(v * 10);
                    var key = q(r1x) < q(r2x) || (q(r1x) == q(r2x) && q(r1y) <= q(r2y)) ? (q(r1x), q(r1y), q(r2x), q(r2y)) : (q(r2x), q(r2y), q(r1x), q(r1y));
                    if (!seen.Add(key)) { res.Duplicates++; return; }
                    cad.Entities.Add(new Line { StartPoint = new CSMath.XYZ(r1x, r1y, 0), EndPoint = new CSMath.XYZ(r2x, r2y, 0), Layer = layer });
                    res.Lines++;
                    if (!res.Layers.ContainsKey(layer.Name)) res.Layers[layer.Name] = 0;
                    res.Layers[layer.Name]++;
                    minX = Math.Min(minX, Math.Min(r1x, r2x)); maxX = Math.Max(maxX, Math.Max(r1x, r2x));
                    minY = Math.Min(minY, Math.Min(r1y, r2y)); maxY = Math.Max(maxY, Math.Max(r1y, r2y));
                }

                foreach (PdfPath path in p.Paths)
                {
                    if (!path.IsStroked && !(o.Fills && path.IsFilled)) { res.SkippedFills++; continue; }
                    var rgb = Rgb(path.IsStroked ? path.StrokeColor : path.FillColor);
                    string name = path.IsStroked
                        ? $"PDF_{rgb.r:X2}{rgb.g:X2}{rgb.b:X2}_{Math.Round((double)path.LineWidth * PtToMm, 2).ToString("0.00", CultureInfo.InvariantCulture).Replace('.', '-')}"
                        : $"PDF_FILL_{rgb.r:X2}{rgb.g:X2}{rgb.b:X2}";
                    var layer = LayerFor(name, rgb);
                    foreach (var sp in path)
                    {
                        PdfPoint? start = null, cur = null;
                        foreach (var cmd in sp.Commands)
                        {
                            switch (cmd)
                            {
                                case PdfSubpath.Move m: start = cur = m.Location; break;
                                case PdfSubpath.Line ln: Seg(ln.From.X, ln.From.Y, ln.To.X, ln.To.Y, layer); cur = ln.To; break;
                                case PdfSubpath.BezierCurve bz:
                                    {
                                        var pts = bz.ToLines(Math.Max(2, o.CurvePieces)).ToList();
                                        foreach (var l in pts) Seg(l.From.X, l.From.Y, l.To.X, l.To.Y, layer);
                                        cur = bz.EndPoint; break;
                                    }
                                case PdfSubpath.Close _:
                                    if (cur is PdfPoint c && start is PdfPoint s0) Seg(c.X, c.Y, s0.X, s0.Y, layer);
                                    cur = start; break;
                            }
                        }
                    }
                }

                if (o.Text)
                {
                    var tl = LayerFor("PDF_TEXT", (0, 0, 0));
                    foreach (var wd in Words(p))
                    {
                        if (!InCrop(wd.X, wd.Y)) continue;
                        var (rx, ry) = Real(wd.X, wd.Y);
                        cad.Entities.Add(new TextEntity { Value = wd.Text, InsertPoint = new CSMath.XYZ(rx, ry, 0), Height = Math.Max(0.1, wd.HeightMm * 0.7 * k), Layer = tl });
                        res.Texts++;
                    }
                }
                if (res.Lines == 0) res.Notes.Add("No vector lines on this page (or none inside the crop): a scanned PDF cannot be turned into lines.");
                res.ExtentsMm = res.Lines > 0 ? new[] { Math.Round(minX, 1), Math.Round(minY, 1), Math.Round(maxX, 1), Math.Round(maxY, 1) } : null;

                outPath = Free(outPath);
                Directory.CreateDirectory(Path.GetDirectoryName(outPath));
                if (outPath.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase))
                {
                    ACadSharp.IO.DxfWriter.Write(outPath, cad, false); res.Format = "dxf";
                }
                else
                {
                    try
                    {
                        cad.Header.Version = ACadVersion.AC1018;
                        ACadSharp.IO.DwgWriter.Write(outPath, cad);
                        res.Format = "dwg";
                    }
                    catch (Exception ex)
                    {
                        try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
                        outPath = Free(Path.ChangeExtension(outPath, ".dxf"));
                        ACadSharp.IO.DxfWriter.Write(outPath, cad, false); res.Format = "dxf";
                        res.Notes.Add("The DWG writer refused (" + ex.Message + "): wrote a DXF instead; Revit and the tools read it the same way.");
                    }
                }
                res.Output = outPath;
            }
            return res;
        }

        /// <summary>A file name not yet taken: never overwrite.</summary>
        public static string Free(string path)
        {
            if (!File.Exists(path)) return path;
            string dir = Path.GetDirectoryName(path), stem = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
            for (int n = 2; ; n++) { var c = Path.Combine(dir, $"{stem} ({n}){ext}"); if (!File.Exists(c)) return c; }
        }

        /// <summary>
        /// PdfPig already gives the page as displayed: Width/Height, paths and letters have the page's /Rotate applied
        /// (a first version rotated again and the drawing came out turned 90 degrees). Rotation is only reported.
        /// </summary>
        private static (double w, double h, int rot) Size(UglyToad.PdfPig.Content.Page p) =>
            (p.Width * PtToMm, p.Height * PtToMm, ((p.Rotation.Value % 360) + 360) % 360);

        private static (double, double) Rot(double x, double y, double W, double H, int rot) => (x, y);

        private static (byte r, byte g, byte b) Rgb(UglyToad.PdfPig.Graphics.Colors.IColor c)
        {
            if (c == null) return (0, 0, 0);
            try
            {
                var (r, g, b) = c.ToRGBValues();
                return ((byte)Math.Round(r * 255), (byte)Math.Round(g * 255), (byte)Math.Round(b * 255));
            }
            catch { return (0, 0, 0); }
        }
    }
}
