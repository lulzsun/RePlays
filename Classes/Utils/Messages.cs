using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RePlays.Classes.RazorTemplates;
using RePlays.Classes.RazorTemplates.Components;
using RePlays.Classes.RazorTemplates.SettingsPages;
using RePlays.Classes.Utils;
using RePlays.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using static RePlays.Utils.Functions;

namespace RePlays.Utils {

    public class WebInterface {

        // modals raised while no interface was connected (i.e. minimized to tray), shown on the next initialize
        public static List<string> modalList = [];
        public static Dictionary<string, string> toastList = new();
        // the filter the interface last asked for, so a refresh pushed by the server keeps it
        public static VideoSortSettings videoSortSettings = new() {
            game = "All Games",
            sortBy = "Latest"
        };
        /// <summary>
        /// The settings tabs, in sidebar order. SettingsPage lays them out from this and the web
        /// server re-renders a single one from it, so a tab only has to be listed here to exist.
        /// </summary>
        public static readonly Dictionary<string, Type> settingsPages = new() {
            ["general"] = typeof(GeneralPage),
            ["capture"] = typeof(CapturePage),
            ["editor"] = typeof(EditorPage),
            ["detection"] = typeof(DetectionPage),
            ["keybinds"] = typeof(KeybindsPage),
            ["upload"] = typeof(UploadPage),
            ["storage"] = typeof(StoragePage),
            ["help"] = typeof(HelpPage),
            ["about"] = typeof(AboutPage),
        };

        public static class HtmlRendererFactory {
            private static ServiceProvider? _serviceProvider;

            public static async Task<HtmlRenderer> CreateHtmlRendererAsync() {
                if (_serviceProvider == null) {
                    var services = new ServiceCollection();
                    services.AddLogging();
                    _serviceProvider = services.BuildServiceProvider();
                }

                var loggerFactory = _serviceProvider.GetRequiredService<ILoggerFactory>();
                return await Task.FromResult(new HtmlRenderer(_serviceProvider, loggerFactory));
            }

            public static async Task<string> RenderHtmlAsync<TComponent>() where TComponent : IComponent {
                var parameters = new Dictionary<string, object?> {
                };
                return await RenderHtmlAsync<TComponent>(ParameterView.FromDictionary(parameters));
            }

            public static async Task<string> RenderHtmlAsync<TComponent>(ParameterView parameters) where TComponent : IComponent {
                return await RenderHtmlAsync(typeof(TComponent), parameters);
            }

            public static async Task<string> RenderHtmlAsync(Type componentType, ParameterView parameters) {
                await using var htmlRenderer = await CreateHtmlRendererAsync();
                return await htmlRenderer.Dispatcher.InvokeAsync(async () =>
                    (await htmlRenderer.RenderComponentAsync(componentType, parameters)).ToHtmlString()
                );
            }
        }

        public static string ReceiveMessage(string message) {
            if (message == null) return null;
            message = message.TrimStart('\"').TrimEnd('\"');
            Logger.WriteLine($"{message}");

            switch (message) {
                case "BrowserReady": {
                        GetAudioDevices();
                        WebServer.Start();
#if WINDOWS
                        WindowsInterface.webView2.CoreWebView2.Navigate(GetRePlaysURI());
#endif
                        break;
                    }
                default:
                    break;
            }

            return message;
        }

        /// <summary>
        /// Pushes html to every connected interface, where htmx swaps in its out-of-band fragments.
        /// Returns false if there was nobody to push it to.
        /// </summary>
        private static bool SendWebSocketMessage(string message) {
            var responseMessage = Encoding.UTF8.GetBytes(message);
            bool sent = false;
            foreach (var socket in WebServer.GetActiveSockets()) {
                if (socket.State != WebSocketState.Open) continue;
                try {
                    socket.SendAsync(new ArraySegment<byte>(responseMessage), WebSocketMessageType.Text, true, CancellationToken.None).Wait();
                    sent = true;
                }
                catch (Exception exception) {
                    // a socket that went away mid-send is the interface closing, not an error of the caller
                    Logger.WriteLine($"Failed to send message to interface: {exception.Message}");
                }
            }
            return sent;
        }

        /// <summary>
        /// A settings tab as an out-of-band swap of its panel. Tabs are swapped one by one rather
        /// than as a whole page so the tab the user has open stays open.
        /// </summary>
        public static string RenderSettingsTab(string page) {
            if (!settingsPages.TryGetValue(page, out var componentType)) return "";
            var html = HtmlRendererFactory.RenderHtmlAsync(componentType, ParameterView.Empty).Result;
            return $"<div hx-swap-oob=\"innerHTML:#sett-{page}-page\">{html}</div>";
        }

        /// <summary>
        /// The theme and language belong to the document rather than to any fragment, so they are
        /// applied by a script: on initialize, and again whenever either setting is saved.
        /// </summary>
        public static string RenderPreferences() {
            var settings = SettingsService.Settings.generalSettings;
            var language = WebServer.GetAvailableLocales().Contains(settings.language) ? settings.language : "en";
            return $"<div id=\"preferences\" hx-swap-oob=\"true\"><script>applyPreferences({JsonSerializer.Serialize(settings.theme)}, {JsonSerializer.Serialize(language)});</script></div>";
        }

        /// <summary>
        /// Everything that was raised before the interface (re)connected: toasts still in progress
        /// and the modals nobody was there to see.
        /// </summary>
        public static string RenderPending() {
            string html;
            lock (toastList) html = string.Concat(toastList.Values);
            lock (modalList) {
                html += string.Concat(modalList);
                modalList.Clear();
            }
            return html;
        }

