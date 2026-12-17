using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace VectorTune
{
    public static class ModelTests
    {
        public static void Run()
        {
            TestProjectionAndDirections();
            TestFitting();
            TestInterpolation();
            TestPersistence();
            TestConfirmedFit();
            TestSimulationComparison();
            TestPacketQuantization();
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Model test failed: " + message);
        }

        private static void Near(double actual, double expected, string message)
        {
            Assert(Math.Abs(actual - expected) < 1e-10, message);
        }

        private static void TestProjectionAndDirections()
        {
            double error;
            Assert(Measurement.TryError(110, 15, 100, 0, out error), "accept modest lateral displacement");
            Near(error, 0.1, "lateral error must not increase radial overshoot");
            Assert(Measurement.TryError(-90, -90, -100, -100, out error), "accept diagonal undershoot");
            Near(error, -0.1, "diagonal undershoot sign");
            Assert(Measurement.TryError(0, 100, 0, 100, out error), "on-target south");
            Near(error, 0, "on-target error");
            Assert(!Measurement.TryError(100, 80, 100, 0, out error), "discard oblique endpoint");
            Assert(!Measurement.TryError(1, 0, 100, 0, out error), "discard near-origin endpoint");
            Assert(!Measurement.TryError(-100, 0, 100, 0, out error), "discard opposite movement");
            Assert(!Measurement.TryError(180, 0, 100, 0, out error), "discard extreme overshoot");
            Assert(!Measurement.TryError(0, 0, 0, 0, out error), "discard missing target");
            Assert(!Measurement.TryError(Double.NaN, 0, 100, 0, out error), "discard NaN");
            for (int i = 0; i < 8; i++)
            {
                double angle = i * Math.PI / 4;
                Assert(Measurement.Sector(Math.Cos(angle), Math.Sin(angle)) == i, "clockwise sector " + i);
            }
            Assert(Measurement.Sector(1, -0.01) == 0 && Measurement.Sector(0, 0) == -1, "east seam and no motion");
        }

        private static void TestFitting()
        {
            IList<double>[] sectors = new IList<double>[8];
            sectors[0] = new double[] { .075, .077, .08, .08, .081, .085, .46 };
            sectors[1] = new double[] { -.35, -.31, -.30, -.3, -.29, -.26 };
            sectors[2] = new double[] { .35, .31, .30, .3, .29, .26 };
            sectors[3] = new double[] { .09, .09, .09, .09, .09 };
            sectors[4] = new double[] { -.035, -.035, .04, .04, .04, .04 };
            sectors[5] = new double[] { .01, .02, .02, .02, .02, .02 };
            sectors[6] = new double[] { Double.NaN, Double.NegativeInfinity, 10, .04, .04, .04, .04, .04, .45 };
            string[] reasons;
            double[] gains = Measurement.Fit(sectors, out reasons).Gains;
            Near(gains[0], 1 + 0.5 * (1 / 1.08 - 1), "outlier removed before median and shrinkage");
            Near(gains[1], 1.05, "undershoot increases gain with cap");
            Near(gains[2], .95, "overshoot reduces gain with cap");
            for (int i = 3; i < 8; i++)
                Near(gains[i], 1, "insufficient, inconsistent or small bias at sector " + i);
            foreach (string reason in reasons) Assert(!String.IsNullOrWhiteSpace(reason), "every sector explains its result");
            sectors[0] = new double[] { -.4, -.4, -.4, -.4, .05, .05, .05, .05, .05, .05, .05, .05 };
            Near(Measurement.Fit(sectors, out reasons).Gains[0], 1, "outlier removal cannot manufacture sign agreement");
        }

        private static void TestInterpolation()
        {
            double[] data = new double[] { .95, 1, 1.03, 1, 1, 1, 1, 1.05 };
            GainProfile profile = new GainProfile(data);
            data[0] = 32;
            profile.Gains[0] = -1;
            Near(profile.Gain(2, 0), .95, "immutable east center");
            Near(profile.Gain(1, -1), 1.05, "northeast center");
            Near(profile.Gain(Math.Cos(-Math.PI / 8), Math.Sin(-Math.PI / 8)), 1, "interpolation across seam");
            double angle = Math.PI / 16;
            Near(profile.Gain(Math.Cos(angle), Math.Sin(angle)), .95 + .05 * .15625, "smooth interpolation");
            Near(profile.Gain(1, -1e-8), profile.Gain(1, 1e-8), "seam continuity");
            Near(profile.Gain(0, 0), 1, "zero input");
            Near(profile.Gain(Double.PositiveInfinity, 0), 1, "invalid input");
            Near(GainProfile.Identity().Gain(-997, 24), 1, "identity");
        }

        private static void TestPersistence()
        {
            string directory = Path.Combine(Path.GetTempPath(), "VectorTuneTest-" + Guid.NewGuid().ToString("N"));
            string path = Path.Combine(directory, "profile.json");
            try
            {
                GainProfile.Identity().Save(path);
                Near(GainProfile.Load(path).Gains[7], 1, "new profile round trip");
                double[] data = new double[] { .9512345, .96, .97, 1, 1.01, 1.02, 1.03, 1.05 };
                new GainProfile(data, 1200).Save(path);
                GainProfile loaded = GainProfile.Load(path);
                Assert(loaded.ReferenceDpi == 1200, "restore measurement DPI");
                double[] result = loaded.Gains;
                for (int i = 0; i < data.Length; i++) Near(result[i], data[i], "overwritten profile round trip");
                Assert(Directory.GetFiles(directory).Length == 1, "save leaves one complete file");
                string[] invalid = new string[] {
                    "",
                    "{",
                    "{}",
                    "{\"version\":2,\"gains\":[1,1,1,1,1,1,1,1]}",
                    "{\"version\":1,\"gains\":[1,1,1,1,1,1,1]}",
                    "{\"version\":1,\"gains\":[0.94,1,1,1,1,1,1,1]}",
                    "{\"version\":1,\"gains\":[1,1,1,1,1,1,1,1.06]}",
                    "{\"version\":1,\"gains\":[1,1,1,1,1,1,1,1,1]}",
                    "{\"version\":1,\"gains\":[1,1,1,1,1,1,1,1]}{}",
                    "{\"version\":1,\"gains\":[NaN,1,1,1,1,1,1,1]}",
                    new string(' ', 5000)
                };
                foreach (string content in invalid)
                {
                    File.WriteAllText(path, content, new UTF8Encoding(false));
                    bool rejected = false;
                    try { GainProfile.Load(path); }
                    catch (InvalidDataException) { rejected = true; }
                    Assert(rejected, "reject malformed or out-of-range profile case " + Array.IndexOf(invalid, content));
                }
            }
            finally
            {
                if (File.Exists(path)) File.Delete(path);
                if (Directory.Exists(directory)) Directory.Delete(directory);
            }
        }

        private static IList<double>[] Empty()
        {
            IList<double>[] lists = new IList<double>[8];
            for (int i = 0; i < 8; i++) lists[i] = new double[0];
            return lists;
        }

        private static void TestConfirmedFit()
        {
            string[] reasons;
            IList<double>[] a = Empty(), b = Empty();
            double[] s6 = new double[] { .06, .06, .06, .06, .06, .06, .06, .06 };
            a[0] = s6; b[0] = s6;                                   // confirmed overshoot
            a[1] = s6; b[1] = new double[] { -.06, -.06, -.06, -.06, -.06, -.06, -.06, -.06 }; // opposite sign
            a[2] = s6; b[2] = new double[] { .0, .01, -.01, .0, .01, .0, -.01, .0 };           // not repeated
            a[3] = new double[] { .0, .01, -.01, .0, .01, .0, -.01, .0 }; b[3] = s6;           // first not a candidate
            a[4] = new double[] { .03, .12, .01, .10, .02, .11, .00, .09 };                    // noisy, both rounds
            b[4] = new double[] { .12, .02, .10, .01, .11, .03, .09, .00 };
            a[5] = new double[] { -.07, -.07, -.07, -.07, -.07, -.07, -.07, -.07 };
            b[5] = new double[] { -.07, -.07, -.07, -.07, -.07, -.07, -.07, -.07 };
            a[6] = s6; b[6] = null;
            GainProfile p = Measurement.FitConfirmed(a, b, out reasons);
            double[] g = p.Gains;
            Near(g[0], 1 + 0.5 * (1 / 1.06 - 1), "zero-spread confirmed bias is not shrunk");
            Near(g[1], 1, "opposite signs keep default");
            Near(g[2], 1, "unconfirmed sector keeps default");
            Near(g[3], 1, "first-round non-candidate keeps default");
            Assert(g[4] == 1 || (g[4] < 1 && g[4] > 1 + 0.5 * (1 / 1.06 - 1)), "noisy sector is shrunk or dropped");
            Near(g[5], 1 + 0.5 * (1 / 0.93 - 1), "confirmed undershoot raises gain");
            Near(g[6], 1, "missing repeat keeps default");
            Near(g[7], 1, "empty sector");
            foreach (string r in reasons) Assert(!String.IsNullOrWhiteSpace(r), "every sector explains its confirmed result");
            // Compatibility: result is an ordinary profile that round-trips through the unchanged file format.
            string dir = Path.Combine(Path.GetTempPath(), "VectorTuneConfirmed-" + Guid.NewGuid().ToString("N"));
            string path = Path.Combine(dir, "p.json");
            try
            {
                p.Save(path);
                Near(GainProfile.Load(path).Gains[0], g[0], "confirmed profile saves in the existing format");
            }
            finally
            {
                if (File.Exists(path)) File.Delete(path);
                if (Directory.Exists(dir)) Directory.Delete(dir);
            }
            bool threw = false;
            try { Measurement.FitConfirmed(a, new IList<double>[3], out reasons); }
            catch (ArgumentException) { threw = true; }
            Assert(threw, "repeat length checked");
        }

        // Deterministic normal sample: System.Random(seed) is stable on .NET Framework.
        private static double Normal(Random random)
        {
            double u = 1 - random.NextDouble(), v = random.NextDouble();
            return Math.Sqrt(-2 * Math.Log(u)) * Math.Cos(2 * Math.PI * v);
        }

        private static IList<double>[] Draw(Random random, double sd, double[] bias)
        {
            IList<double>[] lists = new IList<double>[8];
            for (int i = 0; i < 8; i++)
            {
                double[] v = new double[8];
                for (int k = 0; k < v.Length; k++) v[k] = bias[i] + sd * Normal(random);
                lists[i] = v;
            }
            return lists;
        }

        private sealed class SimStats
        {
            public int AnyAdjusted, Sector0Adjusted, Trials;
            public double MeanAbsAdjust, MeanResidual0;
        }

        private static SimStats Simulate(int mode, double sd, double[] bias, int trials, int seed)
        {
            Random random = new Random(seed);
            SimStats s = new SimStats();
            s.Trials = trials;
            for (int t = 0; t < trials; t++)
            {
                IList<double>[] first = Draw(random, sd, bias), repeat = Draw(random, sd, bias);
                string[] reasons;
                GainProfile profile = mode == 0 ? Measurement.Fit(first, out reasons)
                    : Measurement.FitConfirmed(first, repeat, mode == 2, out reasons);
                double[] g = profile.Gains;
                bool any = false;
                for (int i = 0; i < 8; i++)
                {
                    if (g[i] != 1) any = true;
                    s.MeanAbsAdjust += Math.Abs(g[i] - 1) / (8.0 * trials);
                }
                if (any) s.AnyAdjusted++;
                if (g[0] != 1) s.Sector0Adjusted++;
                s.MeanResidual0 += Math.Abs((1 + bias[0]) * g[0] - 1) / trials;
            }
            return s;
        }

        private static string Row(string name, SimStats s)
        {
            return String.Format("  {0,-22} 하나라도 보정 {1,5:P1} · 0번 방향 보정 {2,5:P1} · 평균|보정| {3:0.00%} · 0번 방향 평균 잔차 {4:0.00%}",
                name, (double)s.AnyAdjusted / s.Trials, (double)s.Sector0Adjusted / s.Trials, s.MeanAbsAdjust, s.MeanResidual0);
        }

        // Fixed seeds. Samples: 8 per sector per round, normal first-click error. Gaussian model: real
        // people can differ; these numbers compare the three rules, not real-user accuracy.
        private static void TestSimulationComparison()
        {
            const int Trials = 3000;
            string[] modes = new string[] { "현행(1회)", "재확인만", "재확인+축소" };
            double[] none = new double[8];
            double[] local = new double[8]; local[0] = 0.06;
            SimStats[][] r = new SimStats[2][];
            double[][] cases = new double[][] { none, local };
            Console.WriteLine("가상 측정 비교: 방향당 8회, 오차 SD 8%, {0}회 반복, 시드 고정", Trials);
            for (int c = 0; c < 2; c++)
            {
                Console.WriteLine(c == 0 ? " [무편향]" : " [0번 방향에만 +6% 편향]");
                r[c] = new SimStats[3];
                for (int m = 0; m < 3; m++)
                {
                    r[c][m] = Simulate(m, 0.08, cases[c], Trials, 20260617 + c);
                    Console.WriteLine(Row(modes[m], r[c][m]));
                }
            }
            // Regression bounds (fixed seeds, so exact reproduction; margins guard rule edits).
            Assert(r[0][1].AnyAdjusted < r[0][0].AnyAdjusted * 0.5, "reconfirmation at least halves false adjustments");
            Assert(r[0][2].MeanAbsAdjust <= r[0][1].MeanAbsAdjust, "shrinkage never increases false adjustment size");
            Assert(r[1][2].Sector0Adjusted > 0, "true bias is still detected sometimes");
            Assert(r[1][2].MeanResidual0 < 0.06, "adjusting a true bias reduces its residual on average");
            Assert(r[0][0].AnyAdjusted > r[0][1].AnyAdjusted, "baseline false-adjust rate exceeds confirmed");
        }

        // Counts split into packets of different size along the same path, with per-axis carry like
        // RelativeGain in Filter.cs (round half away from zero, remainder carried). The path direction
        // is judged per packet, so coarse packets pick gains from a coarser angle. No equality is claimed.
        private static void TestPacketQuantization()
        {
            double[] data = new double[] { .95, 1.05, 1, 1, .95, 1.05, 1, 1 };
            GainProfile profile = new GainProfile(data);
            Console.WriteLine("패킷 크기별 최종 이동량 차이 (총 1200카운트 경로, 방향: 이상값 대비 %)");
            double worstSmall = 0, worstBig = 0;
            double[] angles = { 0, 11.25, 22.5, 30, 45, 67.5, 90, 112.5, 135, 157.5, 180,
                202.5, 225, 247.5, 270, 292.5, 315, 337.5 };
            foreach (double deg in angles)
            {
                double rad = deg * Math.PI / 180;
                double total = 1200;
                double idealGain = profile.Gain(Math.Cos(rad), Math.Sin(rad));
                double ideal = total * idealGain;
                double small = PathLength(profile, rad, total, 0.5);  // slow: sub-count steps, sparse integers
                double big = PathLength(profile, rad, total, 24);     // fast: large integer packets
                double es = (small - ideal) / ideal, eb = (big - ideal) / ideal;
                worstSmall = Math.Max(worstSmall, Math.Abs(es)); worstBig = Math.Max(worstBig, Math.Abs(eb));
                Console.WriteLine("  {0,6:0.00}°  이상 배율 {1:0.0000}  작은 패킷 {2:+0.000%;-0.000%;0.000%}  큰 패킷 {3:+0.000%;-0.000%;0.000%}",
                    deg, idealGain, es, eb);
            }
            Console.WriteLine("  최대 |차이|: 작은 패킷 {0:0.000%}, 큰 패킷 {1:0.000%}", worstSmall, worstBig);
            Assert(worstSmall < 0.05 && worstBig < 0.05, "packet quantization stays within the total gain range");
        }

        // Moves along the exact line in steps of 'step' counts of path length; each step becomes an
        // integer packet via carry-free rounding of the ideal position, then is scaled with per-axis carry.
        private static double PathLength(GainProfile profile, double rad, double total, double step)
        {
            double ux = Math.Cos(rad), uy = Math.Sin(rad);
            long placedX = 0, placedY = 0, outX = 0, outY = 0;
            RelativeGain scaler = new RelativeGain(profile.Gain);
            double travelled = 0;
            while (travelled < total - 1e-9)
            {
                travelled = Math.Min(total, travelled + step);
                long tx = (long)Math.Round(ux * travelled, MidpointRounding.AwayFromZero);
                long ty = (long)Math.Round(uy * travelled, MidpointRounding.AwayFromZero);
                int dx = (int)(tx - placedX), dy = (int)(ty - placedY);
                placedX = tx; placedY = ty;
                if (dx == 0 && dy == 0) continue;
                StrokePacket packet = scaler.Apply(new StrokePacket { X = dx, Y = dy });
                outX += packet.X;
                outY += packet.Y;
            }
            return Math.Sqrt((double)outX * outX + (double)outY * outY);
        }

    }
}
