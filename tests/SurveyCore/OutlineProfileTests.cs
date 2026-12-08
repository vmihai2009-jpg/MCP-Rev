// 1.70.0: band profiles traced from the section's own lines and arcs (FACADE-1TO1-PLAN P2).
using System;
using System.Collections.Generic;
using System.Linq;
using BarrGazetas.RevitMcp.Survey;

namespace SurveyCoreTests
{
    internal static class OutlineProfileTests
    {
        public static void Run()
        {
            Console.WriteLine("Band profile from the section's lines and arcs (1.70.0)");
            // a fascia, an ovolo (quarter round, r 100) and a corona, on a wall face at x = 0
            var lines = new List<(Pt, Pt)>
            {
                (new Pt(0, 0), new Pt(0, 2000)),          // the wall face
                (new Pt(0, 1000), new Pt(100, 1000)),     // under the fascia
                (new Pt(100, 1000), new Pt(100, 1100)),   // fascia
                (new Pt(200, 1200), new Pt(200, 1300)),   // corona
                (new Pt(200, 1300), new Pt(0, 1300)),     // top
            };
            var arcs = new List<(Pt, Pt, Pt)> { (new Pt(100, 1100), new Pt(100 + 100 * Math.Cos(-Math.PI / 4), 1200 + 100 * Math.Sin(-Math.PI / 4)), new Pt(200, 1200)) };
            var loop = OutlineProfile.Trace(lines, arcs, 1000, 1300);
            T.Check(loop != null && loop.Count == 6, $"six pieces: face, under, fascia, ovolo, corona, top ({loop?.Count}: {string.Join(" | ", loop ?? new List<PSeg>())})");
            var arc = loop?.FirstOrDefault(s => s.IsArc);
            var circ = arc == null ? null : OutlineProfile.Circle(arc.A, arc.Mid.Value, arc.B);
            T.Check(circ != null && Math.Abs(circ.Value.r - 100) < 0.5 && circ.Value.c.Dist2D(new Pt(100, 1200)) < 0.5, "the ovolo stays ONE arc, radius 100, centre (100, 1200)");
            bool closed = loop != null && loop.Select((s, i) => s.B.Dist2D(loop[(i + 1) % loop.Count].A)).All(d => d < 0.01);
            T.Check(closed, "the loop is closed, each piece starting where the last ends");
            T.Check(loop != null && Math.Abs(loop.Max(s => Math.Max(s.A.X, s.B.X)) - 200) < 0.01, "it stands out 200, as drawn");

            // the elevation's lines give the heights: 995 and 1302 are within 25 mm of the section's 1000 / 1300
            var notes = new List<string>();
            var snapped = OutlineProfile.Trace(lines, arcs, 1000, 1300, new List<double> { 995, 1302, 1500 }, 25, notes);
            double lo = snapped.Min(s => Math.Min(s.A.Y, s.B.Y)), hi = snapped.Max(s => Math.Max(s.A.Y, s.B.Y));
            T.Check(Math.Abs(lo - 995) < 0.01 && Math.Abs(hi - 1302) < 0.01 && notes.Count == 2, $"bottom and top snap to the elevation's lines ({lo:0.#}, {hi:0.#})");
            T.Check(snapped.Count(s => s.IsArc) == 1, "snapping keeps the arc");

            // two sloped lines crossing: the outline follows whichever is further out
            var cross = OutlineProfile.Trace(new List<(Pt, Pt)> { (new Pt(0, 0), new Pt(100, 100)), (new Pt(100, 0), new Pt(0, 100)) }, null, 0, 100);
            var ring = OutlineProfile.Ring(cross);
            T.Check(cross != null && ring.Any(p => p.Dist2D(new Pt(50, 50)) < 0.5) && Math.Abs(cross.Max(s => Math.Max(s.A.X, s.B.X)) - 100) < 0.01,
                "crossing lines: the outline turns at their crossing (50, 50)");
            T.Check(OutlineProfile.Trace(new List<(Pt, Pt)> { (new Pt(0, 0), new Pt(0, 500)) }, null, 0, 500) == null, "nothing proud of the face: no profile");
        }
    }
}
