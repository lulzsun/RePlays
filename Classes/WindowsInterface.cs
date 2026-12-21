#if WINDOWS
using Microsoft.Web.WebView2.Core;
using RePlays.Recorders;
using RePlays.Services;
using RePlays.Utils;
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using static RePlays.Utils.Functions;

namespace RePlays {
    public partial class WindowsInterface : Form {
        public static Microsoft.Web.WebView2.WinForms.WebView2 webView2;
        public ContextMenuStrip recentLinksMenu;
        public static WindowsInterface Instance;
        private static Socket listener;

        [DllImport("DwmApi")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, int[] attrValue, int attrSize);

        // https://stackoverflow.com/a/64927217
        protected override void OnHandleCreated(EventArgs e) {
            if (DwmSetWindowAttribute(Handle, 19, new[] { 1 }, 4) != 0)
                DwmSetWindowAttribute(Handle, 20, new[] { 1 }, 4);
        }

        public WindowsInterface() {
            Instance = this;
            InitializeComponent();
            notifyIcon1.Icon = this.Icon;

            // INIT RECORDER API
            if (!File.Exists(Path.Join(Application.StartupPath, "obs.dll"))) {
#if DEBUG
                WebInterface.DisplayModal("Missing obs.dll, make sure to check to wiki to learn how to build libobs", "Warning", "warning");
#else
                WebInterface.DisplayModal("Missing obs.dll, recording may not be functional", "Warning", "warning");
#endif
                if (File.Exists(Path.Join(GetPlaysLtcFolder(), "PlaysTVComm.exe"))) {
                    RecordingService.Start(typeof(PlaysLTCRecorder));
                }
            }
            else {
                RecordingService.Start(typeof(LibObsRecorder));
            }

            Thread socketThread = new(StartSocketServer);
            socketThread.Start();
        }

        private void WindowsInterface_Load(object sender, System.EventArgs e) {
            recentLinksMenu = new();
            recentLinksMenu.Items.Add("Left click to copy to clipboard. Right click to open URL.").Enabled = false;

            if (SettingsService.Settings.generalSettings.startMinimized) {
                this.Size = GetScaledWindowSize();
                this._PreviousSize = this.Size;
                CenterToScreen();
                this.WindowState = FormWindowState.Minimized;
                this.FormBorderStyle = FormBorderStyle.SizableToolWindow;
                this.Opacity = 0;
                this.ShowInTaskbar = false;
                label1.Visible = false;
                firstTime = false;
            }
            else {
                InitializeWebView2();
            }
        }

        private Size GetScaledWindowSize() {
            // base window size is tuned for a 1080p display; scale it up proportionally
            // on higher resolution displays so it keeps the same apparent size
            var screenBounds = (Screen.FromControl(this) ?? Screen.PrimaryScreen).Bounds;
            double scale = Math.Max(1.0, Math.Min(screenBounds.Width / 1920.0, screenBounds.Height / 1080.0));
            return new Size((int)Math.Round(1080 * scale), (int)Math.Round(600 * scale));
        }

        private void RefreshLoader() {
            pictureBox1.Size = new Size(128, 128);
            pictureBox1.Location = new Point((this.Size.Width / 2) - (pictureBox1.Size.Width / 2),
                                            (this.Size.Height / 2) - (pictureBox1.Size.Height / 2));
            pictureBox1.Refresh();
        }

        // Read once per run: recreating the webview with a different language can fail.
        static string webViewLanguage;
        private static string GetWebViewLanguage() {
            if (webViewLanguage == null) {
                string language = SettingsService.Settings.generalSettings.language;
                webViewLanguage = string.IsNullOrWhiteSpace(language) ? "en" : language;
            }
            return webViewLanguage;
        }

