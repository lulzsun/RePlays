using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
#if WINDOWS
using System.Windows.Forms;
#else
using System.IO;
using System.Text.RegularExpressions;
#endif

namespace RePlays.Services {
    // Reads the buttons of every pad for the keybinds, whatever has the focus: the key hook sees
    // no pads, and the interface only sees them while it is in front. A button the usual pad has
    // goes by its name there; any other (a paddle, say) by the number its pad gives it. A paddle
    // that only repeats another button cannot be told from that button.
    public static class GamepadService {
        private static readonly Dictionary<object, HashSet<string>> pads = [];
        private static readonly Dictionary<string, int> holders = [];
        private static Action<string> pressed, released;
        private static volatile bool running;

        public static void Start(Action<string> onPressed, Action<string> onReleased) {
            pressed = onPressed;
            released = onReleased;
            running = true;
            new Thread(Run) { IsBackground = true, Name = "Gamepads" }.Start();
#if WINDOWS
            var hid = new Thread(RunHid) { IsBackground = true, Name = "Gamepads (HID)" };
            hid.SetApartmentState(ApartmentState.STA);
            hid.Start();
#endif
        }

        public static void Stop() {
            running = false;
        }

        // The buttons one pad holds down now. Steam shows a game a second pad that mirrors the
        // real one, so a button counts as down for as long as any pad holds it.
        private static void Update(object pad, HashSet<string> down) {
            lock (pads) {
                if (!pads.TryGetValue(pad, out HashSet<string> old)) old = [];
                if (down.SetEquals(old)) return;
                if (down.Count == 0) pads.Remove(pad);
                else pads[pad] = down;
                foreach (string name in down.Except(old)) {
                    holders[name] = holders.GetValueOrDefault(name) + 1;
                    if (holders[name] == 1) pressed(name);
                }
                foreach (string name in old.Except(down)) {
                    if (--holders[name] == 0) released(name);
                }
            }
        }

#if WINDOWS
        [StructLayout(LayoutKind.Sequential)]
        private struct XInputState {
            public uint packet;
            public ushort buttons;
            public byte leftTrigger, rightTrigger;
            public short leftX, leftY, rightX, rightY;
            public uint reserved;
        }

        // XInputGetState without its name: the one that also reports the guide button
        [DllImport("xinput1_4.dll", EntryPoint = "#100")]
        private static extern uint XInputGetStateEx(uint user, out XInputState state);

        private static readonly (ushort mask, string name)[] xinputButtons = [
            (0x0001, "PadUp"), (0x0002, "PadDown"), (0x0004, "PadLeft"), (0x0008, "PadRight"),
            (0x0010, "PadStart"), (0x0020, "PadBack"), (0x0040, "PadLS"), (0x0080, "PadRS"),
            (0x0100, "PadLB"), (0x0200, "PadRB"), (0x0400, "PadGuide"),
            (0x1000, "PadA"), (0x2000, "PadB"), (0x4000, "PadX"), (0x8000, "PadY"),
        ];

