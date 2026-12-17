using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace VectorTune
{
    public sealed class MouseSource
    {
        public IntPtr Handle;
        public string Label;
        internal string DevicePath;
        public bool IsPulsar;

        public override string ToString() { return Label; }
    }

    public struct MousePacket
    {
        public IntPtr Device;
        public int Dx;
        public int Dy;
        public bool LeftDown;
    }

    public static class RawMouse
    {
        private const uint MouseType = 0;
        private const uint DeviceName = 0x20000007;
        private const uint DeviceNotify = 0x2000;
        private const uint InputData = 0x10000003;
        private const ushort Absolute = 0x01;
        private const ushort LeftButtonDown = 0x01;
        private const int InsufficientBuffer = 122;

        [StructLayout(LayoutKind.Sequential)]
        private struct DeviceEntry
        {
            internal IntPtr Handle;
            internal uint Type;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Registration
        {
            internal ushort UsagePage;
            internal ushort Usage;
            internal uint Flags;
            internal IntPtr Target;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct InputHeader
        {
            internal uint Type;
            internal uint Size;
            internal IntPtr Device;
            internal UIntPtr WParam;
        }

        // RAWMOUSE's aligned 32-bit button union starts at offset 4.
        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct MouseData
        {
            [FieldOffset(0)] internal ushort Flags;
            [FieldOffset(4)] internal ushort ButtonFlags;
            [FieldOffset(12)] internal int LastX;
            [FieldOffset(16)] internal int LastY;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MouseInput
        {
            internal InputHeader Header;
            internal MouseData Mouse;
        }

        private static readonly uint EntrySize = (uint)Marshal.SizeOf(typeof(DeviceEntry));
        private static readonly uint HeaderSize = (uint)Marshal.SizeOf(typeof(InputHeader));
        private static readonly uint InputSize = (uint)Marshal.SizeOf(typeof(MouseInput));
        private static readonly Regex UsbId = new Regex(
            @"(?:^|[&#])VID_([0-9A-F]{4})&PID_([0-9A-F]{4})(?=[&#]|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetRawInputDeviceList(
            [Out] DeviceEntry[] entries, ref uint count, uint entrySize);

        [DllImport("user32.dll", EntryPoint = "GetRawInputDeviceInfoW", ExactSpelling = true,
            SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern uint GetDeviceName(
            IntPtr device, uint command, [Out] StringBuilder name, ref uint chars);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RegisterRawInputDevices(
            ref Registration registration, uint count, uint size);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetRawInputData(
            IntPtr input, uint command, out MouseInput data, ref uint size, uint headerSize);

        public static List<MouseSource> Sources()
        {
            List<MouseSource> sources = new List<MouseSource>();
            // A hot-plug between the two calls can change the required array size.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                uint count = 0;
                if (GetRawInputDeviceList(null, ref count, EntrySize) == uint.MaxValue ||
                    count == 0 || count > 65536)
                    return sources;

                DeviceEntry[] devices = new DeviceEntry[count];
                uint read = GetRawInputDeviceList(devices, ref count, EntrySize);
                if (read == uint.MaxValue)
                {
                    if (Marshal.GetLastWin32Error() == InsufficientBuffer) continue;
                    return sources;
                }
                if (read > devices.Length) return sources;
                for (int i = 0; i < read; i++)
                {
                    if (devices[i].Type != MouseType || devices[i].Handle == IntPtr.Zero) continue;
                    string path = ReadDeviceName(devices[i].Handle);
                    MouseSource source = Describe(devices[i].Handle, path);
                    if (source != null) sources.Add(source);
                }
                break;
            }

            sources.Sort(delegate(MouseSource a, MouseSource b) {
                int priority = b.IsPulsar.CompareTo(a.IsPulsar);
                if (priority != 0) return priority;
                int label = string.CompareOrdinal(a.Label, b.Label);
                return label != 0 ? label : a.Handle.ToInt64().CompareTo(b.Handle.ToInt64());
            });
            // Multiple interfaces or identical mice can have the same VID/PID.
            for (int start = 0; start < sources.Count; )
            {
                int end = start + 1;
                while (end < sources.Count && sources[start].Label == sources[end].Label) end++;
                if (end - start > 1)
                {
                    for (int i = start; i < end; i++)
                        sources[i].Label += " (" + (i - start + 1) + ")";
                }
                start = end;
            }
            return sources;
        }

        private static string ReadDeviceName(IntPtr device)
        {
            uint chars = 0;
            if (GetDeviceName(device, DeviceName, null, ref chars) == uint.MaxValue ||
                chars == 0 || chars > 32768) return null;
            StringBuilder name = new StringBuilder((int)chars + 1);
            if (GetDeviceName(device, DeviceName, name, ref chars) == uint.MaxValue)
                return null;
            return name.ToString();
        }

        private static MouseSource Describe(IntPtr handle, string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            // Drop known software/remote inputs. Other mouse-class interfaces,
            // including alternate Pulsar revisions, remain manually selectable.
            if (path.StartsWith(@"\\?\ROOT#", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(@"\\?\VMBUS#", StringComparison.OrdinalIgnoreCase) ||
                path.IndexOf("RDP_MOU", StringComparison.OrdinalIgnoreCase) >= 0)
                return null;

            Match match = UsbId.Match(path);
            string vid = match.Groups[1].Value.ToUpperInvariant();
            string pid = match.Groups[2].Value.ToUpperInvariant();
            bool pulsar = vid == "3710" && (pid == "5406" || pid == "3414");
            string label;
            if (pulsar)
                label = pid == "5406" ? "Pulsar CrazyLight 공용 수신기 · Mini 여부 확인 필요"
                                      : "Pulsar X2 CrazyLight 유선 · Mini 여부 확인 필요";
            else
                label = match.Success ? "수동 선택 · 마우스 " + vid + ":" + pid
                                      : "수동 선택 · 마우스";
            return new MouseSource { Handle = handle, Label = label, DevicePath = path, IsPulsar = pulsar };
        }

        public static bool Register(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            Registration registration = new Registration {
                UsagePage = 1, Usage = 2, Flags = DeviceNotify, Target = hwnd
            };
            return RegisterRawInputDevices(ref registration, 1, (uint)Marshal.SizeOf(typeof(Registration)));
        }

        public static bool Read(IntPtr lParam, out MousePacket packet)
        {
            packet = new MousePacket();
            if (lParam == IntPtr.Zero) return false;
            MouseInput data;
            uint capacity = InputSize;
            uint copied = GetRawInputData(lParam, InputData, out data, ref capacity, HeaderSize);
            if (copied != InputSize || data.Header.Size != InputSize || data.Header.Type != MouseType ||
                data.Header.Device == IntPtr.Zero || (data.Mouse.Flags & Absolute) != 0)
                return false;
            packet.Device = data.Header.Device;
            packet.Dx = data.Mouse.LastX;
            packet.Dy = data.Mouse.LastY;
            packet.LeftDown = (data.Mouse.ButtonFlags & LeftButtonDown) != 0;
            return true;
        }
    }
}
