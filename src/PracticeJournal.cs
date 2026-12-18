using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;

namespace VectorTune
{
    // One local journal per Windows device path and DPI. Only a finished practice or
    // an explicit undo advances the revision. Stored gains are absolute multipliers.
    internal sealed class PracticeJournal
    {
        [DataContract]
        sealed class Entry
        {
            [DataMember(IsRequired = true)] public int Version;
            [DataMember(IsRequired = true)] public int Dpi;
            [DataMember(IsRequired = true)] public int Sessions;
            [DataMember(IsRequired = true)] public string Revision;
            [DataMember(IsRequired = true)] public double[] Gains;
            [DataMember] public double[] Previous;
        }

        readonly string path;
        readonly Entry entry;
        internal readonly GainProfile Current, Previous;
        internal int Sessions { get { return entry.Sessions; } }

        PracticeJournal(string path, Entry entry)
        {
            this.path = path;
            this.entry = entry;
            Current = new GainProfile(entry.Gains, entry.Dpi);
            if (entry.Previous != null) Previous = new GainProfile(entry.Previous, entry.Dpi);
        }

        internal static PracticeJournal Open(string folder, string devicePath, int dpi)
        {
            if (String.IsNullOrWhiteSpace(devicePath))
                throw new InvalidOperationException("마우스 장치 경로를 확인할 수 없어요.");
            string name;
            using (var hash = SHA256.Create())
                name = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(devicePath.ToUpperInvariant()))).Replace("-", "");
            string path = Path.Combine(folder, name + "-" + dpi.ToString(CultureInfo.InvariantCulture) + ".json");
            return Read(path, dpi);
        }

        static PracticeJournal Read(string path, int dpi)
        {
            Entry value;
            try
            {
                using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                {
                    if (input.Length < 2 || input.Length > 4096) throw new InvalidDataException("연습 기록 크기가 잘못됐어요.");
                    value = (Entry)new DataContractJsonSerializer(typeof(Entry)).ReadObject(input);
                }
            }
            catch (FileNotFoundException) { return Empty(path, dpi); }
            catch (DirectoryNotFoundException) { return Empty(path, dpi); }
            Guid revision;
            if (value == null || value.Version != 1 || value.Dpi != dpi || value.Sessions < 1 ||
                !Guid.TryParseExact(value.Revision, "N", out revision))
                throw new InvalidDataException("저장한 개인화 연습 기록을 읽을 수 없어요.");
            return new PracticeJournal(path, value);
        }

        static PracticeJournal Empty(string path, int dpi)
        {
            return new PracticeJournal(path, new Entry { Version = 1, Dpi = dpi, Gains = GainProfile.Identity().Gains });
        }

        internal PracticeJournal Finish(GainProfile next)
        {
            if (next.ReferenceDpi != entry.Dpi) throw new ArgumentException("연습 DPI가 다릅니다.");
            bool changed = !Current.Gains.SequenceEqual(next.Gains);
            return Write(next.Gains, changed ? Current.Gains : entry.Previous, checked(Sessions + 1));
        }

        internal PracticeJournal Undo()
        {
            if (Previous == null) throw new InvalidOperationException("되돌릴 보정이 없어요.");
            return Write(Previous.Gains, null, Sessions);
        }

        PracticeJournal Write(double[] gains, double[] previous, int count)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using (var guard = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
            {
                if (Read(path, entry.Dpi).entry.Revision != entry.Revision)
                    throw new InvalidOperationException("다른 창에서 기록이 바뀌었어요. 개인화 연습을 다시 시작하세요.");
                var value = new Entry { Version = 1, Dpi = entry.Dpi, Sessions = count,
                    Revision = Guid.NewGuid().ToString("N"), Gains = gains, Previous = previous };
                AtomicFile.Write(path, stream => new DataContractJsonSerializer(typeof(Entry)).WriteObject(stream, value));
                return new PracticeJournal(path, value);
            }
        }
    }
}
