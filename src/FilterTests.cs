using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace VectorTune
{
    internal static class FilterTests
    {
        private const string Wired = @"HID\VID_3710&PID_5406&REV_0100&MI_00&Col01";
        private const string Receiver = @"HID\VID_3710&PID_3414&MI_00";

        private static void Check(bool ok, string message)
        {
            if (!ok) throw new Exception(message);
        }

        private static void Reject<T>(Action action) where T : Exception
        {
            try { action(); }
            catch (T) { return; }
            throw new Exception("Expected " + typeof(T).Name);
        }

        private sealed class MemoryPort : IMousePort
        {
            internal readonly Dictionary<int, string> Ids = new Dictionary<int, string>();
            internal readonly List<int> Filters = new List<int>();
            internal bool Enabled;
            internal bool AcceptFilter = true;
            internal bool CanReceive = true;
            internal bool CanSend = true;
            internal int Ready = 14;
            internal int Writes;
            internal Action OnWait;
            internal MousePacket Input;
            internal MousePacket Output;
            internal MousePacket[] Multiple;
            internal int MaximumWrite = MouseFilter.BatchSize;
            internal int Verifications;
            internal readonly List<MousePacket> Delivered = new List<MousePacket>();
            private readonly MousePacket[] packets = new MousePacket[MouseFilter.BatchSize];
            internal MemoryPort() { Ids[14] = Wired; }

            public uint HardwareId(int device, byte[] buffer)
            {
                string id;
                if (!Ids.TryGetValue(device, out id)) return 0;
                if (buffer.Length < PulsarTarget.BufferSize) ++Verifications;
                if ((id.Length + 2) * 2 > buffer.Length) return 0;
                return (uint)Encoding.Unicode.GetBytes(id + "\0\0", 0, id.Length + 2, buffer, 0);
            }
            public void SetMovementFilter(int device, bool enabled)
            {
                Filters.Add(enabled ? device : -device);
                Enabled = enabled && AcceptFilter;
            }
            public ushort GetFilter(int device) { return Enabled ? MouseFilter.Movement : (ushort)0; }
            public int Wait(uint timeout)
            {
                Check(timeout > 0 && timeout <= 200, "unbounded wait");
                if (OnWait != null) OnWait();
                return Ready;
            }
            public MousePacket[] Packets { get { return packets; } }
            public int Receive(int device)
            {
                Check(device == 14, "read from unrelated mouse");
                if (!CanReceive) return 0;
                if (Multiple == null) { packets[0] = Input; return 1; }
                Array.Copy(Multiple, packets, Multiple.Length);
                return Multiple.Length;
            }
            public int Send(int device, int offset, int count)
            {
                Check(device == 14, "write to unrelated mouse");
                ++Writes;
                if (!CanSend) return 0;
                int written = Math.Min(count, MaximumWrite);
                for (int i = 0; i < written; ++i) Delivered.Add(packets[offset + i]);
                Output = packets[offset];
                return written;
            }
            internal void Run(Func<double, double, double> gain)
            {
                MouseFilter.Run(this, gain, delegate { return Writes > 0; });
            }
            internal void CheckReleased()
            {
                Check(!Enabled && Filters.Count == 2 && Filters[0] == 14 && Filters[1] == -14,
                      "filter was not exclusively set and released on slot 14");
            }
        }

        private static void Layout()
        {
            Check(Marshal.SizeOf(typeof(MousePacket)) == 20, "stroke size");
            string[] fields = { "State", "Flags", "Wheel", "X", "Y", "Information" };
            int[] offsets = { 0, 2, 4, 8, 12, 16 };
            for (int i = 0; i < fields.Length; ++i)
                Check(Marshal.OffsetOf(typeof(MousePacket), fields[i]).ToInt32() == offsets[i], fields[i]);
        }

        private static void Identification()
        {
            Check(PulsarTarget.Matches(Wired.ToLowerInvariant()), "case-insensitive wired ID");
            Check(PulsarTarget.Matches("HID_DEVICE_SYSTEM_MOUSE\0" + Receiver), "receiver ID in list");
            string[] other = {
                Wired.Replace("3710", "37100"), Wired.Replace("5406", "54060"),
                Wired.Replace("00&Col", "001&Col"), Wired.Replace("MI_00", "MI_01"),
                Wired.Replace("&MI_00", ""), Wired.Replace("VID_3710", "VID_1234"),
                Receiver.Replace("PID_3414", "PID_1234"), Receiver + "&MI_01",
                @"HID\VID_3710&PID_5406" + "\0" + @"HID\MI_00", "anything" + Receiver };
            foreach (string id in other) Check(!PulsarTarget.Matches(id), id);
        }

        private static MousePacket Packet(int x, int y)
        {
            return new MousePacket { State = 0xC09, Wheel = -120, Flags = 8,
                                     X = x, Y = y, Information = 0xFEDCBA98 };
        }

        private static void Metadata(MousePacket packet, MousePacket original)
        {
            Check(packet.State == original.State && packet.Flags == original.Flags &&
                  packet.Wheel == original.Wheel && packet.Information == original.Information,
                  "button, wheel, flags, or information changed");
        }

        private static void Gain()
        {
            RelativeGain gain = new RelativeGain(delegate { return 1.05; });
            MousePacket input = Packet(1, -1);
            int x = 0, y = 0;
            for (int i = 0; i < 1000; ++i)
            {
                MousePacket packet = gain.Apply(input);
                Metadata(packet, input);
                x += packet.X; y += packet.Y;
            }
            Check(x == 1050 && y == -1050, "fractional residual lost");

            RelativeGain half = new RelativeGain(delegate { return 0.5; });
            half.Apply(Packet(1, 0));
            MousePacket vertical = half.Apply(Packet(0, 2));
            Check(vertical.X == 0 && vertical.Y == 1, "motion generated on stationary axis");
            MousePacket click = half.Apply(Packet(0, 0));
            Metadata(click, Packet(0, 0));
            Check(click.X == 0 && click.Y == 0, "wheel or button created movement");
            MousePacket absolute = Packet(16777, 29991);
            absolute.Flags = 3;
            MousePacket result = half.Apply(absolute);
            Metadata(result, absolute);
            Check(result.X == absolute.X && result.Y == absolute.Y, "absolute packet changed");
            Check(half.Apply(Packet(1, 0)).X == 1, "carry remained after absolute coordinates");
            Reject<InvalidDataException>(delegate { gain.Apply(Packet(Int32.MaxValue, 0)); });
        }

        private static void Delivery()
        {
            MemoryPort port = new MemoryPort { Input = Packet(80, -40) };
            port.Ids[11] = Wired.Replace("MI_00", "MI_01");
            port.Run(delegate { return 1.05; });
            port.CheckReleased();
            Check(port.Writes == 1 && port.Output.X == 84 && port.Output.Y == -42, "relative counts");
            Metadata(port.Output, port.Input);

            MemoryPort changed = new MemoryPort { Input = Packet(-11, 53) };
            changed.OnWait = delegate { changed.Ids[14] = Wired.Replace("VID_3710", "VID_9999"); };
            Reject<IOException>(delegate { changed.Run(delegate { return 1.05; }); });
            Check(changed.Writes == 1 && changed.Output.X == -11 && changed.Output.Y == 53, "reused slot");
            Metadata(changed.Output, changed.Input);
            changed.CheckReleased();

            MemoryPort invalidGain = new MemoryPort { Input = Packet(20, 0) };
            Reject<InvalidDataException>(delegate { invalidGain.Run(delegate { return Double.NaN; }); });
            Check(invalidGain.Writes == 1 && invalidGain.Output.X == 20, "lost original on profile failure");
            invalidGain.CheckReleased();
        }

        private static void RefusalAndCleanup()
        {
            MemoryPort none = new MemoryPort();
            none.Ids.Clear();
            Reject<InvalidOperationException>(delegate { none.Run(delegate { return 1; }); });
            Check(none.Filters.Count == 0, "filter installed without device");
            MemoryPort two = new MemoryPort();
            two.Ids[20] = Receiver;
            Reject<InvalidOperationException>(delegate { two.Run(delegate { return 1; }); });
            Check(two.Filters.Count == 0, "filter installed on ambiguous match");
            MemoryPort[] failures = {
                new MemoryPort { AcceptFilter = false }, new MemoryPort { Ready = 19 },
                new MemoryPort { CanReceive = false }, new MemoryPort { CanSend = false } };
            foreach (MemoryPort port in failures)
            {
                Reject<IOException>(delegate { port.Run(delegate { return 1; }); });
                port.CheckReleased();
            }
        }

        private static void BatchedInput()
        {
            MousePacket[] input = new MousePacket[MouseFilter.BatchSize];
            for (int i = 0; i < input.Length; ++i) input[i] = Packet(i * 20, -i * 20);
            MemoryPort port = new MemoryPort { Multiple = input, MaximumWrite = 23 };
            port.Run(delegate { return 1.05; });
            port.CheckReleased();
            Check(port.Verifications == 1 && port.Delivered.Count == input.Length, "batch identity or count");
            for (int i = 0; i < input.Length; ++i)
            {
                Check(port.Delivered[i].X == i * 21 && port.Delivered[i].Y == -i * 21, "partial write order");
                Metadata(port.Delivered[i], input[i]);
            }

            MemoryPort fail = new MemoryPort { Multiple = input, MaximumWrite = 5 };
            Reject<InvalidDataException>(delegate
            {
                fail.Run(delegate(double x, double y) { return x == 80 ? Double.NaN : 1.05; });
            });
            Check(fail.Delivered.Count == input.Length, "incomplete batch on transform error");
            for (int i = 0; i < input.Length; ++i)
                Check(fail.Delivered[i].X == input[i].X && fail.Delivered[i].Y == input[i].Y, "partial transform");
            fail.CheckReleased();

            MemoryPort cancel = new MemoryPort { Multiple = input };
            bool stop = false;
            cancel.OnWait = delegate { stop = true; };
            MouseFilter.Run(cancel, delegate { throw new Exception("transformed during shutdown"); }, delegate { return stop; });
            Check(cancel.Delivered.Count == input.Length, "cancel lost input");
            cancel.CheckReleased();
        }

        public static int Main()
        {
            try
            {
                Layout(); Identification(); Gain(); Delivery(); RefusalAndCleanup(); BatchedInput();
                Console.WriteLine("PASS FilterTests (6 groups, simulated input)");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
        }
    }
}
