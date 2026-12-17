using System;
using System.Collections.Generic;
using System.Linq;

namespace VectorTune
{
    public sealed class Trial
    {
        public int Direction;
        public int Pair;
        public bool Corrected;
        public double TargetX, TargetY;
    }

    public sealed class Result
    {
        public Trial Trial;
        public double DistanceError, Milliseconds;
    }

    // Targets are in raw counts. Rendering scales the same physical reach to fit the window.
    public sealed class Session
    {
        public readonly bool Comparing;
        public readonly List<Trial> Trials = new List<Trial>();
        public readonly List<Result> Results = new List<Result>();
        public readonly IList<double>[] Samples = Enumerable.Range(0, 8)
            .Select(i => (IList<double>)new List<double>()).ToArray();
        public readonly double Reach;
        public double X { get; private set; }
        public double Y { get; private set; }
        public int Index { get { return Results.Count; } }
        public bool Complete { get { return Index == Trials.Count; } }
        private readonly GainProfile profile;

        public Session(bool comparing, int dpi, GainProfile candidate, Random random)
        {
            Comparing = comparing;
            profile = candidate;
            Reach = dpi * 0.75;
            bool correctedFirst = random.Next(2) == 1;
            for (int round = 0; round < (comparing ? 2 : 8); round++)
            {
                int[] order = Enumerable.Range(0, 8).ToArray();
                for (int i = order.Length - 1; i > 0; --i)
                {
                    int j = random.Next(i + 1);
                    int swap = order[i];
                    order[i] = order[j];
                    order[j] = swap;
                }
                for (int block = 0; block < (comparing ? 2 : 1); block++)
                {
                    bool corrected = comparing && (correctedFirst == ((round + block) % 2 == 0));
                    foreach (int direction in order)
                    {
                        double angle = direction * Math.PI / 4;
                        Trials.Add(new Trial { Direction = direction, Pair = round * 8 + direction,
                            Corrected = corrected, TargetX = Math.Cos(angle) * Reach,
                            TargetY = Math.Sin(angle) * Reach });
                    }
                }
            }
        }

        public void Move(int dx, int dy)
        {
            if (Complete) return;
            double gain = Trials[Index].Corrected ? profile.Gain(dx, dy) : 1;
            X += dx * gain;
            Y += dy * gain;
        }

        public void Click(double milliseconds)
        {
            if (Complete) return;
            Trial trial = Trials[Index];
            double x = X - trial.TargetX, y = Y - trial.TargetY;
            double error;
            if (!Comparing && Measurement.TryError(X, Y, trial.TargetX, trial.TargetY, out error))
                Samples[trial.Direction].Add(error);
            Results.Add(new Result { Trial = trial, DistanceError = Math.Sqrt(x*x + y*y) / Reach,
                Milliseconds = milliseconds });
            X = Y = 0;
        }

        public static double Median(IEnumerable<double> values)
        {
            double[] sorted = values.OrderBy(v => v).ToArray();
            int n = sorted.Length;
            return (sorted[(n-1)/2] + sorted[n/2]) / 2;
        }

        public string Comparison()
        {
            var before = Results.Where(r => !r.Trial.Corrected).OrderBy(r => r.Trial.Pair).ToArray();
            var after = Results.Where(r => r.Trial.Corrected).OrderBy(r => r.Trial.Pair).ToArray();
            int wins = after.Where((r, i) => r.DistanceError + 1e-9 < before[i].DistanceError).Count();
            return String.Format("표적 중심까지의 오차 중앙값  {0:P1} → {1:P1}\n첫 클릭 적중  {2}/16 → {3}/16     ·     클릭 시간 중앙값  {4:0} → {5:0} ms\n같은 표적 16쌍 중 {6}쌍에서 보정 후 오차가 줄었어요.",
                Median(before.Select(r => r.DistanceError)), Median(after.Select(r => r.DistanceError)),
                before.Count(r => r.DistanceError <= 0.08), after.Count(r => r.DistanceError <= 0.08),
                Median(before.Select(r => r.Milliseconds)), Median(after.Select(r => r.Milliseconds)), wins);
        }
    }
}
