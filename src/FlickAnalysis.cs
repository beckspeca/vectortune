using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace VectorTune
{
    // A packet's gain is linear in its two neighboring directional gains. Keeping
    // their weighted displacements reproduces the app's double-precision endpoint.
    internal sealed class PacketPath
    {
        readonly double[] xs = new double[GainProfile.DirectionCount];
        readonly double[] ys = new double[GainProfile.DirectionCount];

        internal void Add(int dx, int dy)
        {
            int left;
            double weight = GainProfile.Interpolation(dx, dy, out left);
            int right = (left + 1) % xs.Length;
            xs[left] += dx * (1 - weight);
            ys[left] += dy * (1 - weight);
            xs[right] += dx * weight;
            ys[right] += dy * weight;
        }

        internal double Error(Trial t, double[] gains)
        {
            double x = -t.TargetX, y = -t.TargetY;
            for (int i = 0; i < gains.Length; i++)
            {
                x += xs[i] * gains[i];
                y += ys[i] * gains[i];
            }
            return Math.Sqrt(x*x + y*y) / t.Distance;
        }
    }

    public sealed partial class Session
    {
        internal GainProfile FitProfile(int dpi, out string[] reasons)
        {
            if (Comparing || Warmup || !Complete) throw new InvalidOperationException("Complete calibration first.");
            double[] baseline = Personal ? profile.Gains : GainProfile.Identity().Gains;
            double[] gains = Measurement.FitConfirmed(Samples, RepeatSamples, out reasons).Gains;
            if (Personal)
            {
                for (int i = 0; i < gains.Length; i++)
                {
                    // The fit estimates a residual multiplier under the profile actually practiced.
                    double step = Math.Max(-0.01, Math.Min(0.01, baseline[i] * (gains[i] - 1)));
                    gains[i] = Math.Max(GainProfile.Minimum, Math.Min(GainProfile.Maximum, baseline[i] + step));
                    reasons[i] = reasons[i].Replace("기본값", "현재 배율");
                    if (step != 0 && gains[i] == baseline[i]) reasons[i] = "현재 배율 유지 · 보정 한도에 도달했어요.";
                }
            }
            // Removing one direction changes interpolated gains for its neighbors.
            // Recheck surviving directions against the same candidate on every pass.
            while (true)
            {
                List<int> remove = new List<int>();
                for (int d = 0; d < gains.Length; d++)
                {
                    if (gains[d] == baseline[d]) continue;
                    double[] withoutDirection = (double[])gains.Clone();
                    withoutDirection[d] = baseline[d];
                    var rounds = Results.Where(r => r.Trial.Direction == d).GroupBy(r => r.Trial.Repeat);
                    if (rounds.Any(round => !ImprovesEndpoints(round, gains, withoutDirection) ||
                        (Personal && round.GroupBy(r => r.Trial.DistanceFactor).Any(distance =>
                            !ImprovesEndpoints(distance, gains, withoutDirection)))))
                        remove.Add(d);
                }
                if (remove.Count == 0) return new GainProfile(gains, dpi);
                foreach (int d in remove)
                {
                    gains[d] = baseline[d];
                    reasons[d] = (Personal ? "현재 배율" : "기본값") + " 유지 · 기록한 움직임에서 이 방향 배율의 중심 오차 감소를 두 번 확인하지 못했어요.";
                }
            }
        }

        static bool ImprovesEndpoints(IEnumerable<Result> clicks, double[] gains, double[] withoutDirection)
        {
            var overall = new List<double>();
            var own = new List<double>();
            foreach (Result click in clicks)
            {
                double error = click.Path.Error(click.Trial, gains);
                overall.Add(click.DistanceError - error);
                own.Add(click.Path.Error(click.Trial, withoutDirection) - error);
            }
            return Median(overall) > 1e-9 && Median(own) > 1e-9;
        }
    }

    internal enum FlickKind { Hit, Short, Long, Side }

    internal sealed class FlickReport
    {
        internal readonly Result[] Before, After;
        internal readonly string Source;
        readonly Result[] clicks;
        readonly int dpi;

        internal FlickReport(Session session, string device, int dpi)
        {
            if (!session.Complete || session.SameGain || session.Warmup || session.Personal)
                throw new InvalidOperationException("Use a completed calibration or blind comparison.");
            this.dpi = dpi;
            clicks = session.Results.Where(r => !r.Trial.Repeat).ToArray();
            Before = clicks.Where(r => !r.Trial.Corrected).ToArray();
            if (session.Comparing) After = clicks.Where(r => r.Trial.Corrected).ToArray();
            Source = String.Format("{0} · {1} DPI · {2}", session.Comparing ? "블라인드 비교" : "첫 측정", dpi, device);
        }

        internal static FlickKind Classify(Result r)
        {
            if (r.Hit) return FlickKind.Hit;
            if (r.ForwardBias < -Session.HitRadius - 1e-12) return FlickKind.Short;
            if (r.ForwardBias > Session.HitRadius + 1e-12) return FlickKind.Long;
            return FlickKind.Side;
        }

        internal void SaveCsv(string path, string[] directions)
        {
            var rows = new StringBuilder();
            rows.AppendLine("순번,측정,DPI,조건,방향,거리배수,거리오차(%),옆오차(%),중심오차(%),첫클릭(ms),분류");
            var outcomes = new[] { "적중", "짧음", "지나침", "옆 빗나감" };
            for (int i = 0; i < clicks.Length; i++)
            {
                Result r = clicks[i];
                rows.AppendFormat(CultureInfo.InvariantCulture,
                    "{0},{1},{2},{3},{4},{5:0.##},{6:F4},{7:F4},{8:F4},{9:F2},{10}\r\n",
                    i+1, After == null ? "첫 측정" : "블라인드 비교", dpi,
                    r.Trial.Corrected ? "보정" : "기본", directions[r.Trial.Direction], r.Trial.DistanceFactor,
                    100*r.ForwardBias, 100*r.SideBias, 100*r.DistanceError, r.Milliseconds, outcomes[(int)Classify(r)]);
            }
            AtomicFile.Write(path, delegate(FileStream file) {
                using (var writer = new StreamWriter(file, new UTF8Encoding(true), 1024, true))
                    writer.Write(rows.ToString());
            });
        }
    }
}
