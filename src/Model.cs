using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml;

namespace VectorTune
{
    public sealed class GainProfile
    {
        public const int DirectionCount = 8;
        public const double Minimum = 0.95;
        public const double Maximum = 1.05;
        private const int MaximumFileBytes = 4096;
        private readonly double[] gains;

        [DataContract]
        private sealed class ProfileDocument
        {
            [DataMember(Name = "version", IsRequired = true, Order = 0)]
            public int Version;

            [DataMember(Name = "gains", IsRequired = true, Order = 1)]
            public double[] Gains;
            [DataMember(Name = "dpi", EmitDefaultValue = false, Order = 2)]
            public int Dpi;
        }

        public int ReferenceDpi { get; private set; }

        public GainProfile(double[] gains, int referenceDpi = 0)
        {
            if (referenceDpi != 0 && (referenceDpi < 100 || referenceDpi > 32000))
                throw new ArgumentOutOfRangeException("referenceDpi");
            ReferenceDpi = referenceDpi;
            if (gains == null || gains.Length != DirectionCount)
                throw new ArgumentException("Exactly eight gains are required.", "gains");
            this.gains = (double[])gains.Clone();
            foreach (double value in this.gains)
            {
                if (!(value >= Minimum && value <= Maximum))
                    throw new ArgumentOutOfRangeException("gains", "Gains must be in the range 0.95 to 1.05.");
            }
        }

        public double[] Gains { get { return (double[])gains.Clone(); } }

        public static GainProfile Identity()
        {
            return new GainProfile(new double[] { 1, 1, 1, 1, 1, 1, 1, 1 });
        }

        public double Gain(double dx, double dy)
        {
            if (!Measurement.Finite(dx) || !Measurement.Finite(dy) || (dx == 0 && dy == 0))
                return 1;
            double position = Measurement.DirectionPosition(dx, dy);
            int left = (int)position;
            double t = position - left;
            // Smoothstep preserves center values and has a continuous slope at every sector center.
            double weight = t * t * (3 - 2 * t);
            return gains[left] + weight * (gains[(left + 1) % DirectionCount] - gains[left]);
        }

        public static GainProfile Load(string path)
        {
            ProfileDocument document;
            try
            {
                using (FileStream file = new FileStream(path, FileMode.Open, FileAccess.Read,
                                                       FileShare.Read | FileShare.Delete))
                {
                    if (file.Length <= 0 || file.Length > MaximumFileBytes)
                        throw new InvalidDataException("Invalid gain profile file size.");
                    XmlDictionaryReaderQuotas limits = new XmlDictionaryReaderQuotas();
                    limits.MaxDepth = 8;
                    limits.MaxArrayLength = DirectionCount;
                    limits.MaxStringContentLength = 256;
                    byte[] bytes;
                    using (BinaryReader binary = new BinaryReader(file, Encoding.UTF8, true))
                        bytes = binary.ReadBytes((int)file.Length);
                    int end = bytes.Length - 1;
                    while (end >= 0 && (bytes[end] == 0x20 || bytes[end] == 9 || bytes[end] == 10 || bytes[end] == 13))
                        end--;
                    // V1 is a flat object with numeric metadata and one numeric array.
                    // The framework JSON reader silently stops at the first top-level closing brace.
                    if (end < 0 || bytes[end] != (byte)'}' || Array.IndexOf(bytes, (byte)'}') != end)
                        throw new InvalidDataException("Expected one complete gain profile object.");
                    int start = bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf ? 3 : 0;
                    using (XmlDictionaryReader reader = JsonReaderWriterFactory.CreateJsonReader(bytes, start, end + 1 - start, Encoding.UTF8, limits, null))
                    {
                        DataContractJsonSerializer serializer = new DataContractJsonSerializer(typeof(ProfileDocument));
                        document = (ProfileDocument)serializer.ReadObject(reader);
                        if (reader.MoveToContent() != XmlNodeType.None)
                            throw new InvalidDataException("Unexpected content after profile.");
                    }
                }
                if (document == null || document.Version != 1)
                    throw new InvalidDataException("Unsupported gain profile version.");
                return new GainProfile(document.Gains, document.Dpi);
            }
            catch (SerializationException e) { throw new InvalidDataException("Invalid gain profile JSON.", e); }
            catch (XmlException e) { throw new InvalidDataException("Invalid gain profile JSON.", e); }
            catch (ArgumentException e) { throw new InvalidDataException("Invalid gain profile.", e); }
            catch (FormatException e) { throw new InvalidDataException("Invalid number in gain profile.", e); }
            catch (OverflowException e) { throw new InvalidDataException("Number too large in gain profile.", e); }
        }

        public void Save(string path)
        {
            string destination = Path.GetFullPath(path);
            string directory = Path.GetDirectoryName(destination);
            Directory.CreateDirectory(directory);
            string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (FileStream file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    DataContractJsonSerializer serializer = new DataContractJsonSerializer(typeof(ProfileDocument));
                    serializer.WriteObject(file, new ProfileDocument { Version = 1, Gains = gains, Dpi = ReferenceDpi });
                    file.Flush(true);
                }
                if (!File.Exists(destination))
                {
                    try
                    {
                        File.Move(temporary, destination);
                        return;
                    }
                    catch (IOException)
                    {
                        // A concurrent first save can win the creation race.
                        if (!File.Exists(destination)) throw;
                    }
                }
                File.Replace(temporary, destination, null);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
    }

