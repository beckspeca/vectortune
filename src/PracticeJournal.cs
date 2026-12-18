using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Xml;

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
            string path = PathFor(folder, devicePath, dpi);
            return Read(path, dpi);
        }

        // Raised only when the file's JSON, array lengths or gain ranges are damaged.
        // Access errors, locks and files written by a newer version are not corruption.
        internal sealed class CorruptException : IOException
        {
            internal CorruptException(string message) : base(message) { }
        }

        static PracticeJournal Read(string path, int dpi)
        {
            try
            {
                using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                {
                    // A future journal can grow beyond the v1 limit. Leave it in place.
                    if (input.Length > 4096) throw new InvalidDataException("이 버전에서 읽을 수 있는 기록 크기를 초과했어요. 원본을 보존했어요.");
                    if (input.Length == 0) throw new CorruptException("저장된 연습 기록이 비어 있어요.");
                    var bytes = new BinaryReader(input).ReadBytes((int)input.Length);
                    CheckVersion(bytes);
                    Entry value;
                    using (var memory = new MemoryStream(bytes))
                        value = (Entry)new DataContractJsonSerializer(typeof(Entry)).ReadObject(memory);
                    Guid revision;
                    if (value == null || value.Version != 1 || value.Dpi != dpi || value.Sessions < 1 ||
                        !Guid.TryParseExact(value.Revision, "N", out revision))
                        throw new CorruptException("저장된 개인화 연습 기록이 손상됐어요.");
                    return new PracticeJournal(path, value);
                }
            }
            catch (FileNotFoundException) { return Empty(path, dpi); }
            catch (DirectoryNotFoundException) { return Empty(path, dpi); }
            catch (Exception ex)
            {
                if (!(ex is SerializationException || ex is System.Xml.XmlException || ex is FormatException ||
                      ex is InvalidCastException || ex is OverflowException || ex is ArgumentException)) throw;
                throw new CorruptException("저장한 개인화 연습 기록이 손상됐어요.");
            }
        }

        static void CheckVersion(byte[] bytes)
        {
            using (var reader = JsonReaderWriterFactory.CreateJsonReader(bytes, XmlDictionaryReaderQuotas.Max))
            {
                reader.MoveToContent();
                reader.ReadStartElement();
                while (reader.MoveToContent() == XmlNodeType.Element)
                {
                    if (reader.LocalName == "Version")
                    {
                        reader.ReadStartElement();
                        if (reader.ReadContentAsDecimal() > 1)
                            throw new InvalidDataException("더 새로운 버전의 VectorTune이 만든 기록이라 열지 않아요.");
                        return;
                    }
                    reader.Skip();
                }
            }
        }

        internal static string PathFor(string folder, string devicePath, int dpi)
        {
            if (String.IsNullOrWhiteSpace(devicePath))
                throw new InvalidOperationException("마우스 장치 경로를 확인할 수 없어요.");
            string name;
            using (var hash = SHA256.Create())
                name = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(devicePath.ToUpperInvariant()))).Replace("-", "");
            return Path.Combine(folder, name + "-" + dpi.ToString(CultureInfo.InvariantCulture) + ".json");
        }

        // Moves a damaged journal aside (never deletes it) and returns a fresh empty one.
        // If the file turned out healthy or was replaced meanwhile, nothing is moved.
        internal static PracticeJournal Archive(string folder, string devicePath, int dpi)
        {
            string path = PathFor(folder, devicePath, dpi);
            Directory.CreateDirectory(folder);
            using (var guard = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
            {
                try { return Read(path, dpi); }
                catch (CorruptException) { }
                string archive = path + ".bad-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) +
                    "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                File.Move(path, archive);
                return Empty(path, dpi);
            }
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
