using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace VectorTune
{
    // The public InterceptionMouseStroke ABI. Sequential layout aligns X at byte 8.
    [StructLayout(LayoutKind.Sequential)]
    internal struct MousePacket
    {
        internal ushort State;
        internal ushort Flags;
        internal short Wheel;
        internal int X;
        internal int Y;
        internal uint Information;
    }

    internal sealed class RelativeGain
    {
        private readonly Func<double, double, double> gain;
        private double carryX;
        private double carryY;

        internal RelativeGain(Func<double, double, double> gain) { this.gain = gain; }

        internal MousePacket Apply(MousePacket packet)
        {
            if ((packet.Flags & 1) != 0)
            {
                carryX = carryY = 0;
                return packet;
            }
            if (packet.X == 0 && packet.Y == 0) return packet;

            double factor = gain(packet.X, packet.Y);
            if (!(factor > 0) || Double.IsInfinity(factor))
                throw new InvalidDataException("프로필에서 유효한 배율을 계산할 수 없습니다.");
            packet.X = Scale(packet.X, factor, ref carryX);
            packet.Y = Scale(packet.Y, factor, ref carryY);
            return packet;
        }

        private static int Scale(int count, double factor, ref double carry)
        {
            if (count == 0) return 0;
            double exact = count * factor + carry;
            double rounded = Math.Round(exact, MidpointRounding.AwayFromZero);
            if (rounded < Int32.MinValue || rounded > Int32.MaxValue)
                throw new InvalidDataException("보정한 이동량이 장치의 정수 범위를 넘었습니다.");
            carry = exact - rounded;
            return (int)rounded;
        }
    }

    internal interface IMousePort
    {
        uint HardwareId(int device, byte[] buffer);
        void SetMovementFilter(int device, bool enabled);
        ushort GetFilter(int device);
        int Wait(uint milliseconds);
        MousePacket[] Packets { get; }
        int Receive(int device);
        int Send(int device, int offset, int count);
    }

    internal sealed class PulsarTarget
    {
        internal const int FirstMouse = 11;
        internal const int LastMouse = 20;
        internal const int BufferSize = 8192;
        internal readonly int Device;
        private readonly byte[] identity;
        private readonly byte[] verification;

        private PulsarTarget(int device, byte[] data, int count)
        {
            Device = device;
            identity = new byte[count];
            Buffer.BlockCopy(data, 0, identity, 0, count);
            // A larger replacement ID must not appear equal as a truncated prefix.
            verification = new byte[count + sizeof(char)];
        }

        internal static bool Matches(string hardwareIds)
        {
            // Each member of a Windows hardware ID list must stand on its own.
            foreach (string entry in hardwareIds.Split('\0'))
            {
                string id = entry.ToUpperInvariant();
                if (!id.StartsWith(@"HID\", StringComparison.Ordinal) &&
                    !id.StartsWith(@"USB\", StringComparison.Ordinal)) continue;
                string[] tokens = id.Substring(4).Split('&');
                if (ExactField(tokens, "VID_", "VID_3710") &&
                    (ExactField(tokens, "PID_", "PID_5406") || ExactField(tokens, "PID_", "PID_3414")) &&
                    ExactField(tokens, "MI_", "MI_00")) return true;
            }
            return false;
        }

        private static bool ExactField(string[] tokens, string prefix, string value)
        {
            bool found = false;
            foreach (string token in tokens)
            {
                if (!token.StartsWith(prefix, StringComparison.Ordinal)) continue;
                if (found || token != value) return false;
                found = true;
            }
            return found;
        }

        internal static PulsarTarget Select(IMousePort port, byte[] buffer)
        {
            PulsarTarget selected = null;
            for (int device = FirstMouse; device <= LastMouse; ++device)
            {
                uint count = port.HardwareId(device, buffer);
                if (count == 0 || count >= buffer.Length || (count & 1) != 0) continue;
                if (!Matches(Encoding.Unicode.GetString(buffer, 0, (int)count))) continue;
                if (selected != null)
                    throw new InvalidOperationException("지원되는 Pulsar 마우스가 여러 개입니다. 한 개만 연결하세요.");
                selected = new PulsarTarget(device, buffer, (int)count);
            }
            if (selected == null)
                throw new InvalidOperationException("지원되는 Pulsar 마우스 인터페이스(MI_00)를 찾을 수 없습니다.");
            return selected;
        }

        internal bool IsCurrent(IMousePort port)
        {
            uint count = port.HardwareId(Device, verification);
            if (count != identity.Length) return false;
            for (int i = 0; i < identity.Length; ++i)
                if (verification[i] != identity[i]) return false;
            return true;
        }
    }

    internal static class MouseFilter
    {
        internal const ushort Movement = 0x1000;
        internal const int BatchSize = 128;

        internal static void Run(IMousePort port, Func<double, double, double> gain, Func<bool> stopping,
                                 Action<int> started = null)
        {
            byte[] idBuffer = new byte[PulsarTarget.BufferSize];
            PulsarTarget target = PulsarTarget.Select(port, idBuffer);
            int device = target.Device;
            RelativeGain transform = new RelativeGain(gain);
            MousePacket[] packets = port.Packets;
            MousePacket[] transformed = new MousePacket[packets.Length];
            Stopwatch check = Stopwatch.StartNew();
            Stopwatch waiting = new Stopwatch();
            try
            {
                port.SetMovementFilter(device, true);
                if (port.GetFilter(device) != Movement)
                    throw new IOException("선택한 마우스의 이동 필터를 활성화할 수 없습니다.");
                if (started != null) started(device);
                while (!stopping())
                {
                    // Also detect unplugging or a second matching mouse while idle.
                    if (check.ElapsedMilliseconds >= 1000)
                    {
                        if (PulsarTarget.Select(port, idBuffer).Device != device ||
                            !target.IsCurrent(port) || port.GetFilter(device) != Movement)
                            throw new IOException("마우스 연결이나 필터가 변경되어 중지했습니다.");
                        check.Restart();
                    }
                    waiting.Restart();
                    int ready = port.Wait(100);
                    if (ready == 0)
                    {
                        // The public API maps both WAIT_FAILED and WAIT_TIMEOUT to zero.
                        if (waiting.ElapsedMilliseconds < 50)
                            throw new IOException("마우스 입력을 기다리는 중 오류가 발생했습니다.");
                        continue;
                    }
                    if (ready != device)
                        throw new IOException("선택하지 않은 장치에서 알림이 발생해 필터를 중지했습니다.");
                    int count = port.Receive(device);
                    if (count < 1 || count > packets.Length)
                        throw new IOException("마우스 입력을 읽을 수 없습니다.");
                    try
                    {
                        // One identity query per ready batch; no timer delays input to fill it.
                        if (!target.IsCurrent(port))
                            throw new IOException("마우스 식별 정보가 바뀌어 필터를 중지했습니다.");
                        if (!stopping())
                        {
                            for (int i = 0; i < count; ++i) transformed[i] = transform.Apply(packets[i]);
                            // Keep the entire original batch intact if any transform fails.
                            Array.Copy(transformed, packets, count);
                        }
                    }
                    finally
                    {
                        int sent = 0;
                        while (sent < count)
                        {
                            int written = port.Send(device, sent, count - sent);
                            if (written < 1 || written > count - sent)
                                throw new IOException("마우스 입력 전달에 실패해 필터를 중지했습니다.");
                            sent += written;
                        }
                    }
                }
            }
            finally { port.SetMovementFilter(device, false); }
        }
    }

    // Bind to explicit exports in the optional x64 DLL beside this executable.
    // ABI: https://github.com/oblitum/Interception/blob/master/library/interception.h
    internal sealed class InterceptionPort : IMousePort, IDisposable
    {
        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryExW(string filename, IntPtr reserved, uint flags);
        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);
        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern bool FreeLibrary(IntPtr module);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr CreateContext();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void DestroyContext(IntPtr context);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Predicate(int device);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SetFilterFn(IntPtr context, Predicate predicate, ushort filter);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate ushort GetFilterFn(IntPtr context, int device);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint ReadIdFn(IntPtr context, int device, [Out] byte[] data, uint size);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int WaitFn(IntPtr context, uint milliseconds);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int PacketFn(IntPtr context, int device, IntPtr packets, uint count);

        private IntPtr module;
        private IntPtr context;
        private readonly DestroyContext destroy;
        private readonly SetFilterFn setFilter;
        private readonly GetFilterFn getFilter;
        private readonly ReadIdFn readId;
        private readonly WaitFn wait;
        private readonly PacketFn receive;
        private readonly PacketFn send;
        private readonly MousePacket[] packets = new MousePacket[MouseFilter.BatchSize];
        private readonly int packetBytes = Marshal.SizeOf(typeof(MousePacket));
        private GCHandle packetPin;
        private IntPtr packetAddress;

        internal InterceptionPort()
        {
            if (IntPtr.Size != 8) throw new PlatformNotSupportedException("x64 프로세스가 필요합니다.");
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "interception.dll");
            if (!File.Exists(path)) throw new FileNotFoundException("선택 구성 요소인 x64 interception.dll을 실행 파일 옆에서 찾을 수 없습니다.", path);
            const uint LoadLibrarySearchSystem32 = 0x800;
            module = LoadLibraryExW(path, IntPtr.Zero, LoadLibrarySearchSystem32);
            if (module == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "x64 interception.dll을 불러올 수 없습니다.");
            try
            {
                CreateContext create = Export<CreateContext>("interception_create_context");
                destroy = Export<DestroyContext>("interception_destroy_context");
                setFilter = Export<SetFilterFn>("interception_set_filter");
                getFilter = Export<GetFilterFn>("interception_get_filter");
                readId = Export<ReadIdFn>("interception_get_hardware_id");
                wait = Export<WaitFn>("interception_wait_with_timeout");
                receive = Export<PacketFn>("interception_receive");
                send = Export<PacketFn>("interception_send");
                packetPin = GCHandle.Alloc(packets, GCHandleType.Pinned);
                packetAddress = packetPin.AddrOfPinnedObject();
                context = create();
                if (context == IntPtr.Zero)
                    throw new IOException("Interception 드라이버에 연결할 수 없습니다. 드라이버 설치 상태를 확인하세요.");
            }
            catch { Dispose(); throw; }
        }

        private T Export<T>(string name) where T : class
        {
            IntPtr address = GetProcAddress(module, name);
            if (address == IntPtr.Zero) throw new EntryPointNotFoundException(name);
            return (T)(object)Marshal.GetDelegateForFunctionPointer(address, typeof(T));
        }

        public uint HardwareId(int device, byte[] buffer) { return readId(context, device, buffer, (uint)buffer.Length); }
        public ushort GetFilter(int device) { return getFilter(context, device); }
        public void SetMovementFilter(int device, bool enabled)
        {
            setFilter(context, delegate(int id) { return id == device ? 1 : 0; }, enabled ? MouseFilter.Movement : (ushort)0);
        }
        public int Wait(uint milliseconds) { return wait(context, milliseconds); }
        public MousePacket[] Packets { get { return packets; } }
        public int Receive(int device) { return receive(context, device, packetAddress, (uint)packets.Length); }
        public int Send(int device, int offset, int count)
        {
            return send(context, device, IntPtr.Add(packetAddress, offset * packetBytes), (uint)count);
        }

        public void Dispose()
        {
            if (context != IntPtr.Zero) { destroy(context); context = IntPtr.Zero; }
            if (packetPin.IsAllocated) packetPin.Free();
            if (module != IntPtr.Zero) { FreeLibrary(module); module = IntPtr.Zero; }
        }
    }

    internal static class FilterProgram
    {
        private static volatile bool stopping;

        private static void Cancel(object sender, ConsoleCancelEventArgs args)
        {
            args.Cancel = true;
            stopping = true;
        }

        public static int Main(string[] args)
        {
            bool fromUi = args.Length == 2 && String.Equals(args[1], "--from-ui", StringComparison.Ordinal);
            if (args.Length != 1 && !fromUi)
            {
                Console.Error.WriteLine("사용법: VectorTune.Filter.exe <프로필 경로> [--from-ui]");
                return 2;
            }
            try
            {
                GainProfile profile = GainProfile.Load(args[0]);
                using (Mutex owner = new Mutex(false, @"Local\VectorTune.InputOwner.v1"))
                {
                    bool acquired;
                    try { acquired = owner.WaitOne(0); }
                    catch (AbandonedMutexException) { acquired = true; }
                    if (!acquired)
                        throw new InvalidOperationException("이미 측정 또는 보정 중입니다. 먼저 해당 작업을 종료하세요.");
                    try
                    {
                        stopping = false;
                        Console.CancelKeyPress += Cancel;
                        try
                        {
                            using (InterceptionPort port = new InterceptionPort())
                                MouseFilter.Run(port, profile.Gain, delegate { return stopping; },
                                    delegate(int device)
                                    {
                                        Console.WriteLine("Pulsar 마우스 {0}번의 보정을 시작했습니다. Ctrl+C로 종료하세요.", device);
                                    });
                        }
                        finally { Console.CancelKeyPress -= Cancel; }
                    }
                    finally { owner.ReleaseMutex(); }
                }
                return 0;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine(e.Message);
                if (fromUi)
                {
                    Console.Error.WriteLine("Enter를 누르면 닫힙니다.");
                    Console.ReadLine();
                }
                return 1;
            }
        }
    }
}