        bool firstLaunch = true;
        private async void InitializeWebView2() {
            RefreshLoader();

            try {
                if (firstLaunch) {
                    Logger.WriteLine("WebView2 Version: " + CoreWebView2Environment.GetAvailableBrowserVersionString());
                    firstLaunch = false;
                }
            }
            catch (WebView2RuntimeNotFoundException exception) {
                Logger.WriteLine(exception.Message);
                Logger.WriteLine("Prompting user to install WebView2");
                DialogResult result =
                    MessageBox.Show(
                        "Microsoft Edge WebView2 Runtime is required to run this application.",
                        "Missing Microsoft Edge WebView2 Runtime", MessageBoxButtons.OK);
            }

            if (webView2 == null || webView2.IsDisposed) {
                webView2 = new Microsoft.Web.WebView2.WinForms.WebView2();
                webView2.Dock = DockStyle.Fill;
                webView2.CoreWebView2InitializationCompleted += CoreWebView2InitializationCompleted;
                webView2.WebMessageReceived += WebMessageReceived;
                CoreWebView2EnvironmentOptions environmentOptions = new CoreWebView2EnvironmentOptions() {
                    AdditionalBrowserArguments = "--unlimited-storage --disable-web-security --allow-file-access-from-files --allow-file-access",
                    Language = GetWebViewLanguage()
                };
                CoreWebView2Environment environment = await CoreWebView2Environment.CreateAsync(null, GetCfgFolder(), environmentOptions);
                await webView2.EnsureCoreWebView2Async(environment);
            }
        }

        private void DisposeWebView2() {
            if (webView2 != null && !webView2.IsDisposed) {
                webView2.CoreWebView2.PermissionRequested -= CoreWebView2PermissionRequested;
                webView2.CoreWebView2.NewWindowRequested -= CoreWebView2NewWindowRequested;
                webView2.CoreWebView2InitializationCompleted -= CoreWebView2InitializationCompleted;
                webView2.WebMessageReceived -= WebMessageReceived;
                webView2.Dispose();
                webView2 = null;
            }
            System.GC.Collect();
            System.GC.WaitForPendingFinalizers();
            System.GC.Collect();
        }

        private async void CoreWebView2InitializationCompleted(object sender, CoreWebView2InitializationCompletedEventArgs e) {
            await webView2.CoreWebView2.CallDevToolsProtocolMethodAsync("Security.setIgnoreCertificateErrors", "{\"ignore\": true}");
            webView2.CoreWebView2.Settings.UserAgent = "RePlays/WebView";
            webView2.CoreWebView2.Settings.IsStatusBarEnabled = false;
            webView2.CoreWebView2.Settings.IsWebMessageEnabled = true;
            webView2.CoreWebView2.PermissionRequested += CoreWebView2PermissionRequested;
            webView2.CoreWebView2.NewWindowRequested += CoreWebView2NewWindowRequested;
#if DEBUG
            webView2.CoreWebView2.SetVirtualHostNameToFolderMapping("videos.replays.app", GetPlaysFolder(), CoreWebView2HostResourceAccessKind.Allow);
            webView2.CoreWebView2.SetVirtualHostNameToFolderMapping("replays.app", GetSolutionPath() + "/wwwroot/", CoreWebView2HostResourceAccessKind.Allow);
#elif RELEASE
            webView2.CoreWebView2.SetVirtualHostNameToFolderMapping("replays.app", Application.StartupPath + "/wwwroot/", CoreWebView2HostResourceAccessKind.Allow);
            webView2.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
#endif
            webView2.CoreWebView2.Navigate("https://replays.app/preload.html");
        }

        private void CoreWebView2PermissionRequested(object sender, CoreWebView2PermissionRequestedEventArgs e) {
            e.State = CoreWebView2PermissionState.Allow;
        }