    public static class Measurement
    {
        public const int MinimumSamples = 6;
        public const double MinimumBias = 0.03;
        private const double DeadBand = 0.01;
        private const double MaximumError = 0.50;

        internal static bool Finite(double value)
        {
            return !Double.IsNaN(value) && !Double.IsInfinity(value);
        }

        internal static double DirectionPosition(double dx, double dy)
        {
            // Windows client coordinates: positive Y points down, so increasing angle is clockwise.
            double position = Math.Atan2(dy, dx) / (Math.PI / 4);
            if (position < 0) position += GainProfile.DirectionCount;
            return position >= GainProfile.DirectionCount ? 0 : position;
        }

        public static int Sector(double dx, double dy)
        {
            if (!Finite(dx) || !Finite(dy) || (dx == 0 && dy == 0)) return -1;
            return ((int)Math.Floor(DirectionPosition(dx, dy) + 0.5)) % GainProfile.DirectionCount;
        }

        // All coordinates are displacements from the same trial origin, measured at the first click.
        // The projection is normalized by the target distance. Positive means overshoot.
        public static bool TryError(double x, double y, double tx, double ty, out double error)
        {
            error = 0;
            if (!Finite(x) || !Finite(y) || !Finite(tx) || !Finite(ty)) return false;
            double scale = Math.Max(Math.Abs(tx), Math.Abs(ty));
            if (scale < 0.000001) return false;
            double ux = tx / scale, uy = ty / scale;
            double ex = x / scale, ey = y / scale;
            double squaredLength = ux * ux + uy * uy;
            double projection = (ex * ux + ey * uy) / squaredLength;
            double lateral = Math.Abs(ey * ux - ex * uy) / squaredLength;
            // Reject near-origin, backwards, very distant and more than 22.5° off-axis endpoints.
            if (!Finite(projection) || !Finite(lateral) || Math.Abs(projection - 1) > MaximumError ||
                lateral > projection * 0.414213562373095)
                return false;
            error = projection - 1;
            return true;
        }

        public static GainProfile Fit(IList<double>[] samples, out string[] reasons)
        {
            if (samples == null || samples.Length != GainProfile.DirectionCount)
                throw new ArgumentException("Expected eight sector sample lists.", "samples");
            reasons = new string[GainProfile.DirectionCount];
            double[] result = new double[GainProfile.DirectionCount];
            for (int i = 0; i < result.Length; i++)
                result[i] = FitSector(samples[i], out reasons[i]);
            return new GainProfile(result);
        }

        private static double FitSector(IList<double> input, out string reason)
        {
            List<double> usable = new List<double>();
            if (input != null)
            {
                foreach (double error in input)
                    if (Finite(error) && Math.Abs(error) <= MaximumError) usable.Add(error);
            }
            usable.Sort();
            List<double> inliers = usable;
            if (usable.Count >= MinimumSamples)
            {
                double center = Median(usable);
                List<double> deviations = new List<double>(usable.Count);
                foreach (double error in usable) deviations.Add(Math.Abs(error - center));
                deviations.Sort();
                double cutoff = Math.Max(0.08, 3.5 * 1.4826 * Median(deviations));
                inliers = usable.FindAll(delegate(double error) { return Math.Abs(error - center) <= cutoff; });
            }
            if (inliers.Count < MinimumSamples)
            {
                reason = String.Format(CultureInfo.InvariantCulture, "유효 표본 {0}/{1}개", inliers.Count, MinimumSamples);
                return 1;
            }
            double median = Median(inliers);
            if (Math.Abs(median) < MinimumBias)
            {
                reason = "중앙 오차가 3% 미만";
                return 1;
            }
            // Check sign agreement before AND after trimming, so trimming dissent cannot create consensus.
            if (!SignAgrees(usable, median) || !SignAgrees(inliers, median))
            {
                reason = "같은 쪽 오차가 75% 미만";
                return 1;
            }
            double estimate = 1 + 0.5 * (1 / (1 + median) - 1);
            reason = String.Format(CultureInfo.InvariantCulture, "유효 {0}개 · 중앙 오차 {1:+0.0%;-0.0%;0.0%}", inliers.Count, median);
            return Math.Max(GainProfile.Minimum, Math.Min(GainProfile.Maximum, estimate));
        }

        private static bool SignAgrees(List<double> values, double median)
        {
            int count = 0;
            int sign = Math.Sign(median);
            foreach (double value in values) if (sign * value >= DeadBand) count++;
            return count >= Math.Ceiling(values.Count * 0.75);
        }

        private static double Median(List<double> sorted)
        {
            int m = sorted.Count / 2;
            return (sorted.Count % 2 == 1) ? sorted[m] : (sorted[m - 1] + sorted[m]) * 0.5;
        }
    }
}
