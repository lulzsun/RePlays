#pragma warning disable CA1806
using RePlays.Services;
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using static RePlays.Utils.Functions;

namespace RePlays {
#if !WINDOWS
    /// <summary>
    /// The desktop side of RePlays on Linux: a GTK window showing the interface in a WebKitGTK
    /// view, and a tray icon where the desktop has a tray. Neither exists in a headless run
    /// (--headless, which the Decky plugin uses in Game Mode), where the interface is only
    /// reached through the web server.
    /// </summary>
    public static class LinuxInterface {
        // RePlays runs once: whoever holds this port is the running instance, and a second
        // launch asks it to show its window. a named mutex would not do, flatpak gives every
        // instance its own /tmp
        const int InstancePort = 3333;

        static readonly string icon = Path.Join(GetResourcesFolder(), "logo.svg");
        static IntPtr window;
        static Thread uiThread;
        static bool gtkRunning;
        static Socket instanceListener;
        // callbacks handed to GTK have to stay referenced, or they are collected under it
        static readonly List<Delegate> callbacks = [];

        /// <summary>Takes the instance port. False when another RePlays already has it.</summary>
        public static bool TryBecomeInstance() {
            try {
                instanceListener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                instanceListener.Bind(new IPEndPoint(IPAddress.Loopback, InstancePort));
                instanceListener.Listen(10);
            }
            catch (SocketException) {
                instanceListener = null;
                return false;
            }
            new Thread(() => {
                while (true) {
                    try {
                        using Socket handler = instanceListener.Accept();
                        byte[] buffer = new byte[64];
                        int read = handler.Receive(buffer);
                        if (Encoding.UTF8.GetString(buffer, 0, read) == "BringToForeground") {
                            Logger.WriteLine("Another launch asked for the window");
                            Show();
                        }
                    }
                    catch (Exception e) {
                        Logger.WriteLine($"Instance socket exception: {e.Message}");
                        Thread.Sleep(1000);
                    }
                }
            }) { IsBackground = true, Name = "InstanceSocket" }.Start();
            return true;
        }

        /// <summary>Shows the window, starting GTK first when the run began headless.</summary>
        public static void Show() {
            if (gtkRunning) {
                Invoke(InitializeWebView);
                return;
            }
            if (uiThread != null && uiThread.IsAlive) return;
            uiThread = new Thread(() => Create(true)) { Name = "GTK" };
            uiThread.Start();
        }

        public static void Create(bool showWindow) {
            int argc = 0;
            IntPtr argv = IntPtr.Zero;
            try {
                if (!GTK.gtk_init_check(ref argc, ref argv)) {
                    Logger.WriteLine("No display for a window, the interface stays reachable at " + GetRePlaysURI());
                    return;
                }
            }
            catch (DllNotFoundException e) {
                Logger.WriteLine($"GTK is not available ({e.Message}), the interface stays reachable at " + GetRePlaysURI());
                return;
            }

            if (showWindow) InitializeWebView();
            try {
                CreateTray();
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) {
                Logger.WriteLine("No tray icon: libayatana-appindicator3 is not installed");
            }

            gtkRunning = true;
            GTK.gtk_main();
            gtkRunning = false;
        }

        static void CreateTray() {
            IntPtr menu = GTK.gtk_menu_new();
            AddMenuItem(menu, "Open", InitializeWebView);
            IntPtr separator = GTK.gtk_separator_menu_item_new();
            GTK.gtk_menu_shell_append(menu, separator);
            GTK.gtk_widget_show(separator);
            AddMenuItem(menu, "Quit", () => Environment.Exit(0));

            IntPtr indicator = Ayatana.app_indicator_new("RePlays", icon, 0);
            if (indicator == IntPtr.Zero) {
                Logger.WriteLine("Failed to create system tray.");
                return;
            }
            Ayatana.app_indicator_set_status(indicator, 1);
            Ayatana.app_indicator_set_menu(indicator, menu);
        }

        static void AddMenuItem(IntPtr menu, string label, Action action) {
            IntPtr item = GTK.gtk_menu_item_new_with_label(label);
            Connect(item, "activate", action);
            GTK.gtk_menu_shell_append(menu, item);
            GTK.gtk_widget_show(item);
        }

        static void Connect(IntPtr instance, string signal, Action action) {
            GTK.ActivateCallback callback = (_, _) => action();
            callbacks.Add(callback);
            GTK.g_signal_connect_data(instance, signal, callback, IntPtr.Zero, IntPtr.Zero, 0);
        }

        /// <summary>Runs an action on the GTK thread, the only one GTK may be called from.</summary>
        static void Invoke(Action action) {
            GTK.GSourceFunc callback = null;
            callback = _ => {
                try {
                    action();
                }
                catch (Exception e) {
                    Logger.WriteLine($"Error on the GTK thread: {e}");
                }
                lock (callbacks) callbacks.Remove(callback);
                return false;
            };
            lock (callbacks) callbacks.Add(callback);
            GTK.g_idle_add(callback, IntPtr.Zero);
        }

