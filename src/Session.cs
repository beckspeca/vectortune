using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace VectorTune
{
    public sealed class Trial
    {
        public int Direction;
        public int Pair;
        public bool Corrected;
        public double TargetX, TargetY;
        // Target distance in raw counts. Zero in hand-made trials means "use the session reach".
        public double Distance;
        public double DistanceFactor = 1;
        public int Round;
        public int Block;
        public bool Repeat;
    }

    public sealed class Result
    {
        public Trial Trial;
        public double DistanceError, Milliseconds;
        internal double ForwardBias, SideBias;
        internal PacketPath Path;
        // The projected target coordinates can round in either direction on the 8% circle.
        public bool Hit { get { return DistanceError <= Session.HitRadius + 1e-12; } }
    }

    public sealed class DistanceStats
    {
        public double Factor, Distance;
        public int Pairs, Wins, Losses, Ties, HitsBefore, HitsAfter;
        public double MedianErrorBefore, MedianErrorAfter, MedianMillisecondsBefore, MedianMillisecondsAfter;
    }

    // Plain numbers behind Comparison(). "Before" is the baseline condition and "After" the candidate
    // condition (or the second condition of a same-gain control run).
    public sealed class ComparisonStats
    {
        public bool SameGain;
        public int Pairs, Wins, Losses, Ties, HitsBefore, HitsAfter;
        public double MedianErrorBefore, MedianErrorAfter, MedianMillisecondsBefore, MedianMillisecondsAfter;
        // Median of (baseline error - candidate error) over matched pairs; positive favors the candidate.
        public double MedianPairedImprovement;
        // Per-pair magnitudes retain variation even when positive and negative differences cancel.
        public double TypicalAbsoluteDifference, MedianPairedTimeChange;
        public int AdjustedDirectionPairs;
        public double AdjustedDirectionImprovement;
        // One-sided exact sign test P(wins >= observed | n = wins + losses, p = 0.5); 1 when no decided pairs.
        public double SignTestP;
        public DistanceStats[] Distances;
    }

    // Targets are in raw counts. Rendering scales the same physical reach to fit the window.
    public sealed partial class Session
    {
        public const double HitRadius = 0.08;
        public const double NearFactor = 0.65;
        public const double FarFactor = 1.15;
        public const int RepeatTrialsPerDirection = 8;

        public readonly bool Comparing;
        public readonly bool SameGain;
        public readonly bool Warmup;
        public readonly bool Personal;
        public readonly List<Trial> Trials = new List<Trial>();
        public readonly List<Result> Results = new List<Result>();
        public readonly IList<double>[] Samples = NewSamples();
        public readonly IList<double>[] RepeatSamples = NewSamples();
        public readonly double Reach;
        public double X { get; private set; }
        public double Y { get; private set; }
        public int Index { get { return Results.Count; } }
        public bool Complete { get { return Index == Trials.Count; } }
        // True while the extra independent trials for fitted directions are running.
        public bool Rechecking { get { return !Comparing && Index >= primaryCount && !Complete; } }
        // Directions that the first 64 clicks proposed to correct (empty until they are done).
        public int[] RecheckDirections { get { return (int[])recheckDirections.Clone(); } }
        private readonly GainProfile profile;
        private readonly Random random;
        private readonly int primaryCount;
        private int[] recheckDirections = new int[0];
        private bool planned;
        private PacketPath currentPath;

        private static IList<double>[] NewSamples()
        {
            return Enumerable.Range(0, 8).Select(i => (IList<double>)new List<double>()).ToArray();
        }

        public Session(bool comparing, int dpi, GainProfile candidate, Random random)
            : this(comparing, dpi, candidate, random, false)
        {
        }

        public Session(bool comparing, int dpi, GainProfile candidate, Random random, bool sameGain)
            : this(comparing, dpi, candidate, random, sameGain, false)
        {
        }

        internal static Session Practice(int dpi, Random random)
        {
            return new Session(false, dpi, null, random, false, true);
        }

        internal static Session PersonalPractice(int dpi, GainProfile current, Random random)
        {
            if (current == null || current.ReferenceDpi != dpi)
                throw new ArgumentException("A personal profile for this DPI is required.");
            return new Session(false, dpi, current, random, false, false, true);
        }

        private Session(bool comparing, int dpi, GainProfile candidate, Random random, bool sameGain, bool warmup, bool personal = false)
        {
            Warmup = warmup;
            Personal = personal;
            Comparing = comparing;
            SameGain = comparing && sameGain;
            profile = candidate;
            this.random = random;
            Reach = dpi * 0.75;
            bool correctedFirst = random.Next(2) == 1;
            bool farFirst = random.Next(2) == 1;
            int rounds = warmup ? 1 : comparing ? 2 : 8;
            for (int round = 0; round < rounds; round++)
            {
                double factor = 1;
                if (comparing) factor = ((round == 0) == farFirst) ? FarFactor : NearFactor;
                if (personal) factor = PracticeDistance(round);
                for (int block = 0; block < (comparing ? 2 : 1); block++)
                {
                    // Each block gets its own shuffle so the second condition cannot rely on remembered order.
                    int[] order = Shuffled(Enumerable.Range(0, 8).ToArray(), random);
                    bool corrected = comparing && (correctedFirst == ((round + block) % 2 == 0));
                    foreach (int direction in order)
                        Trials.Add(MakeTrial(direction, round, block, corrected, factor, false));
                }
            }
            primaryCount = Trials.Count;
            planned = comparing || warmup;
            if (!planned) currentPath = new PacketPath();
        }

        static double PracticeDistance(int round) { return round % 2 == 0 ? NearFactor : FarFactor; }

        private Trial MakeTrial(int direction, int round, int block, bool corrected, double factor, bool repeat)
        {
            double angle = direction * Math.PI / 4;
            double distance = Reach * factor;
            return new Trial { Direction = direction, Pair = round * 8 + direction, Corrected = corrected,
                TargetX = Math.Cos(angle) * distance, TargetY = Math.Sin(angle) * distance,
                Distance = distance, DistanceFactor = factor, Round = round, Block = block, Repeat = repeat };
        }

        private static int[] Shuffled(int[] order, Random random)
        {
            for (int i = order.Length - 1; i > 0; --i)
            {
                int j = random.Next(i + 1);
                int swap = order[i];
                order[i] = order[j];
                order[j] = swap;
            }
            return order;
        }

        public void Move(int dx, int dy)
        {
            if (Complete) return;
            if (currentPath != null && (dx != 0 || dy != 0)) currentPath.Add(dx, dy);
            bool useProfile = Personal || (Trials[Index].Corrected && !SameGain);
            double gain = useProfile && profile != null ? profile.Gain(dx, dy) : 1;
            X += dx * gain;
            Y += dy * gain;
        }

        // Discards the unfinished attempt only; recorded results are untouched.
        public void ResetCurrent()
        {
            if (Complete) return;
            X = Y = 0;
            if (currentPath != null) currentPath = new PacketPath();
        }

        public void Click(double milliseconds)
        {
            if (Complete) return;
            Trial trial = Trials[Index];
            double distance = trial.Distance > 0 ? trial.Distance : Reach;
            double x = X - trial.TargetX, y = Y - trial.TargetY;
            double error;
            if (!Comparing && !Warmup && Measurement.TryError(X, Y, trial.TargetX, trial.TargetY, out error))
                (trial.Repeat ? RepeatSamples : Samples)[trial.Direction].Add(error);
            Results.Add(new Result { Trial = trial, DistanceError = Math.Sqrt(x*x + y*y) / distance,
                ForwardBias = (x * trial.TargetX + y * trial.TargetY) / (distance * distance),
                SideBias = (y * trial.TargetX - x * trial.TargetY) / (distance * distance),
                Path = currentPath, Milliseconds = milliseconds });
            if (currentPath != null) currentPath = new PacketPath();
            X = Y = 0;
            if (!planned && Results.Count == primaryCount) PlanRecheck();
        }

        private void PlanRecheck()
        {
            planned = true;
            string[] reasons;
            GainProfile fitted = Measurement.Fit(Samples, out reasons);
            double[] gains = fitted.Gains;
            List<int> candidates = new List<int>();
            for (int d = 0; d < gains.Length; d++) if (gains[d] != 1) candidates.Add(d);
            recheckDirections = candidates.ToArray();
            if (candidates.Count == 0) return;
            for (int round = 0; round < RepeatTrialsPerDirection; round++)
                foreach (int direction in Shuffled(candidates.ToArray(), random))
                    Trials.Add(MakeTrial(direction, round, 0, false, Personal ? PracticeDistance(round) : 1, true));
        }

        public static double Median(IEnumerable<double> values)
        {
            double[] sorted = values.OrderBy(v => v).ToArray();
            int n = sorted.Length;
            if (n == 0) return 0;
            return (sorted[(n-1)/2] + sorted[n/2]) / 2;
        }

        public static double SignTest(int wins, int decided)
        {
            if (decided <= 0) return 1;
            if (wins <= 0) return 1;
            double sum = 0, coefficient = 1;
            for (int k = 0; k <= decided; k++)
            {
                if (k > 0) coefficient = coefficient * (decided - k + 1) / k;
                if (k >= wins) sum += coefficient;
            }
            return Math.Min(1, sum / Math.Pow(2, decided));
        }

        // Matches baseline and candidate results by pair (same direction, same distance).
        public ComparisonStats Statistics()
        {
            ComparisonStats s = new ComparisonStats { SameGain = SameGain };
            var after = new Dictionary<int, Result>();
            foreach (Result r in Results) if (r.Trial.Corrected) after[r.Trial.Pair] = r;
            var pairs = new List<Result[]>();
            foreach (Result r in Results.Where(r => !r.Trial.Corrected).OrderBy(r => r.Trial.Pair))
            {
                Result other;
                if (!after.TryGetValue(r.Trial.Pair, out other)) continue;
                pairs.Add(new Result[] { r, other });
            }
            s.Pairs = pairs.Count;
            Fill(pairs, s);
            List<double> improvement = new List<double>();
            foreach (Result[] p in pairs) improvement.Add(p[0].DistanceError - p[1].DistanceError);
            s.MedianPairedImprovement = Median(improvement);
            s.TypicalAbsoluteDifference = Median(improvement.Select(v => Math.Abs(v)));
            s.MedianPairedTimeChange = Median(pairs.Select(p => p[1].Milliseconds - p[0].Milliseconds));
            if (!SameGain && profile != null)
            {
                double[] gains = profile.Gains;
                var adjusted = pairs.Where(p => gains[p[0].Trial.Direction] != 1)
                    .Select(p => p[0].DistanceError - p[1].DistanceError).ToList();
                s.AdjustedDirectionPairs = adjusted.Count;
                s.AdjustedDirectionImprovement = Median(adjusted);
            }
            s.SignTestP = SignTest(s.Wins, s.Wins + s.Losses);
            var distances = new List<DistanceStats>();
            foreach (var group in pairs.GroupBy(p => Math.Round(p[0].Trial.DistanceFactor, 6)).OrderBy(g => g.Key))
            {
                DistanceStats d = new DistanceStats { Factor = group.Key,
                    Distance = group.First()[0].Trial.Distance };
                var list = group.ToList();
                d.Pairs = list.Count;
                ComparisonStats part = new ComparisonStats();
                Fill(list, part);
                d.Wins = part.Wins; d.Losses = part.Losses; d.Ties = part.Ties;
                d.HitsBefore = part.HitsBefore; d.HitsAfter = part.HitsAfter;
                d.MedianErrorBefore = part.MedianErrorBefore; d.MedianErrorAfter = part.MedianErrorAfter;
                d.MedianMillisecondsBefore = part.MedianMillisecondsBefore;
                d.MedianMillisecondsAfter = part.MedianMillisecondsAfter;
                distances.Add(d);
            }
            s.Distances = distances.ToArray();
            return s;
        }

        private static void Fill(List<Result[]> pairs, ComparisonStats s)
        {
            s.Wins = pairs.Count(p => p[1].DistanceError + 1e-9 < p[0].DistanceError);
            s.Losses = pairs.Count(p => p[0].DistanceError + 1e-9 < p[1].DistanceError);
            s.Ties = pairs.Count - s.Wins - s.Losses;
            s.HitsBefore = pairs.Count(p => p[0].Hit);
            s.HitsAfter = pairs.Count(p => p[1].Hit);
            s.MedianErrorBefore = Median(pairs.Select(p => p[0].DistanceError));
            s.MedianErrorAfter = Median(pairs.Select(p => p[1].DistanceError));
            s.MedianMillisecondsBefore = Median(pairs.Select(p => p[0].Milliseconds));
            s.MedianMillisecondsAfter = Median(pairs.Select(p => p[1].Milliseconds));
        }

        public string Comparison()
        {
            ComparisonStats s = Statistics();
            CultureInfo c = CultureInfo.CurrentCulture;
            string from = s.SameGain ? "조건 A" : "기본", to = s.SameGain ? "조건 B" : "보정";
            string title = s.SameGain ? "같은 감도 대조 · 두 조건 모두 기본 감도(1배)\n" : "";
            System.Text.StringBuilder text = new System.Text.StringBuilder(title);
            text.AppendFormat(c, "표적 중심까지의 오차 중앙값  {0:P1} → {1:P1}\n", s.MedianErrorBefore, s.MedianErrorAfter);
            text.AppendFormat(c, "첫 클릭 적중  {0}/{1} → {2}/{1}     ·     클릭 시간 중앙값  {3:0} → {4:0} ms\n",
                s.HitsBefore, s.Pairs, s.HitsAfter, s.MedianMillisecondsBefore, s.MedianMillisecondsAfter);
            text.AppendFormat(c, "같은 표적 {0}쌍 중 {1}쌍에서 {2} 쪽 오차가 줄었고 {3}쌍에서 늘었어요. ({4} → {5})",
                s.Pairs, s.Wins, to, s.Losses, from, to);
            foreach (DistanceStats d in s.Distances)
                text.AppendFormat(c, "\n{0}(기준 거리의 {1:P0}) {2}쌍  오차 {3:P1} → {4:P1}  ·  적중 {5}/{2} → {6}/{2}  ·  {7}쌍 개선",
                    d.Factor < 1 ? "가까운 표적" : "먼 표적", d.Factor, d.Pairs, d.MedianErrorBefore,
                    d.MedianErrorAfter, d.HitsBefore, d.HitsAfter, d.Wins);
            return text.ToString();
        }

        // A descriptive decision for this run. Never switches the Windows profile.
        internal string Interpret(ComparisonStats s, double? controlSpread)
        {
            if (!Comparing || !Complete || s.Pairs != 16)
                return "비교 진행 중 · 표적 16쌍을 마치면 결과가 나와요.";
            if (s.SameGain) return "같은 감도 대조 완료 · 두 조건을 모두 기본 감도로 측정했어요.";
            if (profile == null || profile.Gains.All(g => g == 1))
                return "기본 감도 유지 · 비교한 프로필의 8방향 배율이 모두 1배예요.";
            if (!controlSpread.HasValue)
                return "대조 필요 · 같은 마우스와 DPI로 기본끼리 대조한 뒤 다시 비교하세요.";
            if (s.MedianPairedImprovement <= Math.Max(0.01, controlSpread.Value) + 1e-9)
                return "기본 감도 유지 · 오차 감소가 같은 감도의 흔들림과 최소 기준 1%p를 모두 넘지 못했어요.";
            if (s.Distances.Length != 2 || s.Distances.Any(d => d.Pairs != 8 || d.Wins < 5) || s.Wins < 12)
                return "다시 비교 · 가까운 거리와 먼 거리에서 보정의 우세가 충분히 반복되지 않았어요.";
            if (s.MedianMillisecondsBefore <= 0)
                return "다시 비교 · 이번 측정으로는 클릭 속도를 비교하기 어려워요.";
            if (s.MedianPairedTimeChange > 0.05 * s.MedianMillisecondsBefore)
                return "속도 확인 · 오차는 줄었지만 첫 클릭이 느려졌어요. 같은 속도로 다시 비교하세요.";
            if (s.HitsAfter < s.HitsBefore)
                return "적중 확인 · 오차는 줄었지만 표적 안에 들어간 첫 클릭이 줄었어요.";
            if (s.AdjustedDirectionPairs == 0 || s.AdjustedDirectionImprovement <= 1e-9)
                return "다시 비교 · 전체 오차는 줄었지만 배율을 바꾼 방향에서는 개선을 확인하지 못했어요.";
            return "이번 비교에서 보정 우세 · 두 거리에서 오차가 줄었어요. 다음 측정에서도 확인해 보세요.";
        }
    }
}
