using System;
using System.Globalization;
using System.IO;
using System.Linq;

namespace VectorTune
{
    internal static class FlickTests
    {
        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }

        static void ReplayMatchesPackets()
        {
            var profile = new GainProfile(new[] { 1.03, 0.98, 0.95, 1.05, 1, 1.01, 0.96, 1.02 });
            var random = new Random(583);
            for (int n = 0; n < 50; n++)
            {
                var path = new PacketPath();
                double x = 0, y = 0;
                for (int p = 0; p < 120; p++)
                {
                    int dx = random.Next(-29, 30), dy = random.Next(-29, 30);
                    path.Add(dx, dy);
                    double gain = profile.Gain(dx, dy);
                    x += dx*gain;
                    y += dy*gain;
                }
                Trial target = new Trial { TargetX = 300, TargetY = -400, Distance = 500 };
                double expected = Math.Sqrt(Math.Pow(x-300, 2) + Math.Pow(y+400, 2)) / 500;
                Check(Math.Abs(path.Error(target, profile.Gains) - expected) < 1e-12, "Packet replay differs from live gain");
            }
        }

        static Session Calibration(bool sideOnRepeat)
        {
            var run = new Session(false, 1600, GainProfile.Identity(), new Random(11));
            while (!run.Complete)
            {
                Trial t = run.Trials[run.Index];
                run.Move(-300, 200);
                run.ResetCurrent();
                bool right = t.Direction == 0;
                int x = (int)Math.Round(t.TargetX * (right ? 0.96 : 1));
                int y = (int)Math.Round(t.TargetY + (right && sideOnRepeat && t.Repeat ? 360 : 0));
                run.Move(x, y);
                run.Click(200);
            }
            return run;
        }

        internal static void Run()
        {
            ReplayMatchesPackets();
            string[] reasons;
            var curved = Calibration(true);
            double draft = Measurement.FitConfirmed(curved.Samples, curved.RepeatSamples, out reasons).Gains[0];
            Check(draft > 1 && curved.FitProfile(1600, out reasons).Gains[0] == 1, "Worse repeat endpoint accepted");
            Check(Calibration(false).FitProfile(1600, out reasons).Gains[0] == draft, "Reproducible improvement lost");
            var baseline = new FlickReport(curved, "test", 1600);
            Check(baseline.After == null && baseline.Before.Length == 64 && curved.Results.Count == 72,
                "Calibration includes biased recheck sampling or inferred after");

            var run = new Session(true, 1600, GainProfile.Identity(), new Random(8));
            var kinds = new[] { FlickKind.Hit, FlickKind.Short, FlickKind.Long, FlickKind.Side };
            while (!run.Complete)
            {
                Trial t = run.Trials[run.Index];
                int k = t.Direction % 4;
                double reach = k == 1 ? 0.86 : k == 2 ? 1.14 : 1;
                double side = k == 3 ? 0.2 : 0;
                run.Move((int)Math.Round(t.TargetX*reach - side*t.TargetY), (int)Math.Round(t.TargetY*reach + side*t.TargetX));
                run.Click(311.25);
                Result r = run.Results.Last();
                Check(FlickReport.Classify(r) == kinds[k] && Math.Abs(r.ForwardBias - (reach-1)) < 0.001 &&
                    Math.Abs(r.SideBias-side) < 0.001, "Signed endpoint changed with direction or distance");
            }
            Check(FlickReport.Classify(new Result { DistanceError = 0.08, ForwardBias = 0.08 }) == FlickKind.Hit &&
                FlickReport.Classify(new Result { DistanceError = 0.09, ForwardBias = 0.08 }) == FlickKind.Side, "Boundary classification");
            var report = new FlickReport(run, "test", 1600);
            Check(report.Before.Length == 16 && report.After.Length == 16 &&
                report.After.All(r => r.Trial.Corrected), "Comparison did not separate measured conditions");
            var file = Path.GetTempFileName();
            try
            {
                report.SaveCsv(file, new[] { "E", "SE", "S", "SW", "W", "NW", "N", "NE" });
                string[] lines = File.ReadAllLines(file);
                Check(lines.Length == 33 && lines.Skip(1).All(l => l.Split(',').Length == 11), "CSV row/column loss");
                for (int i = 0; i < 32; i++)
                {
                    string[] row = lines[i+1].Split(',');
                    Result actual = run.Results[i];
                    Check(row[3] == (actual.Trial.Corrected ? "보정" : "기본") &&
                        Math.Abs(Double.Parse(row[6], CultureInfo.InvariantCulture) - 100*actual.ForwardBias) < 0.0001 &&
                        row[9] == "311.25", "CSV click order, precision or locale");
                }
            }
            finally { File.Delete(file); }
            var practice = Session.Practice(800, new Random(2));
            while (!practice.Complete) practice.Click(1);
            Check(practice.Trials.Select(t => t.Direction).Distinct().Count() == 8 && practice.Index == 8 &&
                practice.Samples.All(s => s.Count == 0) && practice.RecheckDirections.Length == 0, "Warmup contaminated fit");
            Console.WriteLine("PASS: 50 packet replays, repeat veto, 8-direction geometry, measured A/B, warmup and CSV");
        }
    }
}