        // A link that leaves the interface (target="_blank") belongs in the user's own browser,
        // not in a second window of this one
        private void CoreWebView2NewWindowRequested(object sender, CoreWebView2NewWindowRequestedEventArgs e) {
            e.Handled = true;
            if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)) {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }
        }

        bool firstTime = true;
        private void WebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e) {
            var webMessage = WebInterface.ReceiveMessage(e.WebMessageAsJson);
            if (!this.Controls.Contains(webView2) && webMessage == "Initialize") {
                this.Controls.Add(webView2);
                webView2.BringToFront();
                if (firstTime) {
                    this.Size = GetScaledWindowSize();
                    this._PreviousSize = this.Size;
                    this.FormBorderStyle = FormBorderStyle.Sizable;
                    CenterToScreen();
                    firstTime = false;
                }
            }
        }

        private void WindowsInterface_FormClosing(object sender, FormClosingEventArgs e) {
            if (e.CloseReason != CloseReason.UserClosing) {
                return;
            }
            if (SettingsService.Settings.generalSettings.closeToTray) {
                e.Cancel = true;
            }
            this.WindowState = FormWindowState.Minimized;
            this.FormBorderStyle = FormBorderStyle.SizableToolWindow;
            this.Opacity = 0;
            this.ShowInTaskbar = false;
            label1.Visible = false;
            DisposeWebView2();
        }

        FormWindowState _PreviousWindowState;
        Size _PreviousSize;

        private void WindowsInterface_Resize(object sender, System.EventArgs e) {
            RefreshLoader();

            if (this.WindowState != FormWindowState.Minimized) {
                if (!firstTime) InitializeWebView2();
                this.ShowInTaskbar = true;
                _PreviousWindowState = WindowState;
                _PreviousSize = Size;
            }
        }

        private static void StartSocketServer() {
            int port = 3333;
            IPAddress ipAddress = IPAddress.Parse("127.0.0.1");
            IPEndPoint localEndPoint = new(ipAddress, port);
            listener = new(ipAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp);

            try {
                listener.Bind(localEndPoint);
                listener.Listen(10);

                while (true) {
                    Socket handler = listener.Accept();
                    string message = ReceiveMessage(handler);

                    if (message == "BringToForeground") {
                        Logger.WriteLine($"Got socket message: {message}");
                        Instance.Invoke((MethodInvoker)(() => Instance.InitializeWebView2()));
                        Instance.Invoke((MethodInvoker)(() => Instance.ActivateFormAndRestoreWindowState()));
                    }

                    handler.Shutdown(SocketShutdown.Both);
                    handler.Close();
                }
            }
            catch (Exception ex) {
                Logger.WriteLine($"Socket server exception: {ex.Message}");
            }
        }

        static string ReceiveMessage(Socket socket) {
            byte[] buffer = new byte[1024];
            int bytesRead = socket.Receive(buffer);
            return Encoding.UTF8.GetString(buffer, 0, bytesRead);
        }

        private void notifyIcon1_DoubleClick(object sender, System.EventArgs e) {
            ActivateFormAndRestoreWindowState();
        }

        private void ActivateFormAndRestoreWindowState() {
            this.Activate();
            if (this.WindowState == FormWindowState.Minimized) {
                this.Opacity = 100;
                this.FormBorderStyle = FormBorderStyle.Sizable;
                this.WindowState = _PreviousWindowState;
                this.Size = _PreviousSize;
                this.BringToFront();
            }
        }

        private void exitToolStripMenuItem_Click(object sender, System.EventArgs e) {
            notifyIcon1.Visible = false;
            this.Close();
            listener.Dispose();
            Application.Exit();
        }

        private void checkForUpdatesToolStripMenuItem_Click(object sender, System.EventArgs e) {
            Updater.CheckForUpdates();
        }

        bool moving;
        Point offset;
        Point original;
        private void WindowsInterface_MouseDown(object sender, MouseEventArgs e) {
            moving = true;
            this.Capture = true;
            offset = MousePosition;
            original = this.Location;
        }

        private void WindowsInterface_MouseMove(object sender, MouseEventArgs e) {
            if (!moving)
                return;

            int x = original.X + MousePosition.X - offset.X;
            int y = original.Y + MousePosition.Y - offset.Y;

            this.Location = new Point(x, y);
        }

        private void WindowsInterface_MouseUp(object sender, MouseEventArgs e) {
            moving = false;
            this.Capture = false;
        }

        private void recentLinks_ToolStripMenuItem_DropDownOpening(object sender, System.EventArgs e) {
            PopulateRecentLinks(recentLinksToolStripMenuItem.DropDown.Items);
        }

        public void PopulateRecentLinks(ToolStripItemCollection itemCollection = null) {
            if (itemCollection == null) {
                PopulateRecentLinks(recentLinksMenu.Items);
                recentLinksMenu.Show(Cursor.Position);
                return;
            }

            for (int i = 1; i < itemCollection.Count; i++) {
                itemCollection.RemoveAt(i);
            }
            foreach (var url in SettingsService.Settings.uploadSettings.recentLinks) {
                itemCollection.Add(url).MouseDown += (s, e) => {
                    if (e.Button == MouseButtons.Right) {
                        Process.Start(new ProcessStartInfo(url.Split("] ")[1]) { UseShellExecute = true });
                    }
                    else if (e.Button == MouseButtons.Left) {
                        Clipboard.SetText(url.Split("] ")[1]);
                    }
                };
            }
        }

        public void DisplayNotification(string title, string context) {
            notifyIcon1.BalloonTipText = context;
            notifyIcon1.BalloonTipIcon = ToolTipIcon.Info;
            notifyIcon1.BalloonTipTitle = title;
            notifyIcon1.ShowBalloonTip(500);
        }

        public void HideRecentLinks() {
            recentLinksMenu.Hide();
        }
    }
}
#endif