        static void InitializeWebView() {
            if (window != IntPtr.Zero) {
                GTK.gtk_window_present(window);
                return;
            }
            window = GTK.gtk_window_new(GTK.GtkWindowType.GTK_WINDOW_TOPLEVEL);
            GTK.gtk_window_set_title(window, "RePlays");
            GTK.gtk_window_set_default_size(window, 1080, 600);
            if (File.Exists(icon)) GTK.gtk_window_set_icon_from_file(window, icon, IntPtr.Zero);

            IntPtr webView = WebKitGtk.webkit_web_view_new();
            IntPtr settings = WebKitGtk.webkit_settings_new();
            WebKitGtk.webkit_settings_set_user_agent(settings, "RePlays/WebView");
            WebKitGtk.webkit_settings_set_enable_developer_extras(settings, true);
            WebKitGtk.webkit_web_view_set_settings(webView, settings);
            WebKitGtk.webkit_web_view_load_uri(webView, GetRePlaysURI());

            GTK.gtk_container_add(window, webView);
            GTK.gtk_widget_show_all(window);
            // closing the window leaves RePlays recording in the background
            Connect(window, "destroy", () => window = IntPtr.Zero);
            GTK.gtk_window_present(window);
        }
    }

    class Ayatana {
        const string LibAyatanaAppIndicator3 = "libayatana-appindicator3.so.1";

        [DllImport(LibAyatanaAppIndicator3, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr app_indicator_new(string id, string icon, int category);

        [DllImport(LibAyatanaAppIndicator3, CallingConvention = CallingConvention.Cdecl)]
        public static extern void app_indicator_set_status(IntPtr indicator, int status);

        [DllImport(LibAyatanaAppIndicator3, CallingConvention = CallingConvention.Cdecl)]
        public static extern void app_indicator_set_menu(IntPtr indicator, IntPtr menu);
    }

    class GTK {
        const string GtkLibrary = "libgtk-3.so.0";
        const string GLibLibrary = "libglib-2.0.so.0";
        const string GObjectLibrary = "libgobject-2.0.so.0";

        [DllImport(GtkLibrary, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool gtk_init_check(ref int argc, ref IntPtr argv);

        [DllImport(GtkLibrary, CallingConvention = CallingConvention.Cdecl)]
        public static extern void gtk_main();

        [DllImport(GtkLibrary, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr gtk_window_new(GtkWindowType windowType);

        [DllImport(GtkLibrary, CallingConvention = CallingConvention.Cdecl)]
        public static extern void gtk_window_present(IntPtr window);

        [DllImport(GtkLibrary, CallingConvention = CallingConvention.Cdecl)]
        public static extern void gtk_window_set_title(IntPtr window, string title);

        [DllImport(GtkLibrary, CallingConvention = CallingConvention.Cdecl)]
        public static extern void gtk_window_set_default_size(IntPtr window, int width, int height);

        [DllImport(GtkLibrary, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool gtk_window_set_icon_from_file(IntPtr window, string filename, IntPtr error);

        [DllImport(GtkLibrary, CallingConvention = CallingConvention.Cdecl)]
        public static extern void gtk_container_add(IntPtr container, IntPtr widget);

        [DllImport(GtkLibrary, CallingConvention = CallingConvention.Cdecl)]
        public static extern void gtk_widget_show_all(IntPtr widget);

        [DllImport(GtkLibrary, CallingConvention = CallingConvention.Cdecl)]
        public static extern void gtk_widget_show(IntPtr widget);

        [DllImport(GtkLibrary, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr gtk_menu_new();

        [DllImport(GtkLibrary, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr gtk_menu_item_new_with_label(string label);

        [DllImport(GtkLibrary, CallingConvention = CallingConvention.Cdecl)]
        public static extern void gtk_menu_shell_append(IntPtr menuShell, IntPtr child);

        [DllImport(GtkLibrary, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr gtk_separator_menu_item_new();

        [DllImport(GObjectLibrary, CallingConvention = CallingConvention.Cdecl)]
        public static extern ulong g_signal_connect_data(IntPtr instance, string detailed_signal, ActivateCallback handler, IntPtr data, IntPtr destroyData, int connectFlags);

        [DllImport(GLibLibrary, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint g_idle_add(GSourceFunc function, IntPtr data);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void ActivateCallback(IntPtr widget, IntPtr userData);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public delegate bool GSourceFunc(IntPtr userData);

        public enum GtkWindowType {
            GTK_WINDOW_TOPLEVEL = 0,
        }
    }

    class WebKitGtk {
        const string WebKitGtkLibrary = "libwebkit2gtk-4.1.so.0";

        [DllImport(WebKitGtkLibrary, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr webkit_web_view_new();

        [DllImport(WebKitGtkLibrary, CallingConvention = CallingConvention.Cdecl)]
        public static extern void webkit_web_view_load_uri(IntPtr webView, string uri);

        [DllImport(WebKitGtkLibrary, CallingConvention = CallingConvention.Cdecl)]
        public static extern void webkit_web_view_set_settings(IntPtr webView, IntPtr settings);

        [DllImport(WebKitGtkLibrary, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr webkit_settings_new();

        [DllImport(WebKitGtkLibrary, CallingConvention = CallingConvention.Cdecl)]
        public static extern void webkit_settings_set_enable_developer_extras(IntPtr settings, [MarshalAs(UnmanagedType.Bool)] bool enable);

        [DllImport(WebKitGtkLibrary, CallingConvention = CallingConvention.Cdecl)]
        public static extern void webkit_settings_set_user_agent(IntPtr settings, string userAgent);
    }
#endif
}
