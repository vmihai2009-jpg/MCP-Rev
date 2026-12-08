// 1.70.0: window surround designs from the facade map (FACADE-1TO1-PLAN P4).
using System;
using System.Collections.Generic;
using System.Linq;
using BarrGazetas.RevitMcp.Survey;

namespace SurveyCoreTests
{
    internal static class SurroundTests
    {
        public static void Run()
        {
            Console.WriteLine("Window surround designs (1.70.0)");
            var map = new FacadeMapResult { Length = 20000 };
            // three 1200 x 2000 windows; two with a 2-step architrave, sill and pediment, one plain with only a sill
            for (int i = 0; i < 3; i++)
            {
                double u0 = 2000 + i * 4000, z0 = 1000;
                map.Windows.Add(new FacadeWindowBox { Index = i, U0 = u0, U1 = u0 + 1200, Z0 = z0, Z1 = z0 + 2000 });
                map.Items.Add(new FacadeItem { Id = "L" + i, Kind = "sill", Window = i, U0 = u0 - 200, U1 = u0 + 1400, Z0 = z0 - 80, Z1 = z0 });
                if (i == 2) continue;
                map.Items.Add(new FacadeItem { Id = "S" + i, Kind = "architrave (moulded)", Window = i, U0 = u0 - 150, U1 = u0 + 1350, Z0 = z0, Z1 = z0 + 2150, Offsets = new List<double> { 60, 150 } });
                map.Items.Add(new FacadeItem { Id = "P" + i, Kind = "pediment (triangular)", Window = i, U0 = u0 - 250, U1 = u0 + 1450, Z0 = z0 + 2200, Z1 = z0 + 2600 });
            }
            var designs = Surrounds.FromMap(map);
            T.Check(designs.Count == 2 && designs[0].Windows.Count == 2 && designs[1].Windows.Count == 1, $"two designs: the pedimented pair and the plain one ({designs.Count})");
            var d = designs[0];
            T.Check(d.Steps.SequenceEqual(new double[] { 60, 150 }) && d.Sill.HasValue && Math.Abs(d.Sill.Value.u0 + 800) < 0.01 && Math.Abs(d.Sill.Value.z0 + 80) < 0.01,
                "steps 60 / 150 from the opening; the sill measured from the opening's centre and bottom (u -800, z -80)");
            var guessed = d.Pieces();
            T.Check(guessed.Count == 4 && guessed.All(p => p.Guessed), "no depths given: every piece is listed as guessed");
            var a1 = guessed.First(p => p.Part == "architrave step 1"); var a2 = guessed.First(p => p.Part == "architrave step 2");
            T.Check(a2.Depth > a1.Depth && a1.Ring.Min(p => p.X) == -660 && a1.Ring.Max(p => p.X) == 660 && a2.Ring.Max(p => p.X) == 750 && a2.Ring.Any(p => p.X == 660 && p.Y == 0),
                "the outer step stands out further; each step from the one inside it to its own line (no overlap)");
            var given = d.Pieces(new SurroundDepths { Architrave = new List<double> { 25 }, Sill = 70, Pediment = 140 });
            T.Check(!given.First(p => p.Part == "sill").Guessed && given.First(p => p.Part == "sill").Depth == 70 && given.First(p => p.Part == "architrave step 2").Depth == 40,
                "given depths are used (and a missing step carries on 15 mm out)");
            var ext = d.Extent();
            T.Check(ext.u0 == -850 && ext.u1 == 850 && ext.z0 == -80 && ext.z1 == 2600, $"the design's whole box ({ext})");
            var seg = new SurroundDesign { W = 1000, H = 2000, Pediment = (true, -700, 700, 2100, 2400) };
            var ring = seg.Pieces().Single().Ring;
            T.Check(ring.Count > 8 && ring.Any(p => Math.Abs(p.X) < 30 && Math.Abs(p.Y - 2400) < 2), "a segmental pediment follows its arc through the crown");
        }
    }
}
