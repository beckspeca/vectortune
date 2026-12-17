using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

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
            internal StrokePacket Input;
            internal StrokePacket Output;
            internal StrokePacket[] Multiple;
            internal int MaximumWrite = MouseFilter.BatchSize;
            internal int Verifications;
            internal readonly List<StrokePacket> Delivered = new List<StrokePacket>();
            private readonly StrokePacket[] packets = new StrokePacket[MouseFilter.BatchSize];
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
            public StrokePacket[] Packets { get { return packets; } }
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
            Check(Marshal.SizeOf(typeof(StrokePacket)) == 20, "stroke size");
            string[] fields = { "State", "Flags", "Wheel", "X", "Y", "Information" };
            int[] offsets = { 0, 2, 4, 8, 12, 16 };
            for (int i = 0; i < fields.Length; ++i)
                Check(Marshal.OffsetOf(typeof(StrokePacket), fields[i]).ToInt32() == offsets[i], fields[i]);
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

        private static StrokePacket Packet(int x, int y)
        {
            return new StrokePacket { State = 0xC09, Wheel = -120, Flags = 8,
                                     X = x, Y = y, Information = 0xFEDCBA98 };
        }

        private static void Metadata(StrokePacket packet, StrokePacket original)
        {
            Check(packet.State == original.State && packet.Flags == original.Flags &&
                  packet.Wheel == original.Wheel && packet.Information == original.Information,
                  "button, wheel, flags, or information changed");
        }

        private static void Gain()
        {
            RelativeGain gain = new RelativeGain(delegate { return 1.05; });
            StrokePacket input = Packet(1, -1);
            int x = 0, y = 0;
            for (int i = 0; i < 1000; ++i)
            {
                StrokePacket packet = gain.Apply(input);
                Metadata(packet, input);
                x += packet.X; y += packet.Y;
            }
            Check(x == 1050 && y == -1050, "fractional residual lost");

            RelativeGain half = new RelativeGain(delegate { return 0.5; });
            half.Apply(Packet(1, 0));
            StrokePacket vertical = half.Apply(Packet(0, 2));
            Check(vertical.X == 0 && vertical.Y == 1, "motion generated on stationary axis");
            StrokePacket click = half.Apply(Packet(0, 0));
            Metadata(click, Packet(0, 0));
            Check(click.X == 0 && click.Y == 0, "wheel or button created movement");
            StrokePacket absolute = Packet(16777, 29991);
            absolute.Flags = 3;
            StrokePacket result = half.Apply(absolute);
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
            StrokePacket[] input = new StrokePacket[MouseFilter.BatchSize];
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


        private sealed class FakeChild : IFilterChild
        {
            public event Action<string> Output;
            public event Action<string> Error;
            public event Action<int> Exited;
            internal int StopRequests, Kills, Disposals;
            internal bool ExitsOnKill = true;
            internal bool Dead;
            internal bool FailBegin;
            public void Begin() { if (FailBegin) throw new IOException("시작 실패"); }
            public void RequestStop() { ++StopRequests; }
            public void Kill() { ++Kills; if (ExitsOnKill) { Dead = true; Exited(137); } }
            public bool WaitForExit(int ms) { return Dead; }
            public void Dispose() { ++Disposals; }
            internal void Say(string line) { Output(line); }
            internal void Complain(string line) { Error(line); }
            internal void Exit(int code) { Dead = true; Exited(code); }
        }

        private sealed class Harness
        {
            internal FakeChild Child;
            internal long Now;
            internal readonly List<string> Log = new List<string>();
            internal readonly FilterSupervisor Supervisor;
            internal int Launches;
            internal bool FailBegin;
            internal Harness(bool failLaunch)
            {
                Supervisor = new FilterSupervisor(delegate(string path)
                {
                    ++Launches;
                    if (failLaunch) throw new FileNotFoundException("VectorTune.Filter.exe 없음");
                    Child = new FakeChild { FailBegin = FailBegin };
                    return Child;
                }, null, delegate { return Now; });
                Supervisor.Changed += delegate(FilterState state, string message) { Log.Add(state + ":" + message); };
            }
        }

        private static void SupervisorLifecycle()
        {
            Harness h = new Harness(false);
            Check(!h.Supervisor.Busy, "idle at start");
            Check(h.Supervisor.Start("p.json") && h.Supervisor.State == FilterState.Starting && h.Supervisor.Busy, "starting");
            Reject<InvalidOperationException>(delegate { h.Supervisor.Start("p.json"); });
            Check(h.Launches == 1, "second launch while busy");
            h.Child.Say("noise");
            h.Child.Say("READYjunk");
            h.Child.Say("READY\t0");
            Check(h.Supervisor.State == FilterState.Starting, "not on before READY");
            h.Child.Say("READY\t14");
            Check(h.Supervisor.State == FilterState.On && h.Supervisor.Device == 14, "on after READY");
            h.Supervisor.Stop();
            Check(h.Supervisor.State == FilterState.Stopping && h.Child.StopRequests == 1 && h.Child.Kills == 0, "graceful stop requested");
            h.Supervisor.Stop();
            Check(h.Child.StopRequests == 1, "stop is idempotent");
            h.Child.Exit(0);
            Check(h.Supervisor.State == FilterState.Idle && !h.Supervisor.Busy && h.Child.Disposals == 1, "idle after exit");
            Check(h.Log[h.Log.Count - 1].StartsWith("Idle:보정을 해제했어요"), "release message");
            Check(h.Supervisor.Start("p.json") && h.Launches == 2, "restart after release");
            h.Supervisor.Shutdown();
        }

        private static void SupervisorFailures()
        {
            Harness failed = new Harness(true);
            Check(!failed.Supervisor.Start("p.json") && !failed.Supervisor.Busy, "launch failure leaves idle");
            Check(failed.Log.Count == 1 && failed.Log[0].Contains("없음"), "launch failure message");

            Harness refused = new Harness(false) { FailBegin = true };
            Check(!refused.Supervisor.Start("p.json") && !refused.Supervisor.Busy && refused.Child.Disposals == 1, "begin failure leaves idle");

            Harness early = new Harness(false);
            early.Supervisor.Start("p.json");
            early.Child.Complain("x64 interception.dll을 찾을 수 없습니다.");
            early.Child.Exit(1);
            Check(!early.Supervisor.Busy, "failed start is idle");
            Check(early.Log[early.Log.Count - 1].Contains("켜지 못했어요") && early.Log[early.Log.Count - 1].Contains("interception.dll"), "start error reported");

            Harness dropped = new Harness(false);
            dropped.Supervisor.Start("p.json");
            dropped.Child.Say("READY\t12");
            dropped.Child.Complain("마우스 연결이나 필터가 변경되어 중지했습니다.");
            dropped.Child.Exit(1);
            Check(!dropped.Supervisor.Busy && dropped.Log[dropped.Log.Count - 1].Contains("예기치 않게"), "unexpected stop reported");

            Harness slow = new Harness(false);
            slow.Supervisor.Start("p.json");
            slow.Now = FilterSupervisor.StartTimeoutMilliseconds - 1;
            slow.Supervisor.Tick();
            Check(slow.Child.Kills == 0 && slow.Supervisor.Busy, "premature timeout");
            slow.Now = FilterSupervisor.StartTimeoutMilliseconds + 1;
            slow.Supervisor.Tick();
            Check(slow.Child.Kills == 1 && !slow.Supervisor.Busy && slow.Log[slow.Log.Count - 1].Contains("시간이 초과"), "startup timeout kills");

            Harness stuck = new Harness(false);
            stuck.Supervisor.Start("p.json");
            stuck.Child.Say("READY\t14");
            stuck.Supervisor.Stop();
            stuck.Now = FilterSupervisor.StopTimeoutMilliseconds + 1;
            stuck.Supervisor.Tick();
            Check(stuck.Child.Kills == 1 && !stuck.Supervisor.Busy, "stuck stop is forced");

            Harness unkillable = new Harness(false);
            unkillable.Supervisor.Start("p.json");
            unkillable.Child.ExitsOnKill = false;
            unkillable.Now = FilterSupervisor.StartTimeoutMilliseconds + 1;
            unkillable.Supervisor.Tick();
            Check(unkillable.Supervisor.Busy && unkillable.Supervisor.State == FilterState.Stopping,
                "keep measurement blocked until the child actually exits");
            unkillable.Child.Exit(1);
            Check(!unkillable.Supervisor.Busy, "exit releases ownership");

            Harness stale = new Harness(false);
            stale.Supervisor.Start("p.json");
            FakeChild old = stale.Child;
            old.Exit(1);
            stale.Supervisor.Start("p.json");
            old.Say("READY\t14");
            old.Exit(0);
            Check(stale.Supervisor.State == FilterState.Starting, "stale child events ignored");
            stale.Supervisor.Shutdown();
        }

        private static void SupervisorShutdown()
        {
            Harness h = new Harness(false);
            h.Supervisor.Start("p.json");
            h.Child.Say("READY\t14");
            FakeChild child = h.Child;
            int messages = h.Log.Count;
            child.ExitsOnKill = true;
            h.Supervisor.Shutdown();
            Check(child.StopRequests == 1 && child.Kills == 1 && child.Disposals == 1, "shutdown asks, then forces, then disposes");
            Check(!h.Supervisor.Busy && h.Log.Count == messages, "shutdown is quiet and idle");
            h.Supervisor.Shutdown();

            Harness graceful = new Harness(false);
            graceful.Supervisor.Start("p.json");
            graceful.Child.Say("READY\t14");
            graceful.Child.Dead = true; // exits as soon as stdin closes
            graceful.Supervisor.Dispose();
            Check(graceful.Child.Kills == 0 && !graceful.Supervisor.Busy, "graceful shutdown needs no kill");
        }

        private static void StdinStop()
        {
            bool eof = false;
            ManualResetEvent done = new ManualResetEvent(false);
            FilterProgram.WatchStdin(new StringReader("line\n"), delegate { eof = true; done.Set(); });
            Check(done.WaitOne(2000) && eof, "EOF requests stop");
            done.Reset();
            FilterProgram.WatchStdin(new StringReader("STOP\nmore\n"), delegate { done.Set(); });
            Check(done.WaitOne(2000), "STOP requests stop");

            // The filter loop leaves the movement filter released when the stop request arrives while idle.
            MemoryPort port = new MemoryPort { Ready = 0 };
            bool stop = false;
            int waits = 0;
            // Ready == 0 with a fast wait is a failure; emulate a real 100 ms timeout.
            port.OnWait = delegate { Thread.Sleep(60); if (++waits == 2) stop = true; };
            int started = 0;
            MouseFilter.Run(port, delegate { return 1.0; }, delegate { return stop; }, delegate(int d) { started = d; });
            Check(started == 14 && waits == 2, "started callback fires once filter is verified");
            port.CheckReleased();
        }

        private static string FindFilterExe()
        {
            string exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "VectorTune.Filter.exe");
            return File.Exists(exe) ? exe : null;
        }

        private static string Collect(ProcessChild child, out int code, int timeout)
        {
            StringBuilder text = new StringBuilder();
            int result = Int32.MinValue;
            ManualResetEvent exited = new ManualResetEvent(false);
            child.Output += delegate(string l) { lock (text) text.Append(l).Append('\n'); };
            child.Error += delegate(string l) { lock (text) text.Append(l).Append('\n'); };
            child.Exited += delegate(int c) { result = c; exited.Set(); };
            child.Begin();
            if (!exited.WaitOne(timeout)) { child.Kill(); code = Int32.MinValue; return text.ToString(); }
            code = result;
            return text.ToString();
        }

        private static void RealProcesses()
        {
            string system = Environment.GetFolderPath(Environment.SpecialFolder.System);
            // Closing stdin ends a stdin-reading child gracefully.
            ProcessChild reader = new ProcessChild(Path.Combine(system, "findstr.exe"), "x", system);
            ManualResetEvent ended = new ManualResetEvent(false);
            reader.Exited += delegate { ended.Set(); };
            reader.Begin();
            Check(!reader.WaitForExit(300), "reader should wait for stdin");
            reader.RequestStop();
            Check(ended.WaitOne(5000) && reader.WaitForExit(1000), "stdin EOF stops the child");
            reader.Dispose();

            // A child that ignores stdin is force-killed.
            ProcessChild sleeper = new ProcessChild(Path.Combine(system, "ping.exe"), "-n 30 127.0.0.1", system);
            sleeper.Begin();
            sleeper.RequestStop();
            Check(!sleeper.WaitForExit(300), "sleeper ignores stdin");
            sleeper.Kill();
            Check(sleeper.WaitForExit(5000), "kill ends the child");
            sleeper.Dispose();

            // If the owner disappears (handle closed), the child must not survive.
            ProcessChild orphan = new ProcessChild(Path.Combine(system, "ping.exe"), "-n 30 127.0.0.1", system);
            orphan.Begin();
            Process watched = Process.GetProcessById(orphan.ProcessId);
            orphan.Dispose();
            Check(watched.WaitForExit(5000), "job closes with its owner");
            watched.Dispose();

            string exe = FindFilterExe();
            if (exe == null) { Console.WriteLine("  (VectorTune.Filter.exe not beside tests: process error paths skipped)"); return; }
            string dir = Path.Combine(Path.GetTempPath(), "VectorTuneFilterTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                int code;
                // Missing profile: reports and exits without a console prompt.
                ProcessChild missing = new ProcessChild(exe, "\"" + Path.Combine(dir, "none.json") + "\" --managed", dir);
                string said = Collect(missing, out code, 15000);
                Check(code == 1 && said.Length > 0 && !said.Contains("READY"), "missing profile exits 1: " + said);
                missing.Dispose();

                // A valid profile without the optional driver component fails cleanly and never reports READY.
                string profile = Path.Combine(dir, "profile.json");
                GainProfile.Identity().Save(profile);
                if (!File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "interception.dll")))
                {
                    ProcessChild nodll = new ProcessChild(exe, "\"" + profile + "\" --managed", AppDomain.CurrentDomain.BaseDirectory);
                    said = Collect(nodll, out code, 15000);
                    Check(code == 1 && said.Contains("interception.dll") && !said.Contains("READY"), "no driver component: " + said);
                    nodll.Dispose();

                    ManualResetEvent changed = new ManualResetEvent(false);
                    FilterSupervisor real = new FilterSupervisor(delegate(string path)
                        { return new ProcessChild(exe, "\"" + path + "\" --managed", AppDomain.CurrentDomain.BaseDirectory); }, null, null);
                    string last = null;
                    real.Changed += delegate(FilterState s, string m) { last = s + ":" + m; if (s == FilterState.Idle) changed.Set(); };
                    Check(real.Start(profile), "real child starts");
                    Check(changed.WaitOne(15000) && last.StartsWith("Idle:보정을 켜지 못했어요") && !real.Busy, "real failure path: " + last);
                    real.Dispose();
                }
            }
            finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
        }

        public static int Main()
        {
            try
            {
                Layout(); Identification(); Gain(); Delivery(); RefusalAndCleanup(); BatchedInput();
                SupervisorLifecycle(); SupervisorFailures(); SupervisorShutdown(); StdinStop(); RealProcesses();
                Console.WriteLine("PASS FilterTests (11 groups, simulated input and real helper processes)");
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
