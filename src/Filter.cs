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
    internal struct StrokePacket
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

        internal StrokePacket Apply(StrokePacket packet)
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
        StrokePacket[] Packets { get; }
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
            StrokePacket[] packets = port.Packets;
            StrokePacket[] transformed = new StrokePacket[packets.Length];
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
        private readonly StrokePacket[] packets = new StrokePacket[MouseFilter.BatchSize];
        private readonly int packetBytes = Marshal.SizeOf(typeof(StrokePacket));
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
        public StrokePacket[] Packets { get { return packets; } }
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

        // The UI closes our stdin (or sends STOP) to ask for a graceful stop. EOF also covers a crashed parent.
        internal static void WatchStdin(TextReader input, Action stop)
        {
            Thread watcher = new Thread(delegate()
            {
                try
                {
                    while (true)
                    {
                        string line = input.ReadLine();
                        if (line == null || line == "STOP") break;
                    }
                }
                catch (Exception) { }
                stop();
            });
            watcher.IsBackground = true;
            watcher.Start();
        }

        public static int Main(string[] args)
        {
            bool fromUi = args.Length == 2 && String.Equals(args[1], "--from-ui", StringComparison.Ordinal);
            bool managed = args.Length == 2 && String.Equals(args[1], "--managed", StringComparison.Ordinal);
            if (args.Length != 1 && !fromUi && !managed)
            {
                Console.Error.WriteLine("사용법: VectorTune.Filter.exe <프로필 경로> [--from-ui | --managed]");
                return 2;
            }
            try
            {
                if (managed)
                {
                    try { Console.OutputEncoding = new UTF8Encoding(false); } catch (Exception) { }
                    try { Console.Error.Flush(); } catch (Exception) { }
                }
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
                            if (managed) WatchStdin(Console.In, delegate { stopping = true; });
                            using (InterceptionPort port = new InterceptionPort())
                                MouseFilter.Run(port, profile.Gain, delegate { return stopping; },
                                    delegate(int device)
                                    {
                                        if (managed)
                                        {
                                            Console.WriteLine("READY\t" + device);
                                            Console.Out.Flush();
                                        }
                                        else Console.WriteLine("Pulsar 마우스 {0}번의 보정을 시작했습니다. Ctrl+C로 종료하세요.", device);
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

    // ---- Supervision of a filter child process (used by the main window) ----

    internal enum FilterState { Idle, Starting, On, Stopping }

    internal interface IFilterChild : IDisposable
    {
        event Action<string> Output;
        event Action<string> Error;
        event Action<int> Exited;
        void Begin();
        void RequestStop();
        void Kill();
        bool WaitForExit(int milliseconds);
    }

    // Runs a child so that it cannot outlive this process: the job handle kills it when we die,
    // and closing its stdin lets a healthy child stop gracefully first.
    internal sealed class ProcessChild : IFilterChild
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimits
        {
            internal long PerProcessUserTimeLimit; internal long PerJobUserTimeLimit; internal uint LimitFlags;
            internal UIntPtr MinimumWorkingSetSize; internal UIntPtr MaximumWorkingSetSize; internal uint ActiveProcessLimit;
            internal UIntPtr Affinity; internal uint PriorityClass; internal uint SchedulingClass;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            internal ulong Read, Write, Other, ReadBytes, WriteBytes, OtherBytes;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimits
        {
            internal BasicLimits Basic; internal IoCounters Io; internal UIntPtr ProcessMemory; internal UIntPtr JobMemory;
            internal UIntPtr PeakProcessMemory; internal UIntPtr PeakJobMemory;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObjectW(IntPtr attributes, string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimits info, int size);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        private readonly Process process;
        private IntPtr job;
        private int exitReported;
        private bool disposed;
        public event Action<string> Output;
        public event Action<string> Error;
        public event Action<int> Exited;

        internal ProcessChild(string exe, string arguments, string workingDirectory)
        {
            ProcessStartInfo info = new ProcessStartInfo(exe, arguments);
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.WorkingDirectory = workingDirectory;
            info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
            info.StandardOutputEncoding = info.StandardErrorEncoding = new UTF8Encoding(false);
            process = new Process();
            process.StartInfo = info;
            process.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
            { if (e.Data != null) Raise(Output, e.Data); };
            process.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
            { if (e.Data != null) Raise(Error, e.Data); };
            process.Exited += delegate
            {
                try { process.WaitForExit(); } catch (Exception) { } // flush the async readers first
                int code = -1;
                try { code = process.ExitCode; } catch (Exception) { }
                if (Interlocked.Exchange(ref exitReported, 1) == 0 && Exited != null && !disposed) Exited(code);
            };
        }

        // Starts only after the owner subscribed, so no output or exit is missed.
        public void Begin()
        {
            process.Start();
            AttachToJob();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            process.EnableRaisingEvents = true;
        }

        internal int ProcessId { get { return process.Id; } }

        private static void Raise(Action<string> handler, string text)
        {
            if (handler != null) handler(text);
        }

        // Best effort: the stdin EOF path still stops a healthy child if a job cannot be created.
        private void AttachToJob()
        {
            try
            {
                job = CreateJobObjectW(IntPtr.Zero, null);
                if (job == IntPtr.Zero) return;
                ExtendedLimits limits = new ExtendedLimits();
                limits.Basic.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                if (!SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf(typeof(ExtendedLimits))) ||
                    !AssignProcessToJobObject(job, process.Handle))
                { CloseHandle(job); job = IntPtr.Zero; }
            }
            catch (Exception) { if (job != IntPtr.Zero) { CloseHandle(job); job = IntPtr.Zero; } }
        }

        public void RequestStop()
        {
            try
            {
                process.StandardInput.WriteLine("STOP");
                process.StandardInput.Close();
            }
            catch (Exception) { }
        }

        public void Kill()
        {
            try { if (!process.HasExited) process.Kill(); } catch (Exception) { }
        }

        public bool WaitForExit(int milliseconds)
        {
            try { return process.WaitForExit(milliseconds); } catch (Exception) { return true; }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            // Closing the job handle terminates a child that is still running.
            if (job != IntPtr.Zero) { CloseHandle(job); job = IntPtr.Zero; }
            try { process.Dispose(); } catch (Exception) { }
        }
    }

    // Not thread-safe by design: callers pass a `post` that marshals child callbacks onto their own thread.
    internal sealed class FilterSupervisor : IDisposable
    {
        internal const int StartTimeoutMilliseconds = 10000;
        internal const int StopTimeoutMilliseconds = 3000;
        private readonly Func<string, IFilterChild> launch;
        private readonly Action<Action> post;
        private readonly Func<long> clock;
        private IFilterChild child;
        private FilterState state;
        private long deadline;
        private string lastError;
        private bool quiet;
        internal event Action<FilterState, string> Changed;

        internal FilterSupervisor(Func<string, IFilterChild> launch, Action<Action> post, Func<long> clock)
        {
            this.launch = launch;
            this.post = post ?? delegate(Action a) { a(); };
            Stopwatch elapsed = Stopwatch.StartNew();
            this.clock = clock ?? delegate { return elapsed.ElapsedMilliseconds; };
        }

        internal FilterState State { get { return state; } }
        internal bool Busy { get { return state != FilterState.Idle; } }
        internal int Device { get; private set; }

        private void Raise(string message)
        {
            if (!quiet && Changed != null) Changed(state, message);
        }

        internal bool Start(string profilePath)
        {
            if (state != FilterState.Idle) throw new InvalidOperationException("이미 보정을 켜는 중이거나 켜져 있어요.");
            lastError = null;
            Device = 0;
            IFilterChild created;
            try { created = launch(profilePath); }
            catch (Exception e)
            {
                Raise("보정 프로그램을 시작하지 못했어요 · " + e.Message);
                return false;
            }
            child = created;
            state = FilterState.Starting;
            deadline = clock() + StartTimeoutMilliseconds;
            created.Output += delegate(string line) { post(delegate { HandleOutput(created, line); }); };
            created.Error += delegate(string line) { post(delegate { HandleError(created, line); }); };
            created.Exited += delegate(int code) { post(delegate { HandleExit(created, code); }); };
            try { created.Begin(); }
            catch (Exception e)
            {
                child = null;
                state = FilterState.Idle;
                try { created.Dispose(); } catch (Exception) { }
                Raise("보정 프로그램을 시작하지 못했어요 · " + e.Message);
                return false;
            }
            Raise("마우스와 필터를 준비하는 중이에요…");
            return true;
        }

        private void HandleOutput(IFilterChild source, string line)
        {
            if (source != child || state != FilterState.Starting || String.IsNullOrEmpty(line)) return;
            int device;
            string[] parts = line.Split('\t');
            if (parts.Length != 2 || parts[0] != "READY" || !Int32.TryParse(parts[1], out device) ||
                device < PulsarTarget.FirstMouse || device > PulsarTarget.LastMouse) return;
            Device = device;
            state = FilterState.On;
            Raise("Pulsar 마우스" + (Device > 0 ? " " + Device + "번" : "") + "에 방향별 보정을 적용 중이에요. 같은 버튼으로 해제할 수 있어요.");
        }

        private void HandleError(IFilterChild source, string line)
        {
            if (source != child || String.IsNullOrWhiteSpace(line)) return;
            lastError = line.Trim();
        }

        private void HandleExit(IFilterChild source, int code)
        {
            if (source != child) return;
            FilterState previous = state;
            child = null;
            state = FilterState.Idle;
            try { source.Dispose(); } catch (Exception) { }
            string detail = String.IsNullOrEmpty(lastError) ? "종료 코드 " + code : lastError;
            if (previous == FilterState.Stopping) Raise("보정을 해제했어요. 마우스는 기본 동작으로 돌아왔어요.");
            else if (previous == FilterState.Starting) Raise("보정을 켜지 못했어요 · " + detail);
            else Raise("보정이 예기치 않게 중지됐어요. 마우스는 기본 동작으로 돌아왔어요 · " + detail);
        }

        internal void Stop()
        {
            if (child == null || (state != FilterState.Starting && state != FilterState.On)) return;
            state = FilterState.Stopping;
            deadline = clock() + StopTimeoutMilliseconds;
            child.RequestStop();
            Raise("보정을 해제하는 중이에요…");
        }

        // Call periodically while Busy to enforce start and stop deadlines.
        internal void Tick()
        {
            IFilterChild current = child;
            if (current == null || (state != FilterState.Starting && state != FilterState.Stopping)) return;
            if (clock() - deadline < 0) return;
            if (state == FilterState.Starting && lastError == null) lastError = "준비 시간이 초과됐어요.";
            bool wasStarting = state == FilterState.Starting;
            current.Kill();
            if (child != current) return;
            if (current.WaitForExit(100))
            {
                HandleExit(current, -1);
                return;
            }
            state = FilterState.Stopping;
            deadline = clock() + StopTimeoutMilliseconds;
            if (wasStarting || lastError != "종료 확인 중")
                Raise("보정 프로그램이 종료되기를 기다리는 중이에요.");
            lastError = "종료 확인 중";
        }

        // Synchronous release for window closing: graceful first, then forced.
        internal void Shutdown()
        {
            IFilterChild current = child;
            if (current == null) return;
            quiet = true;
            try
            {
                current.RequestStop();
                if (!current.WaitForExit(2000))
                {
                    current.Kill();
                    current.WaitForExit(1000);
                }
            }
            finally
            {
                bool disposedByExit = child != current;
                child = null;
                state = FilterState.Idle;
                if (!disposedByExit) { try { current.Dispose(); } catch (Exception) { } }
                quiet = false;
            }
        }

        public void Dispose() { Shutdown(); }
    }
}