        // the videos that cannot be read which the interface has been told of since RePlays started
        static readonly HashSet<string> corruptedNoticed = new(StringComparer.OrdinalIgnoreCase);
        // those of the last list of videos, which finding again means going through all of them
        static List<Video> lastCorrupted;

        public static List<Video> GetLastCorrupted() {
            lock (corruptedNoticed) return lastCorrupted?.ToList();
        }

        /// <summary> Takes a video that was fixed or deleted off them, ahead of the next list. </summary>
        public static void ForgetCorrupted(string videoPath) {
            lock (corruptedNoticed) {
                lastCorrupted?.RemoveAll(video => string.Equals(video.fileName, System.IO.Path.GetFileName(videoPath), StringComparison.OrdinalIgnoreCase)
                    && string.Equals(video.game, System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(videoPath)), StringComparison.OrdinalIgnoreCase));
            }
        }

        /// <summary>
        ///  Keeps a notification behind the bell for as long as there are videos that cannot be read.
        ///  Returns whether they are to pop up as well: when one of them is new since RePlays
        ///  started, and the user did not ask to hear no more of it (see /videos/corrupted).
        /// </summary>
        public static bool NotifyCorrupted(List<Video> corrupted) {
            lock (corruptedNoticed) lastCorrupted = corrupted.ToList();
            bool shown;
            lock (toastList) shown = toastList.ContainsKey("Corrupted");
            if (corrupted.Count > 0) {
                DisplayToast("Corrupted", "Click to review", "videos.corrupted", title_vals: JsonSerializer.Serialize(new { n = corrupted.Count }),
                    hx_get: "/videos/corrupted", minimized: true);
            }
            else if (shown) DestroyToast("Corrupted");

            lock (corruptedNoticed) {
                bool notice = false;
                foreach (var video in corrupted) {
                    if (corruptedNoticed.Add($"{video.game}/{video.fileName}") && video.metadata.corruptedDismissed != true) notice = true;
                }
                return notice;
            }
        }

        public static void UpdateSettings() {
            SendWebSocketMessage(string.Concat(settingsPages.Keys.Select(RenderSettingsTab)));
        }

        public static void UpdateVideos() {
            // the interface fetches the list itself, so that the urls in it suit whoever is asking
            var vals = WebUtility.HtmlEncode(JsonSerializer.Serialize(videoSortSettings));
            SendWebSocketMessage($"<div hx-swap-oob=\"outerHTML:#update-videos\" id=\"update-videos\" hx-get=\"/videos\" hx-vals=\"{vals}\" hx-trigger=\"load\"></div>");
        }

        /// <param name="hx_post">Route the Confirm button posts to. Without one the modal is only a notice.</param>
        public static void DisplayModal(string context, string title = "Title", string icon = "none", string hx_post = null) {
            var parameters = new Dictionary<string, object?> {
                [nameof(context)] = context,
                [nameof(title)] = title,
                [nameof(icon)] = icon,
                [nameof(hx_post)] = hx_post,
            };
            var html = HtmlRendererFactory.RenderHtmlAsync<Modal>(ParameterView.FromDictionary(parameters)).Result;

            if (!SendWebSocketMessage(html)) {
                lock (modalList) modalList.Add(html);
            }
        }

        /// <param name="update">Brought up by an update rather than asked for.</param>
        public static void DisplayChangelog(List<ChangelogEntry> entries, bool update = false) {
            var html = RenderChangelog(entries, update);
            if (!SendWebSocketMessage(html)) {
                lock (modalList) modalList.Add(html);
            }
        }

        public static string RenderChangelog(List<ChangelogEntry> entries, bool update = false) {
            var parameters = new Dictionary<string, object?> {
                [nameof(entries)] = entries,
                [nameof(update)] = update,
            };
            return HtmlRendererFactory.RenderHtmlAsync<ChangelogModal>(ParameterView.FromDictionary(parameters)).Result;
        }

        /// <param name="hx_get">Route that a click on it asks.</param>
        /// <param name="minimized">Only found behind the bell.</param>
        public static void DisplayToast(string id, string context, string title = "Title", string icon = "none", long progress = 0, long progressMax = 0,
                string title_vals = null, string hx_get = null, bool minimized = false) {
            var parameters = new Dictionary<string, object?> {
                [nameof(id)] = id,
                [nameof(context)] = context,
                [nameof(title)] = title,
                [nameof(icon)] = icon,
                [nameof(progress)] = progress,
                [nameof(progressMax)] = progressMax,
                [nameof(title_vals)] = title_vals,
                [nameof(hx_get)] = hx_get,
                [nameof(minimized)] = minimized,
            };
            var html = HtmlRendererFactory.RenderHtmlAsync<Toast>(ParameterView.FromDictionary(parameters)).Result;

            lock (toastList) {
                if (toastList.TryGetValue(id, out var current) && current == html) return; // prevents message flooding if toast is identical
                toastList[id] = html;
            }

            SendWebSocketMessage(html);
        }

        public static void DestroyToast(string id) {
            lock (toastList) toastList.Remove(id);

            var parameters = new Dictionary<string, object?> {
                [nameof(id)] = id,
                ["context"] = "",
            };
            var html = HtmlRendererFactory.RenderHtmlAsync<Toast>(ParameterView.FromDictionary(parameters)).Result;
            SendWebSocketMessage(html);
        }
    }
}
