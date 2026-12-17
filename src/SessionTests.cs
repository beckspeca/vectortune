using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace VectorTune
{
    static class SessionTests
    {
        static void Check(bool value, string name)
        {
            if (!value) throw new InvalidOperationException(name);
        }

        [STAThread]
        static void Main()
        {
            ModelTests.Run();
            MainWindowTests.Run();
            var learn = new Session(false, 1600, GainProfile.Identity(), new Random(9));
            while (learn.Results.Count < 64)
            {
                Trial t = learn.Trials[learn.Index];
                double factor = t.Direction == 0 ? 1.12 : t.Direction == 2 ? 0.88 : 1;
                learn.Move((int)Math.Round(t.TargetX*factor), (int)Math.Round(t.TargetY*factor));
                learn.Click(280);
            }
            Check(learn.Samples.All(s => s.Count == 8), "eight first clicks per direction");
            Check(learn.Rechecking && !learn.Complete && learn.Trials.Count == 80, "recheck starts for two candidate directions");
            Check(learn.RecheckDirections.SequenceEqual(new[] { 0, 2 }), "candidate directions");
            learn.Move(5, 5);
            learn.ResetCurrent();
            Check(learn.X == 0 && learn.Y == 0 && learn.Results.Count == 64, "reset clears only the unfinished attempt");
            while (!learn.Complete)
            {
                Trial t = learn.Trials[learn.Index];
                Check(t.Repeat && (t.Direction == 0 || t.Direction == 2), "recheck only candidates");
                double factor = t.Direction == 0 ? 1.12 : 0.88;
                learn.Move((int)Math.Round(t.TargetX*factor), (int)Math.Round(t.TargetY*factor));
                learn.Click(280);
            }
            Check(!learn.Rechecking, "recheck finished");
            Check(learn.Samples.All(s => s.Count == 8), "first samples untouched by recheck");
            Check(learn.RepeatSamples[0].Count == 8 && learn.RepeatSamples[2].Count == 8 &&
                  learn.RepeatSamples.Where((s, i) => i != 0 && i != 2).All(s => s.Count == 0), "independent repeat samples");
            var plain = new Session(false, 1600, GainProfile.Identity(), new Random(3));
            while (!plain.Complete)
            {
                Trial t = plain.Trials[plain.Index];
                plain.Move((int)Math.Round(t.TargetX), (int)Math.Round(t.TargetY));
                plain.Click(250);
                Check(!plain.Rechecking, "no candidates means no recheck");
            }
            Check(plain.Results.Count == 64 && plain.RecheckDirections.Length == 0, "ends after 64 without candidates");
            string[] reasons;
            GainProfile fitted = Measurement.FitConfirmed(learn.Samples, learn.RepeatSamples, out reasons);
            Check(fitted.Gains[0] == 0.95 && fitted.Gains[2] == 1.05 && fitted.Gains[6] == 1, "directional calibration");
            for (int seed = 0; seed < 10; seed++)
            {
                var ab = new Session(true, 1600, fitted, new Random(seed));
                Check(ab.Trials.Count == 32, "32 blind trials");
                Check(ab.Trials.GroupBy(t => t.Pair).All(g => g.Count() == 2 && g.Count(t => t.Corrected) == 1), "matched exposure");
                Check(ab.Trials.Select(x => x.Round).Distinct().Count() == 2 &&
                    ab.Trials.GroupBy(x => x.Round).All(g => g.Select(x => x.DistanceFactor).Distinct().Count() == 1), "one distance per round");
                Check(ab.Trials.Select(x => x.DistanceFactor).Distinct().OrderBy(v => v).SequenceEqual(new[] { 0.65, 1.15 }), "two unmeasured distances");
                Check(ab.Trials.GroupBy(t => t.Pair).All(g => g.Select(t => t.Distance).Distinct().Count() == 1), "pairs match distance");
                Check(ab.Trials[0].Corrected != ab.Trials[8].Corrected && ab.Trials[8].Corrected == ab.Trials[16].Corrected
                    && ab.Trials[16].Corrected != ab.Trials[24].Corrected, "counterbalanced order");
                while (!ab.Complete)
                {
                    Trial t = ab.Trials[ab.Index];
                    double factor = t.Direction == 0 ? 1.12 : t.Direction == 2 ? 0.88 : 1;
                    ab.Move((int)Math.Round(t.TargetX*factor), (int)Math.Round(t.TargetY*factor));
                    ab.Click(300);
                }
                Check(ab.Comparison().Contains("4쌍에서"), "expected paired improvement");
                ComparisonStats st = ab.Statistics();
                Check(st.Pairs == 16 && st.Wins == 4 && st.Losses == 0 && st.Ties == 12 && st.Distances.Length == 2, "statistics");
                Check(st.Distances.All(d => d.Pairs == 8 && d.Wins == 2) && Math.Abs(st.SignTestP - 1.0/16) < 1e-9, "per-distance statistics and sign test");
                Check(ab.Results.Count(r => r.DistanceError <= 0.08 && !r.Trial.Corrected) == 12 &&
                    ab.Results.Count(r => r.DistanceError <= 0.08 && r.Trial.Corrected) == 16, "expected hit counts");
            }
            int differentOrders = 0;
            for (int seed = 0; seed < 20; seed++)
            {
                var order = new Session(true, 1600, fitted, new Random(seed));
                if (!order.Trials.Take(8).Select(x => x.Direction).SequenceEqual(order.Trials.Skip(8).Take(8).Select(x => x.Direction)))
                    differentOrders++;
            }
            Check(differentOrders >= 15, "independent block shuffles");
            for (int seed = 0; seed < 4; seed++)
            {
                var same = new Session(true, 1600, fitted, new Random(seed), true);
                Check(same.SameGain && same.Trials.Count == 32, "same-gain session");
                while (!same.Complete)
                {
                    Trial t = same.Trials[same.Index];
                    double factor = t.Direction == 0 ? 1.12 : t.Direction == 2 ? 0.88 : 1;
                    same.Move((int)Math.Round(t.TargetX*factor), (int)Math.Round(t.TargetY*factor));
                    same.Click(300);
                }
                ComparisonStats st = same.Statistics();
                Check(st.Wins == 0 && st.Losses == 0 && st.Ties == 16 && st.MedianPairedImprovement == 0 &&
                      st.HitsBefore == 12 && st.HitsAfter == 12 && same.Comparison().Contains("같은 감도 대조"), "both conditions are exactly 1x");
            }
            Check(Math.Abs(Session.SignTest(12, 16) - 0.0384063720703125) < 1e-12 && Session.SignTest(0, 0) == 1, "sign test");
            // Exercise native handles and normal form construction without showing a window or moving the pointer.
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var window = new MainWindow())
            using (var bitmap = new Bitmap(window.Width, window.Height))
            {
                Check(RawMouse.Register(window.Handle), "foreground Raw Input registration");
                window.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
                window.CheckIntegratedFlow();
            }
            var devices = RawMouse.Sources();
            Console.WriteLine("PASS: model / calibration / 10 balanced A/B runs / form render / raw registration");
            Console.WriteLine("Pulsar mouse interfaces detected: " + devices.Count(m => m.IsPulsar));
        }
    }
}