        // The pads that pass for an Xbox one, which is all XInput reports of them: no paddles.
        private static void Run() {
            var retryAt = new long[4];
            try {
                while (running) {
                    for (uint user = 0; user < 4; user++) {
                        // asking after a pad that is not there is slow, so it is done less often
                        if (Environment.TickCount64 < retryAt[user]) continue;
                        HashSet<string> down = [];
                        if (XInputGetStateEx(user, out XInputState xinput) != 0) {
                            retryAt[user] = Environment.TickCount64 + 2000;
                        }
                        else {
                            foreach (var (mask, name) in xinputButtons)
                                if ((xinput.buttons & mask) != 0) down.Add(name);
                            if (xinput.leftTrigger > 30) down.Add("PadLT");
                            if (xinput.rightTrigger > 30) down.Add("PadRT");
                        }
                        Update(user, down);
                    }
                    Thread.Sleep(16);
                }
            }
            catch (Exception e) {
                Logger.WriteLine($"XInput gamepads are not read: {e.Message}");
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RawInputDevice {
            public ushort usagePage, usage;
            public uint flags;
            public IntPtr target;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterRawInputDevices(RawInputDevice[] devices, uint count, uint size);
        [DllImport("user32.dll")]
        private static extern uint GetRawInputData(IntPtr input, uint command, [Out] byte[] data, ref uint size, uint headerSize);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetRawInputDeviceInfoW(IntPtr device, uint command, [Out] byte[] data, ref uint size);
        [DllImport("hid.dll")]
        private static extern uint HidP_MaxUsageListLength(int reportType, ushort usagePage, byte[] preparsed);
        [DllImport("hid.dll")]
        private static extern int HidP_GetUsages(int reportType, ushort usagePage, ushort collection, [Out] ushort[] usages, ref uint length, byte[] preparsed, byte[] report, uint reportLength);
        [DllImport("hid.dll")]
        private static extern int HidP_GetUsageValue(int reportType, ushort usagePage, ushort collection, ushort usage, out uint value, byte[] preparsed, byte[] report, uint reportLength);
        [DllImport("hid.dll")]
        private static extern int HidP_GetSpecificValueCaps(int reportType, ushort usagePage, ushort collection, ushort usage, [Out] byte[] caps, ref ushort length, byte[] preparsed);

        private const int HidSuccess = 0x00110000;

        // What is kept of a HID pad: how to read its reports, and the range of its d-pad
        private sealed class HidPad {
            public byte[] preparsed;
            public ushort[] usages;
            public int hatMin, hatMax = -1;
        }

        // Every other pad, with all the buttons it has: a pad is not asked for these, it sends
        // them to a window, so one that shows nothing is made for it.
        private static void RunHid() {
            try {
                var window = new HidWindow();
                window.Listen();
                Application.Run();
                GC.KeepAlive(window);
            }
            catch (Exception e) {
                Logger.WriteLine($"HID gamepads are not read: {e.Message}");
            }
        }

        private sealed class HidWindow : NativeWindow {
            private readonly Dictionary<IntPtr, HidPad> known = [];

            public void Listen() {
                CreateHandle(new CreateParams { Parent = new IntPtr(-3) }); // a message-only window
                // joysticks and gamepads, also while another window has the focus, and their removal
                RawInputDevice[] devices = [
                    new() { usagePage = 1, usage = 4, flags = 0x2100, target = Handle },
                    new() { usagePage = 1, usage = 5, flags = 0x2100, target = Handle },
                ];
                if (!RegisterRawInputDevices(devices, 2, (uint)Marshal.SizeOf<RawInputDevice>()))
                    Logger.WriteLine($"Could not listen for HID gamepads: {Marshal.GetLastWin32Error()}");
            }

            protected override void WndProc(ref Message m) {
                try {
                    if (m.Msg == 0x00FF) OnInput(m.LParam);
                    else if (m.Msg == 0x00FE && m.WParam == 2) {
                        // unplugged
                        known.Remove(m.LParam);
                        Update(m.LParam, []);
                    }
                }
                catch (Exception e) {
                    Logger.WriteLine($"Could not read a HID gamepad: {e.Message}");
                }
                base.WndProc(ref m);
            }

            private void OnInput(IntPtr input) {
                // RAWINPUT: a header with the type and the device, then the size and number of the
                // reports, then the reports
                uint header = (uint)(8 + 2 * IntPtr.Size), size = 0;
                _ = GetRawInputData(input, 0x10000003, null, ref size, header);
                var data = new byte[size];
                if (size < header + 8 || GetRawInputData(input, 0x10000003, data, ref size, header) != size) return;
                if (BitConverter.ToInt32(data, 0) != 2) return;
                var device = new IntPtr(BitConverter.ToInt64(data, 8));
                int length = BitConverter.ToInt32(data, (int)header), count = BitConverter.ToInt32(data, (int)header + 4);

                if (!known.TryGetValue(device, out HidPad pad)) known[device] = pad = Open(device);
                if (pad == null) return;

                for (int i = 0; i < count; i++) {
                    var report = new byte[length];
                    Array.Copy(data, header + 8 + i * length, report, 0, length);
                    // not every report of a pad has its buttons in it
                    uint pressedCount = (uint)pad.usages.Length;
                    if (HidP_GetUsages(0, 9, 0, pad.usages, ref pressedCount, pad.preparsed, report, (uint)length) != HidSuccess) continue;
                    HashSet<string> down = [];
                    for (int u = 0; u < pressedCount; u++) down.Add($"PadButton{pad.usages[u]}");

                    // The d-pad is a hat: one value, counted clockwise from up, and out of its
                    // range when it is let go.
                    if (pad.hatMax > pad.hatMin &&
                        HidP_GetUsageValue(0, 1, 0, 0x39, out uint hat, pad.preparsed, report, (uint)length) == HidSuccess) {
                        int steps = pad.hatMax - pad.hatMin + 1, step = (int)hat - pad.hatMin;
                        if (step >= 0 && step < steps) {
                            int eighth = step * 8 / steps;
                            if (eighth is 7 or 0 or 1) down.Add("PadUp");
                            if (eighth is 1 or 2 or 3) down.Add("PadRight");
                            if (eighth is 3 or 4 or 5) down.Add("PadDown");
                            if (eighth is 5 or 6 or 7) down.Add("PadLeft");
                        }
                    }
                    Update(device, down);
                }
            }

            private static HidPad Open(IntPtr device) {
                uint size = 0;
                _ = GetRawInputDeviceInfoW(device, 0x20000007, null, ref size);
                var name = new byte[size * 2];
                _ = GetRawInputDeviceInfoW(device, 0x20000007, name, ref size);
                // XInput has these, by the names of their buttons
                if (System.Text.Encoding.Unicode.GetString(name).Contains("IG_", StringComparison.OrdinalIgnoreCase)) return null;

                size = 0;
                _ = GetRawInputDeviceInfoW(device, 0x20000005, null, ref size);
                var pad = new HidPad { preparsed = new byte[size] };
                if (size == 0 || GetRawInputDeviceInfoW(device, 0x20000005, pad.preparsed, ref size) != size) return null;
                pad.usages = new ushort[HidP_MaxUsageListLength(0, 9, pad.preparsed)];
                if (pad.usages.Length == 0) return null;

                // HIDP_VALUE_CAPS: the least and the most the hat reports are at 40 and 44
                var caps = new byte[72];
                ushort capsCount = 1;
                _ = HidP_GetSpecificValueCaps(0, 1, 0, 0x39, caps, ref capsCount, pad.preparsed);
                if (capsCount > 0) {
                    pad.hatMin = BitConverter.ToInt32(caps, 40);
                    pad.hatMax = BitConverter.ToInt32(caps, 44);
                }
                return pad;
            }
        }
#else
        [DllImport("libc", SetLastError = true)]
        private static extern int ioctl(int fd, nuint request, byte[] arg);

        private static readonly Dictionary<int, string> evdevButtons = new (int code, string name)[] {
            (0x130, "PadA"), (0x131, "PadB"), (0x133, "PadX"), (0x134, "PadY"), (0x136, "PadLB"), (0x137, "PadRB"),
            (0x138, "PadLT"), (0x139, "PadRT"), (0x13a, "PadBack"), (0x13b, "PadStart"), (0x13c, "PadGuide"),
            (0x13d, "PadLS"), (0x13e, "PadRS"), (0x220, "PadUp"), (0x221, "PadDown"), (0x222, "PadLeft"),
            (0x223, "PadRight"), (0x224, "PadGripL"), (0x225, "PadGripR"), (0x226, "PadGripL2"), (0x227, "PadGripR2"),
        }.ToDictionary(b => b.code, b => b.name);

        // The kernel has a run of forty codes for buttons it has no name for, where most paddles
        // are found; whatever else a pad sends goes by its code.
        private static string ButtonName(int code) {
            if (evdevButtons.TryGetValue(code, out string name)) return name;
            return code is >= 0x2c0 and <= 0x2e7 ? $"PadExtra{code - 0x2bf}" : $"PadButton{code}";
        }

        private static readonly HashSet<string> open = [];

        private static void Run() {
            while (running) {
                try {
                    // the devices the kernel takes for joysticks, as the event nodes they report on
                    string devices = File.ReadAllText("/proc/bus/input/devices");
                    foreach (Match handlers in Regex.Matches(devices, @"^H: Handlers=(.*)$", RegexOptions.Multiline)) {
                        if (!Regex.IsMatch(handlers.Groups[1].Value, @"\bjs\d+")) continue;
                        Match node = Regex.Match(handlers.Groups[1].Value, @"\bevent\d+");
                        if (!node.Success) continue;
                        string path = "/dev/input/" + node.Value;
                        lock (open) {
                            if (!open.Add(path)) continue;
                        }
                        new Thread(() => Read(path)) { IsBackground = true, Name = "Gamepad " + node.Value }.Start();
                    }
                }
                catch (Exception e) {
                    Logger.WriteLine($"Could not look for gamepads: {e.Message}");
                }
                Thread.Sleep(2000);
            }
        }

        private static void Read(string path) {
            object pad = new();
            try {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1);
                int fd = (int)stream.SafeFileHandle.DangerousGetHandle();

                // A trigger is an axis on some pads and a button on others. Where it is a button,
                // that axis is the right stick's.
                var keys = new byte[96];
                bool triggerButtons = ioctl(fd, 0x80604521, keys) >= 0 && (keys[0x138 / 8] & (1 << (0x138 % 8))) != 0;
                int leftMax = triggerButtons ? 0 : AxisMax(fd, 2), rightMax = triggerButtons ? 0 : AxisMax(fd, 5);

                HashSet<string> down = [];
                void Set(string button, bool held) {
                    if (held) down.Add(button);
                    else down.Remove(button);
                }

                // struct input_event: a 16 byte time, then type, code and value
                var input = new byte[24];
                while (running) {
                    stream.ReadExactly(input);
                    ushort type = BitConverter.ToUInt16(input, 16), code = BitConverter.ToUInt16(input, 18);
                    int value = BitConverter.ToInt32(input, 20);
                    if (type == 1) Set(ButtonName(code), value != 0);
                    else if (type == 3 && code == 2 && leftMax > 0) Set("PadLT", value * 4 > leftMax);
                    else if (type == 3 && code == 5 && rightMax > 0) Set("PadRT", value * 4 > rightMax);
                    else if (type == 3 && code == 0x10) { Set("PadLeft", value < 0); Set("PadRight", value > 0); }
                    else if (type == 3 && code == 0x11) { Set("PadUp", value < 0); Set("PadDown", value > 0); }
                    else continue;
                    Update(pad, [.. down]);
                }
            }
            catch (UnauthorizedAccessException) {
                // not one this user may read, such as the real pad behind Steam's: left alone for good
                Logger.WriteLine($"Gamepad {path} is not readable");
                return;
            }
            catch (Exception e) {
                // unplugged
                Logger.WriteLine($"Stopped reading gamepad {path}: {e.Message}");
            }
            Update(pad, []);
            lock (open) open.Remove(path);
        }

        // The far end of an axis, from struct input_absinfo: value, minimum, maximum, ...
        private static int AxisMax(int fd, int axis) {
            var info = new byte[24];
            return ioctl(fd, (nuint)(0x80184540 + axis), info) < 0 ? 0 : BitConverter.ToInt32(info, 8);
        }
#endif
    }
}
