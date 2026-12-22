#if !WINDOWS
#pragma warning disable CA1806
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace RePlays.Services {
    /// <summary>
    /// Finds running games on Linux. No Wayland compositor lets a client list the windows of
    /// others, but nearly every game is an X11 client (Proton, Wine and most native ones), so
    /// the windows of the X server are watched instead: Xwayland under KWin, Mutter, wlroots,
    /// Hyprland and so on, or the X server itself in an X11 session. A gamescope session
    /// (SteamOS's Game Mode) tells which app has the screen through properties on its root
    /// window, which is used there instead.
    /// </summary>
    public static class LinuxService {
        public sealed class Window {
            public nint Handle;
            public nint Xid;
            public IntPtr Display;
            public string Title = "";
            public string ClassName = "";
            public int Pid;
            public int Width, Height;
            public uint SteamAppId;
        }

        // Steam's own app id, which gamescope reports while its interface has the screen
        const uint SteamClientAppId = 769;

        static Thread watcher;
        static volatile bool running;
        static readonly List<IntPtr> displays = [];
        static readonly object windowsLock = new();
        static Dictionary<nint, Window> windows = [];
        static XErrorHandler errorHandler;
        static int sessionGoneCount;
        // The games that were offered for recording since they started.
        static readonly HashSet<uint> offeredApps = [];

        /// <summary>The session is a gamescope one, with Steam's interface as its shell.</summary>
        public static bool IsGamescope { get; private set; }

        /// <summary>The app id gamescope shows, once it is a game's.</summary>
        public static uint GamescopeAppId { get; private set; }

        /// <summary>That game, or one left running behind Steam's interface.</summary>
        public static uint GamescopeRunningAppId { get; private set; }

        public static bool IsWayland => !IsGamescope && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

        public static void Start() {
            if (running) return;
            running = true;
            watcher = new Thread(Watch) { IsBackground = true, Name = "LinuxService" };
            watcher.Start();
        }

        public static void Stop() {
            running = false;
        }

        public static Window Get(nint handle) {
            lock (windowsLock) return windows.GetValueOrDefault(handle);
        }

        public static List<Window> GetAll() {
            lock (windowsLock) return [.. windows.Values];
        }

        static void Watch() {
            try {
                XInitThreads();
                // xlib's default handler ends the process, and windows do vanish mid request
                errorHandler = (IntPtr display, ref XErrorEvent error) => 0;
                XSetErrorHandler(errorHandler);

                var desktop = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "";
                bool gamescopeSession = desktop.Contains("gamescope", StringComparison.OrdinalIgnoreCase);
                // the display of the environment, then in a gamescope session the ones it runs:
                // Steam is on the first and games are on the second
                string[] names = gamescopeSession ? [null, ":0", ":1"] : [null];
                foreach (var name in names) {
                    var display = XOpenDisplay(name);
                    if (display != IntPtr.Zero) displays.Add(display);
                }
                if (displays.Count == 0) {
                    Logger.WriteLine("No X display to watch for game windows (is Xwayland running?)");
                    return;
                }
                IsGamescope = displays.Any(d => XInternAtom(d, "GAMESCOPE_FOCUSED_APP", true) != IntPtr.Zero || XInternAtom(d, "GAMESCOPECTRL_BASELAYER_APPID", true) != IntPtr.Zero);
                Logger.WriteLine($"Watching {displays.Count} X display(s) for games, gamescope session: {IsGamescope}");
            }
            catch (Exception e) {
                Logger.WriteLine($"Could not start watching X windows: {e.Message}");
                return;
            }

            while (running) {
                try {
                    if (IsGamescope) PollGamescope();
                    else PollWindows();
                }
                catch (Exception e) {
                    Logger.WriteLine($"Error while watching windows: {e}");
                }
                Thread.Sleep(1000);
            }
        }

        static void PollGamescope() {
            uint focused = 0;
            HashSet<uint> runningApps = [];
            nint focusedWindow = 0;
            foreach (var display in displays) {
                var root = XDefaultRootWindow(display);
                var app = GetCardinals(display, root, "GAMESCOPE_FOCUSED_APP");
                if (app.Length == 0) continue;
                focused = app[0];
                foreach (var id in GetCardinals(display, root, "GAMESCOPE_FOCUSABLE_APPS")) runningApps.Add(id);
                var window = GetCardinals(display, root, "GAMESCOPE_FOCUSED_WINDOW");
                if (window.Length > 0) focusedWindow = (nint)window[0];
                break;
            }
            bool isGame = focused != 0 && focused != SteamClientAppId;
            GamescopeAppId = isGame ? focused : 0;
            GamescopeRunningAppId = isGame ? focused : runningApps.FirstOrDefault(id => id != 0 && id != SteamClientAppId);

            // a game is offered once for as long as it runs, so a recording the user stopped stays
            // stopped, whatever takes the screen in between
            offeredApps.RemoveWhere(id => id != focused && !runningApps.Contains(id));
            uint stopped = (uint)RecordingService.StoppedWindow;
            if (stopped != 0 && stopped != focused && !runningApps.Contains(stopped)) RecordingService.ForgetStopped();

            if (RecordingService.IsRecording) {
                var session = RecordingService.GetCurrentSession();
                // a recording of the desktop was started by hand, and ends that way
                if (session.Exe == DetectionService.DesktopSession) return;
                uint recorded = (uint)session.WindowHandle;
                offeredApps.Add(recorded);
                // the game stays recorded while Steam's menus cover it, until it has quit
                bool gone = recorded != focused && !runningApps.Contains(recorded);
                sessionGoneCount = gone ? sessionGoneCount + 1 : 0;
                if (sessionGoneCount >= 2 && !RecordingService.IsStopping) {
                    sessionGoneCount = 0;
                    Logger.WriteLine($"Steam app {recorded} is gone, stopping the recording");
                    RecordingService.StopRecording();
                }
                return;
            }
            if (!isGame || !offeredApps.Add(focused)) return;
            DetectionService.LinuxGameDetected(GetGamescopeWindow(focused, focusedWindow));
        }

        static Window GetGamescopeWindow(uint appId, nint focusedWindow) {
            string title = "";
            if (focusedWindow != 0) {
                // the window is on one of the session's X servers, whichever answers with a name
                foreach (var display in displays) {
                    title = GetTitle(display, focusedWindow);
                    if (title != "") break;
                }
            }
            return new Window {
                Handle = (nint)appId,
                Xid = focusedWindow,
                Title = title,
                ClassName = "steam_app_" + appId,
                SteamAppId = appId,
            };
        }

        /// <summary>What a recording started by hand is of: the game on screen, or the active window.</summary>
        public static Window GetActive() {
            if (displays.Count == 0) return null;
            if (IsGamescope) return GamescopeRunningAppId != 0 ? GetGamescopeWindow(GamescopeRunningAppId, 0) : null;
            var active = GetCardinals(displays[0], XDefaultRootWindow(displays[0]), "_NET_ACTIVE_WINDOW");
            return active.Length > 0 ? Get((nint)active[0]) : null;
        }

        static void PollWindows() {
            var display = displays[0];
            var root = XDefaultRootWindow(display);
            Dictionary<nint, Window> current = [];
            foreach (var xid in GetWindowList(display, root, "_NET_CLIENT_LIST")) {
                var title = GetTitle(display, xid);
                if (title == "") continue;
                if (XGetGeometry(display, xid, out _, out _, out _, out uint width, out uint height, out _, out _) == 0) continue;
                var className = GetClassName(display, xid);
                var steamGame = GetCardinals(display, xid, "STEAM_GAME");
                uint appId = steamGame.Length > 0 ? steamGame[0] : 0;
                if (appId == 0) {
                    // proton names the window class after the app it runs
                    var match = Regex.Match(className, @"^steam_app_(\d+)$");
                    if (match.Success) uint.TryParse(match.Groups[1].Value, out appId);
                }
                var pid = GetCardinals(display, xid, "_NET_WM_PID");
                current[xid] = new Window {
                    Handle = xid,
                    Xid = xid,
                    Display = display,
                    Title = title,
                    ClassName = className,
                    Pid = pid.Length > 0 ? (int)pid[0] : 0,
                    Width = (int)width,
                    Height = (int)height,
                    SteamAppId = appId == SteamClientAppId ? 0 : appId,
                };
            }

            Dictionary<nint, Window> previous;
            lock (windowsLock) {
                previous = windows;
                windows = current;
            }

            if (RecordingService.IsRecording) {
                var session = RecordingService.GetCurrentSession();
                if (session.Exe == DetectionService.DesktopSession) return;
                sessionGoneCount = current.ContainsKey(session.WindowHandle) ? 0 : sessionGoneCount + 1;
                if (sessionGoneCount >= 2 && !RecordingService.IsStopping) {
                    sessionGoneCount = 0;
                    Logger.WriteLine($"Window {session.WindowHandle} of {session.GameTitle} is gone, stopping the recording");
                    RecordingService.StopRecording();
                }
                return;
            }

            if (RecordingService.StoppedWindow != 0 && !current.ContainsKey(RecordingService.StoppedWindow)) RecordingService.ForgetStopped();

            foreach (var window in current.Values) {
                // looked at again when it changes size: a game often opens small, or as a splash
                bool changed = !previous.TryGetValue(window.Handle, out var before) || before.Width != window.Width || before.Height != window.Height;
                if (changed && DetectionService.LinuxGameDetected(window)) break;
            }
        }

        /// <summary>Checks every window again, after a setting that decides what is recorded changed.</summary>
        public static void Recheck() {
            lock (windowsLock) windows = [];
            offeredApps.Clear();
        }

        // -- Steam ---------------------------------------------------------------------------

        /// <summary>Where Steam may be installed.</summary>
        public static string[] GetSteamRoots() {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return [
                Path.Join(home, ".local/share/Steam"),
                Path.Join(home, ".steam/steam"),
                Path.Join(home, ".var/app/com.valvesoftware.Steam/.local/share/Steam"),
            ];
        }

        /// <summary>The name of an installed Steam app, from its manifest in a Steam library.</summary>
        public static string GetSteamAppName(uint appId) {
            try {
                HashSet<string> libraries = [];
                foreach (var steamRoot in GetSteamRoots()) {
                    var steamApps = Path.Join(steamRoot, "steamapps");
                    if (!Directory.Exists(steamApps)) continue;
                    libraries.Add(steamApps);
                    var folders = Path.Join(steamApps, "libraryfolders.vdf");
                    if (!File.Exists(folders)) continue;
                    foreach (Match match in Regex.Matches(File.ReadAllText(folders), "\"path\"\\s+\"([^\"]+)\""))
                        libraries.Add(Path.Join(match.Groups[1].Value.Replace("\\\\", "/"), "steamapps"));
                }
                foreach (var library in libraries) {
                    var manifest = Path.Join(library, $"appmanifest_{appId}.acf");
                    if (!File.Exists(manifest)) continue;
                    var name = Regex.Match(File.ReadAllText(manifest), "\"name\"\\s+\"([^\"]+)\"");
                    if (name.Success) return name.Groups[1].Value;
                }
            }
            catch (Exception e) {
                Logger.WriteLine($"Could not read the Steam manifest of app {appId}: {e.Message}");
            }
            return null;
        }

        // -- Xlib ----------------------------------------------------------------------------

        static string GetTitle(IntPtr display, nint window) {
            var title = GetString(display, window, "_NET_WM_NAME");
            if (title != "") return title;
            return GetString(display, window, "WM_NAME");
        }

        static string GetClassName(IntPtr display, nint window) {
            // WM_CLASS is two strings, the instance then the class. obs's xcomposite source
            // identifies a window by the first, see WindowService.GetClassName
            var raw = GetBytes(display, window, "WM_CLASS", out _, out _);
            if (raw == null) return "";
            int end = Array.IndexOf(raw, (byte)0);
            return Encoding.UTF8.GetString(raw, 0, end < 0 ? raw.Length : end);
        }

        static string GetString(IntPtr display, nint window, string property) {
            var raw = GetBytes(display, window, property, out int format, out _);
            if (raw == null || format != 8) return "";
            int end = Array.IndexOf(raw, (byte)0);
            return Encoding.UTF8.GetString(raw, 0, end < 0 ? raw.Length : end).Trim();
        }

        static uint[] GetCardinals(IntPtr display, nint window, string property) {
            var raw = GetBytes(display, window, property, out int format, out int items);
            if (raw == null || format != 32) return [];
            // xlib hands 32 bit items over as C longs, 8 bytes each here
            var values = new uint[items];
            for (int i = 0; i < items; i++) values[i] = (uint)BitConverter.ToInt64(raw, i * 8);
            return values;
        }

        static nint[] GetWindowList(IntPtr display, nint window, string property) {
            return [.. GetCardinals(display, window, property).Select(id => (nint)id)];
        }

        static byte[] GetBytes(IntPtr display, nint window, string property, out int format, out int items) {
            format = 0;
            items = 0;
            var atom = XInternAtom(display, property, true);
            if (atom == IntPtr.Zero) return null;
            if (XGetWindowProperty(display, window, atom, 0, 65536, false, IntPtr.Zero, out _, out format, out nuint count, out _, out IntPtr data) != 0) return null;
            if (data == IntPtr.Zero) return null;
            try {
                if (count == 0 || format == 0) return null;
                items = (int)count;
                int size = format == 32 ? items * 8 : items * (format / 8);
                var bytes = new byte[size];
                Marshal.Copy(data, bytes, 0, size);
                return bytes;
            }
            finally {
                XFree(data);
            }
        }

        const string Xlib = "libX11.so.6";

        [DllImport(Xlib)]
        static extern int XInitThreads();

        [DllImport(Xlib)]
        public static extern IntPtr XOpenDisplay([MarshalAs(UnmanagedType.LPStr)] string display);

        [DllImport(Xlib)]
        static extern nint XDefaultRootWindow(IntPtr display);

        [DllImport(Xlib)]
        static extern int XFree(IntPtr data);

        [DllImport(Xlib)]
        static extern int XGetWindowProperty(IntPtr display, nint window, IntPtr property, nint offset, nint length, [MarshalAs(UnmanagedType.Bool)] bool delete, IntPtr requestType, out IntPtr actualType, out int actualFormat, out nuint itemCount, out nuint bytesAfter, out IntPtr data);

        [DllImport(Xlib)]
        static extern IntPtr XInternAtom(IntPtr display, [MarshalAs(UnmanagedType.LPStr)] string name, [MarshalAs(UnmanagedType.Bool)] bool onlyIfExists);

        [DllImport(Xlib)]
        static extern int XSetErrorHandler(XErrorHandler handler);

        [DllImport(Xlib)]
        static extern int XGetGeometry(IntPtr display, nint drawable, out nint root, out int x, out int y, out uint width, out uint height, out uint borderWidth, out uint depth);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int XErrorHandler(IntPtr display, ref XErrorEvent error);

        [StructLayout(LayoutKind.Sequential)]
        struct XErrorEvent {
            public int type;
            public IntPtr display;
            public IntPtr resourceid;
            public IntPtr serial;
            public byte error_code;
            public byte request_code;
            public byte minor_code;
        }
    }
}
#endif
