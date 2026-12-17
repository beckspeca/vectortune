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
    }
}
