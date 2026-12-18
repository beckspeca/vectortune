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

        static Session Example(GainProfile profile, bool sameGain, Func<Trial,double> improvement, double extraMs)
        {
            var run = new Session(true, 800, profile, new Random(7), sameGain);
            foreach (Trial trial in run.Trials)
                run.Results.Add(new Result { Trial = trial,
                    DistanceError = 0.12 - (trial.Corrected ? improvement(trial) : 0),
                    Milliseconds = 300 + (trial.Corrected ? extraMs : 0) });
            return run;
        }

        static void CheckDecisions(GainProfile fitted)
        {
            var control = Example(fitted, true, t => t.Direction % 2 == 0 ? 0.04 : -0.04, 0);
            ComparisonStats baseline = control.Statistics();
            Check(Math.Abs(baseline.MedianPairedImprovement) < 1e-8 &&
                  Math.Abs(baseline.TypicalAbsoluteDifference - 0.04) < 1e-8, "control differences cannot cancel");
            var clear = Example(fitted, false, t => 0.03, 10);
            ComparisonStats st = clear.Statistics();
            Check(clear.Interpret(st, baseline.TypicalAbsoluteDifference).StartsWith("기본 감도 유지"), "below control spread");
            Check(clear.Interpret(st, null).StartsWith("대조 필요"), "missing matched control");
            Check(clear.Interpret(st, 0.01).StartsWith("이번 비교에서 보정 우세"), "benefit at both distances");
            Check(clear.Interpret(st, 0.03).StartsWith("기본 감도 유지"), "equal to reference");
            var slow = Example(fitted, false, t => 0.03, 16);
            Check(slow.Interpret(slow.Statistics(), 0).StartsWith("속도 확인"), "speed tradeoff");
            var limit = Example(fitted, false, t => 0.03, 15);
            Check(limit.Interpret(limit.Statistics(), 0).StartsWith("이번 비교에서 보정 우세"), "time tolerance inclusive");
            var hits = Example(fitted, false, t => 0.03, 0);
            foreach (Result r in hits.Results.Where(r => r.Trial.Direction == 0))
                r.DistanceError = r.Trial.Corrected ? 0.09 : 0.07;
            Check(hits.Interpret(hits.Statistics(), 0).StartsWith("적중 확인"), "lost hits despite lower median error");
            var mixed = Example(fitted, false, t => t.DistanceFactor < 1 || t.Direction < 4 ? 0.04 : -0.02, 0);
            Check(mixed.Interpret(mixed.Statistics(), 0).StartsWith("다시 비교"), "wins at just one distance");
            var scattered = Example(fitted, false, t => t.Direction < 5 ? 0.04 : -0.02, 0);
            Check(scattered.Interpret(scattered.Statistics(), 0).StartsWith("다시 비교"), "ten total wins insufficient");
            foreach (double localChange in new[] { 0.0, -0.02 })
            {
                var unchangedWins = Example(fitted, false, t => fitted.Gains[t.Direction] == 1 ? 0.03 : localChange, 0);
                var stats = unchangedWins.Statistics();
                Check(stats.Wins == 12 && stats.Distances.All(d => d.Wins == 6) &&
                    stats.MedianPairedImprovement > 0.02 && stats.AdjustedDirectionPairs == 4,
                    "all twelve wins came from unchanged directions");
                Check(unchangedWins.Interpret(stats, 0).Contains("배율을 바꾼 방향"), "unchanged directions alone cannot justify a gain");
            }
            // 2000 DPI gives a far distance of 1725 counts and an exact 138-count hit radius.
            var edge = new Session(true, 2000, fitted, new Random(7), true);
            while (!edge.Complete)
            {
                Trial t = edge.Trials[edge.Index];
                int outside = t.Corrected ? 1 : 0;
                edge.Move((int)Math.Round(t.TargetX) + 138 + outside, (int)Math.Round(t.TargetY));
                edge.Click(300);
                if (t.Direction == 0 && t.DistanceFactor == Session.FarFactor)
                    Check(edge.Results.Last().Hit == (outside == 0), "138 counts is a hit and 139 is a miss");
            }
            var identical = Example(GainProfile.Identity(), false, t => 0.04, 0);
            Check(identical.Interpret(identical.Statistics(), 0).Contains("1배"), "identity gain never recommended");
            Check(control.Interpret(baseline, 0).StartsWith("같은 감도 대조 완료"), "control never recommends change");
            clear.Results.RemoveAt(31);
            Check(clear.Interpret(clear.Statistics(), 0).StartsWith("비교 진행 중"), "incomplete comparison");
        }

        static GainProfile PracticeRound(GainProfile starting, Func<Trial,double> residual)
        {
            var run = Session.PersonalPractice(1600, starting, new Random(90));
            double[] old = starting.Gains;
            while (!run.Complete)
            {
                Trial t = run.Trials[run.Index];
                double scale = (1 + residual(t)) / old[t.Direction];
                run.Move((int)Math.Round(t.TargetX * scale), (int)Math.Round(t.TargetY * scale));
                run.Click(260);
            }
            foreach (var group in run.Results.GroupBy(r => new { r.Trial.Direction, r.Trial.Repeat }))
                Check(group.Count(r => r.Trial.DistanceFactor == Session.NearFactor) == 4 &&
                    group.Count(r => r.Trial.DistanceFactor == Session.FarFactor) == 4, "balanced practice distances");
            string[] notes;
            return run.FitProfile(1600, out notes);
        }

        static void CheckPractice()
        {
            var profile = new GainProfile(new[] { 0.97, 1.03, 1, 1, 1, 1, 1, 1 }, 1600);
            Check(PracticeRound(profile, t => 0).Gains.SequenceEqual(profile.Gains), "centered clicks retain current profile");
            Check(PracticeRound(profile, t => t.Direction == 0 ? (t.Repeat ? -0.12 : 0.12) : 0).Gains.SequenceEqual(profile.Gains),
                "opposite bias in confirmation retains current gains");
            Check(PracticeRound(profile, t => t.Direction == 0 && t.DistanceFactor == Session.NearFactor ? 0.15 : 0)
                .Gains.SequenceEqual(profile.Gains), "single-distance bias cannot move gain");
            for (int i = 0; i < 9; i++)
                profile = PracticeRound(profile, t => t.Direction == 0 ? -0.15 : t.Direction == 1 ? 0.15 : 0);
            Check(profile.Gains[0] == 1.05 && profile.Gains[1] == 0.95 && profile.Gains.Skip(2).All(g => g == 1),
                "repeated practice respects both absolute limits");
            Console.WriteLine("PASS: personal practice balanced distances / stable gain / reversal / bounds");
        }

        [STAThread]
        static void Main()
        {
            ModelTests.Run();
            CheckPractice();
            FlickTests.Run();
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
            CheckDecisions(fitted);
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
                Check(st.AdjustedDirectionPairs == 4 && st.AdjustedDirectionImprovement > 0.04 && st.MedianPairedImprovement == 0,
                    "local gain visible even when the overall median is unchanged");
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
