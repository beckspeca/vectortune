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
            var learn = new Session(false, 1600, GainProfile.Identity(), new Random(9));
            while (!learn.Complete)
            {
                Trial t = learn.Trials[learn.Index];
                double factor = t.Direction == 0 ? 1.12 : t.Direction == 2 ? 0.88 : 1;
                learn.Move((int)Math.Round(t.TargetX*factor), (int)Math.Round(t.TargetY*factor));
                learn.Click(280);
            }
            Check(learn.Samples.All(s => s.Count == 8), "eight first clicks per direction");
            string[] reasons;
            GainProfile fitted = Measurement.Fit(learn.Samples, out reasons);
            Check(fitted.Gains[0] == 0.95 && fitted.Gains[2] == 1.05 && fitted.Gains[6] == 1, "directional calibration");
            for (int seed = 0; seed < 10; seed++)
            {
                var ab = new Session(true, 1600, fitted, new Random(seed));
                Check(ab.Trials.Count == 32, "32 blind trials");
                Check(ab.Trials.GroupBy(t => t.Pair).All(g => g.Count() == 2 && g.Count(t => t.Corrected) == 1), "matched exposure");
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
                Check(ab.Results.Count(r => r.DistanceError <= 0.08 && !r.Trial.Corrected) == 12 &&
                    ab.Results.Count(r => r.DistanceError <= 0.08 && r.Trial.Corrected) == 16, "expected hit counts");
            }
            // Exercise native handles and normal form construction without showing a window or moving the pointer.
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var window = new MainWindow())
            using (var bitmap = new Bitmap(window.Width, window.Height))
            {
                Check(RawMouse.Register(window.Handle), "foreground Raw Input registration");
                window.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
            }
            var devices = RawMouse.Sources();
            Console.WriteLine("PASS: model / calibration / 10 balanced A/B runs / form render / raw registration");
            Console.WriteLine("Pulsar mouse interfaces detected: " + devices.Count(m => m.IsPulsar));
        }
    }
}
