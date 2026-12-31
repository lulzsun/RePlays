using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using RePlays.Classes.RazorTemplates;
using RePlays.Classes.RazorTemplates.Components;
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static RePlays.Utils.WebInterface;
using RePlays.Services;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RePlays.Classes.Utils {
    public static class WebServer {
        static IWebHost server;
        static bool isRunning;
        static bool isRestarting;
        static CancellationTokenSource restarting = new();
        static List<WebSocket> activeSockets = [];
        // the compressions and uploads under way, as "compress <path>" or "upload <path>"
        static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> busyVideos = new();
        /// <summary>
        /// Where the static assets are served from. Razor pages use it to enumerate shipped assets
        /// (see GetAvailableLocales) so the markup can never offer something that is not there.
        /// </summary>
        public static string WebRootDirectory { get; private set; } = "";

        /// <summary>
        /// The languages that have a locale file in wwwroot/static/locales, e.g. ["en"].
        /// </summary>
        public static List<string> GetAvailableLocales() {
            var localeDir = Path.Join(WebRootDirectory, "/static/locales/");
            if (!Directory.Exists(localeDir)) return [];
            return [.. Directory.EnumerateFiles(localeDir, "*.json")
                .Select(Path.GetFileNameWithoutExtension)
                .Order()];
        }

        // Hosts a browser may address this server by: localhost, this machine's name, the name it
        // answers to over mdns, or a plain ip address. A name can be rebound to this machine by whoever owns it, an address cannot.
        static bool IsAllowedHost(string host) {
            if (string.IsNullOrEmpty(host)) return false;
            if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
            if (host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return true;
            if (host.Equals(MdnsResponder.HostName, StringComparison.OrdinalIgnoreCase)) return true;
            return IPAddress.TryParse(host.Trim('[', ']'), out _);
        }

        public const int Port = 3001;
        /// <summary>
        /// Whether the server also listens on port 80, where a name needs no port after it.
        /// </summary>
        public static bool OnDefaultPort { get; private set; }

        static bool IsPortFree(int port) {
            try {
                var listener = TcpListener.Create(port);
                listener.Start();
                listener.Stop();
                return true;
            }
            catch (SocketException) {
                return false;
            }
        }

        /// <summary>
        /// The address other devices on the network reach this machine by, or null without a network.
        /// </summary>
        public static string GetLanAddress() {
            try {
                // connecting a udp socket sends nothing, it only has the system pick the outgoing interface
                using Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.Connect("192.0.2.1", 9);
                return (socket.LocalEndPoint as IPEndPoint)?.Address.ToString();
            }
            catch (SocketException) {
                return null;
            }
        }

        public static void Start() {
            if (isRunning) {
                return;
            }
            // only listens beyond this machine when the user asked for it
            var lanAccess = SettingsService.Settings.generalSettings.lanAccess;
            var urls = $"http://{(lanAccess ? "*" : "localhost")}:{Port}/";
            // port 80 is often taken by something else (or not ours to take), so it is a bonus
            OnDefaultPort = lanAccess && IsPortFree(80);
            if (OnDefaultPort) urls += ";http://*:80/";
#if RELEASE
            string webRootDir = Path.Join(Functions.GetStartupPath(), "/wwwroot/");
#else
            string webRootDir = Path.Join(Functions.GetSolutionPath(), "/wwwroot/");
#endif
            if (!Path.Exists(webRootDir)) webRootDir = Functions.GetPlaysFolder();
            WebRootDirectory = webRootDir;

            server = WebHost.CreateDefaultBuilder([$"--urls={urls}"])
                .ConfigureServices(services => {
                    services.AddRouting();
                })
                .Configure(app => {
                    // Another site can point its own name at 127.0.0.1 (dns rebinding) and would then
                    // pass as same-origin, but its requests still carry that name in the Host header.
                    app.Use(async (context, next) => {
                        if (!IsAllowedHost(context.Request.Host.Host)) {
                            context.Response.StatusCode = StatusCodes.Status403Forbidden;
                            return;
                        }
                        await next();
                    });

                    // A video that is asked for is held open for a while (see OpenVideos), as a player
                    // asks for it part by part
                    app.Use(async (context, next) => {
                        var path = context.Request.Path.Value ?? "";
                        if (new[] { ".mp4", ".mkv", ".mov", ".flv" }.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) {
                            var playsFolder = Path.GetFullPath(Functions.GetPlaysFolder());
                            var filePath = Path.GetFullPath(Path.Join(playsFolder, path));
                            if (!Path.GetRelativePath(playsFolder, filePath).StartsWith("..")) OpenVideos.Keep(filePath);
                        }
                        await next();
                    });

                    // Serve videos
                    app.UseStaticFiles(new StaticFileOptions {
                        ServeUnknownFileTypes = true,
                        FileProvider = new PhysicalFileProvider(Functions.GetPlaysFolder()),
                        //RequestPath = "/videos"
                    });

                    var fsOptions = new FileServerOptions {
                        FileProvider = new PhysicalFileProvider(webRootDir),
                    };
                    fsOptions.StaticFileOptions.OnPrepareResponse = (context) => {
                        // Disable caching of all static files.
                        context.Context.Response.Headers.Append("Cache-Control", "no-cache, no-store");
                        context.Context.Response.Headers.Append("Pragma", "no-cache");
                        context.Context.Response.Headers.Append("Expires", "0");
                    };

                    app.UseFileServer(fsOptions);

                    // Enable WebSocket support
                    app.UseWebSockets();

                    // Map WebSocket endpoint
                    app.Use(async (context, next) => {
                        if (context.Request.Path == "/ws" && context.WebSockets.IsWebSocketRequest) {
                            // browsers do not hold websockets to the same-origin policy, so without
                            // this any site the user visits could listen in on what is pushed
                            var origin = context.Request.Headers["Origin"].ToString();
                            if (isRestarting) {
                                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                                return;
                            }
                            // (the host was checked above, so same-origin is enough)
                            if (origin != "" && origin != $"http://{context.Request.Host}") {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                return;
                            }
                            var webSocket = await context.WebSockets.AcceptWebSocketAsync();
                            lock (activeSockets) activeSockets.Add(webSocket);
                            await HandleWebSocket(context, webSocket);
                        }
                        else await next();
                    });

                    // Everything the interface changes, it changes through htmx, which marks its
                    // requests with a header that a page of another site cannot add without a CORS
                    // preflight (which is never answered here). Refusing the rest keeps other sites
                    // from driving these routes.
                    app.Use(async (context, next) => {
                        if (context.Request.Method != "GET" && !context.Request.Headers.ContainsKey("HX-Request")) {
                            context.Response.StatusCode = StatusCodes.Status403Forbidden;
                            return;
                        }
                        await next();
                    });

                    app.UseRouter(routes => {
                        static async Task<JsonObject> ReadJsonBody(HttpContext context) {
                            using StreamReader reader = new(context.Request.Body, Encoding.UTF8);
                            var body = await reader.ReadToEndAsync();
                            if (string.IsNullOrWhiteSpace(body)) return [];
                            return JsonNode.Parse(body)?.AsObject() ?? [];
                        }

                        static async Task Respond(HttpContext context, string html = "Ok") {
                            context.Response.ContentType = "text/html";
                            await context.Response.WriteAsync(html);
                        }

                        // Prepares index.html app
                        routes.MapGet("initialize", async context => {
                            var html = HtmlRendererFactory.RenderHtmlAsync<App>().Result;
                            // The theme and language, and the toasts and modals raised while no
                            // interface was connected, all target containers inside the app, so
                            // they go after it
                            await Respond(context, html + RenderPreferences() + RenderPending());
                        });

                        async Task RenderIndexHtml(HttpContext context) {
                            using FileStream fs = new(webRootDir + "/index.html", FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.Asynchronous);
                            using StreamReader reader = new(fs, Encoding.UTF8);
                            await context.Response.WriteAsync(await reader.ReadToEndAsync());
                        }

                        routes.MapGet("/", RenderIndexHtml);
                        routes.MapGet("sessions", RenderIndexHtml);
                        routes.MapGet("clips", RenderIndexHtml);
                        routes.MapGet("photos", RenderIndexHtml);
                        routes.MapGet("player/{*path}", RenderIndexHtml);

                        // The interface names a video by its path inside the plays folder
                        // ("Game/2024_01_01_12_00_00-ses.mp4"). Resolves that to the file, or to null
                        // when it does not name an existing file in there.
                        // Finding the plays folder looks at the drives, so one who asks about many
                        // videos finds it once and passes it along, and may do without the look at
                        // each file, which takes seconds on a slow drive.
                        static string ResolveVideo(string video, string playsFolder = null, bool mustExist = true) {
                            if (string.IsNullOrWhiteSpace(video)) return null;
                            playsFolder = Path.GetFullPath(playsFolder ?? Functions.GetPlaysFolder());
                            var filePath = Path.GetFullPath(Path.Join(playsFolder, video));
                            var relativePath = Path.GetRelativePath(playsFolder, filePath);
                            if (relativePath.StartsWith("..") || Path.IsPathRooted(relativePath) || (mustExist && !File.Exists(filePath))) return null;
                            return filePath;
                        }

                        // Retrieve videos, filtered the way the interface last asked for them
                        async Task RenderVideos(HttpContext context) {
                            var parameters = new Dictionary<string, object?> {
                                ["game"] = videoSortSettings.game,
                                ["sortBy"] = videoSortSettings.sortBy,
                                ["isRePlaysWebView"] = context.Request.Headers["User-Agent"].ToString().Equals("RePlays/WebView")
                            };
                            await Respond(context, HtmlRendererFactory.RenderHtmlAsync<VideosPage>(ParameterView.FromDictionary(parameters)).Result);
                        }

                        routes.MapGet("videos", async context => {
                            var game = context.Request.Query["game"].ToString();
                            var sortBy = context.Request.Query["sortBy"].ToString();
                            if (game != "") videoSortSettings.game = game;
                            if (sortBy is "Latest" or "Oldest" or "Smallest" or "Largest") videoSortSettings.sortBy = sortBy;
                            await RenderVideos(context);
                        });

                        routes.MapPost("videos/delete", async context => {
                            foreach (var video in (await context.Request.ReadFormAsync())["video"]) {
                                var filePath = ResolveVideo(video);
                                if (filePath == null) continue;
                                // a video that was playing a moment ago can still be held open
                                for (var attempt = 0; ; attempt++) {
                                    try {
                                        Functions.DeleteVideo(filePath);
                                        break;
                                    }
                                    catch (Exception e) {
                                        if (attempt == 5) {
                                            DisplayModal("Failed to delete video (in use by another process?) \n " + filePath, "Delete Failed", "warning");
                                            Logger.WriteLine($"Failed to delete video: {e.Message}");
                                            break;
                                        }
                                        await Task.Delay(2000);
                                    }
                                }
                            }
                            await RenderVideos(context);
                        });

                        routes.MapPost("videos/show", async context => {
                            var filePath = ResolveVideo((await context.Request.ReadFormAsync())["video"]);
                            if (filePath != null) Functions.ShowInFileManager(filePath, true);
                            await Respond(context);
                        });

                        // The videos that cannot be read, in a modal (see CorruptedModal). It pops up by
                        // itself with the list of videos, and this is its way back in from the page.
                        routes.MapGet("videos/corrupted", async context => {
                            // Those of the last list, as finding them again takes as long as the list.
                            // Not even looked at: on a slow drive that is seconds for each.
                            var videos = GetLastCorrupted() ?? Functions.GetAllVideos("All Games", "Latest", true).corrupted;
                            var parameters = new Dictionary<string, object?> { [nameof(videos)] = videos };
                            await Respond(context, HtmlRendererFactory.RenderHtmlAsync<CorruptedModal>(ParameterView.FromDictionary(parameters)).Result);
                        });

                        // Its Confirm: without "remind me next time" the videos it listed are not
                        // brought up again, so that it only pops up for one that is new
                        routes.MapPost("videos/corrupted", async context => {
                            var form = await context.Request.ReadFormAsync();
                            bool remind = form["remind"] == "on";
                            var playsFolder = Functions.GetPlaysFolder();
                            foreach (var video in form["listed"]) {
                                var filePath = ResolveVideo(video, playsFolder, mustExist: false);
                                if (filePath != null) Functions.DismissCorrupted(filePath, !remind);
                            }
                            await Respond(context);
                        });

                        // A row of it, as it is after what one of its buttons did
                        async Task RenderCorruptedRow(HttpContext context, string filePath, string state) {
                            var file = new FileInfo(filePath);
                            var parameters = new Dictionary<string, object?> {
                                ["video"] = Path.GetRelativePath(Functions.GetPlaysFolder(), filePath).Replace('\\', '/'),
                                ["size"] = file.Length,
                                ["date"] = file.CreationTime,
                                ["state"] = state,
                            };
                            await Respond(context, HtmlRendererFactory.RenderHtmlAsync<CorruptedRow>(ParameterView.FromDictionary(parameters)).Result);
                        }

                        routes.MapPost("videos/corrupted/repair", async context => {
                            var filePath = ResolveVideo((await context.Request.ReadFormAsync())["video"]);
                            if (filePath == null) {
                                await Respond(context, "");
                                return;
                            }
                            // copies the whole video, which takes minutes for a long one
                            bool repaired = await Task.Run(() => Functions.RepairVideo(filePath));
                            if (repaired) {
                                ForgetCorrupted(filePath);
                                UpdateVideos();
                            }
                            await RenderCorruptedRow(context, filePath, repaired ? "fixed" : "failed");
                        });

                        routes.MapPost("videos/corrupted/delete", async context => {
                            var filePath = ResolveVideo((await context.Request.ReadFormAsync())["video"]);
                            try {
                                if (filePath != null) Functions.DeleteVideo(filePath);
                            }
                            catch (Exception e) {
                                DisplayModal("Failed to delete video (in use by another process?) \n " + filePath, "Delete Failed", "warning");
                                Logger.WriteLine($"Failed to delete video: {e.Message}");
                                await RenderCorruptedRow(context, filePath, null);
                                return;
                            }
                            if (filePath != null) ForgetCorrupted(filePath);
                            UpdateVideos();
                            // its row goes with it, and the focus to the one beside it
                            await Respond(context, "<script>focusModalRow(); document.currentScript.remove();</script>");
                        });

                        // Compressing and uploading ask a question first, so each has a GET that
                        // answers with the modal asking it and a POST that the modal confirms with
                        async Task RenderVideoModal<TModal>(HttpContext context) where TModal : IComponent {
                            var video = context.Request.Query["video"].ToString().Replace('\\', '/').TrimStart('/');
                            if (ResolveVideo(video) == null) {
                                context.Response.StatusCode = StatusCodes.Status404NotFound;
                                return;
                            }
                            var parameters = new Dictionary<string, object?> { [nameof(video)] = video };
                            await Respond(context, HtmlRendererFactory.RenderHtmlAsync<TModal>(ParameterView.FromDictionary(parameters)).Result);
                        }

                        // Their POST lasts as long as the job, which is what the page shows the video
                        // as busy by (see VideoBusy). A job that a video already has running is not
                        // started again, whichever button asks.
                        async Task RunVideoJob(HttpContext context, string job, Func<Task> run) {
                            if (busyVideos.TryAdd(job, 0)) {
                                try {
                                    await run();
                                }
                                catch (Exception e) {
                                    Logger.WriteLine($"Failed to {job}: {e.Message}");
                                }
                                finally {
                                    busyVideos.TryRemove(job, out _);
                                }
                            }
                            await Respond(context);
                        }

                        routes.MapGet("videos/compress", RenderVideoModal<CompressModal>);

                        routes.MapPost("videos/compress", async context => {
                            var form = await context.Request.ReadFormAsync();
                            var filePath = ResolveVideo(form["video"]);
                            var quality = form["quality"].ToString();
                            // the preset ends up on ffmpeg's command line, so only known ones get there
                            Func<Task> run = () => Task.CompletedTask;
                            if (filePath != null && CompressModal.discord.TryGetValue(quality, out var megabytes)) {
                                run = () => Compression.CompressForDiscord(filePath, Path.GetFileName(Path.GetDirectoryName(filePath)), megabytes);
                            }
                            else if (filePath != null && CompressModal.presets.Contains(quality)) {
                                run = () => Compression.CompressFile(filePath, new CompressClip {
                                    filePath = filePath,
                                    game = Path.GetFileName(Path.GetDirectoryName(filePath)),
                                    quality = quality
                                });
                            }
                            await RunVideoJob(context, $"compress {filePath}", run);
                        });

                        routes.MapGet("videos/upload", RenderVideoModal<UploadModal>);

                        routes.MapPost("videos/upload", async context => {
                            var form = await context.Request.ReadFormAsync();
                            var filePath = ResolveVideo(form["video"]);
                            var destination = form["destination"].ToString();
                            // the destination picks the uploader class by name, so only known ones get there
                            Func<Task> run = () => Task.CompletedTask;
                            if (filePath != null && UploadModal.destinations.Contains(destination)) {
                                var title = form["title"].ToString();
                                if (string.IsNullOrWhiteSpace(title)) title = Path.GetFileNameWithoutExtension(filePath);
                                Logger.WriteLine($"Preparing to upload {filePath} to {destination}");
                                run = () => UploadService.Upload(destination, title, filePath, Path.GetFileName(Path.GetDirectoryName(filePath)), form["makePublic"] == "on");
                            }
                            await RunVideoJob(context, $"upload {filePath}", run);
                        });

                        // The clips on the editor's timeline, as json: [{ start, duration }] in seconds
                        routes.MapPost("videos/clips", async context => {
                            var form = await context.Request.ReadFormAsync();
                            var filePath = ResolveVideo(form["video"]);
                            ClipSegment[] clipSegments = [];
                            try {
                                clipSegments = JsonSerializer.Deserialize<ClipSegment[]>(form["clipSegments"].ToString()) ?? [];
                            }
                            catch (JsonException ex) {
                                Logger.WriteLine($"Could not read clip segments: {ex.Message}");
                            }
                            if (filePath == null || clipSegments.Length == 0 || clipSegments.Any(c => c.start < 0 || c.duration <= 0)) {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                return;
                            }
                            // The sections of the audio tracks that play at another level, as json:
                            // [{ track, start, duration, level }] in seconds, a level of 1 being as recorded
                            AudioSection[] audioSections = [];
                            try {
                                audioSections = (JsonSerializer.Deserialize<AudioSection[]>(form["audioSections"].ToString() is { Length: > 0 } json ? json : "[]") ?? [])
                                    .Where(s => s.track >= 1 && s.duration > 0 && float.IsFinite(s.start) && float.IsFinite(s.level)).ToArray();
                                foreach (var section in audioSections) section.level = Math.Clamp(section.level, 0, 2);
                            }
                            catch (JsonException ex) {
                                Logger.WriteLine($"Could not read audio sections: {ex.Message}");
                            }

                            // Rendering can take minutes, and the response waits for it: the save
                            // button is busy for as long as its request is. The render does not
                            // depend on the request, so it finishes even if the client goes away.
                            var game = Path.GetFileName(Path.GetDirectoryName(filePath));
                            var videoPath = Path.GetRelativePath(Functions.GetPlaysFolder(), filePath);
                            await Task.Run(() => {
                                // each clip as a file of its own, rather than all of them joined into one
                                if (form["separate"] == "true" && clipSegments.Length > 1) {
                                    int created = clipSegments.Count(segment => Functions.CreateClip(game, videoPath, [segment], audioSections: audioSections) != null);
                                    if (created == clipSegments.Length) DisplayModal($"Successfully created {created} separate clips", "Success", "success");
                                    else DisplayModal($"Created {created} of {clipSegments.Length} separate clips", created > 0 ? "Warning" : "Error", "warning");
                                    if (created > 0) UpdateVideos();
                                }
                                else if (Functions.CreateClip(game, videoPath, clipSegments, audioSections: audioSections) == null) {
                                    DisplayModal("Failed to create clip", "Error", "warning");
                                }
                                else {
                                    DisplayModal("Successfully created clip", "Success", "success");
                                    UpdateVideos();
                                }
                            });
                            await Respond(context);
                        });

                        // The parts of the player that come from the video rather than from the
                        // browser: its bookmarks, and what can be done with it
                        async Task RenderPlayer(HttpContext context, string video, bool opened = false) {
                            video = (video ?? "").Replace('\\', '/').TrimStart('/');
                            if (ResolveVideo(video) == null) {
                                context.Response.StatusCode = StatusCodes.Status404NotFound;
                                return;
                            }
                            var parameters = new Dictionary<string, object?> { [nameof(video)] = video, [nameof(opened)] = opened };
                            await Respond(context, HtmlRendererFactory.RenderHtmlAsync<PlayerPage>(ParameterView.FromDictionary(parameters)).Result);
                        }

                        routes.MapGet("videos/player", context => RenderPlayer(context, context.Request.Query["video"], true));

                        // The loudness of a video along its length, as a shape that stretches over the
                        // seek bar. The answer to a video's first request waits on ffmpeg.
                        routes.MapGet("videos/waveform", async context => {
                            var filePath = ResolveVideo(context.Request.Query["video"]);
                            // one of the audio tracks, for the editor's lanes; the mix of them all otherwise
                            if (!int.TryParse(context.Request.Query["track"], out var track) || track < 0 || track > 5) track = 0;
                            var levels = filePath == null ? null : await Task.Run(() => Functions.GetOrCreateWaveform(filePath, track));
                            if (levels == null || levels.Length == 0) {
                                await Respond(context, "");
                                return;
                            }
                            // a lane is drawn up to its track's own loudest, as a microphone is quiet
                            // beside a game; only up to four times though, or silence would look like sound
                            double scale = track == 0 ? 1 : 255.0 / Math.Max((int)levels.Max(), 64);
                            var path = new StringBuilder("M0 255");
                            for (int i = 0; i < levels.Length; i++) path.Append($"V{255 - (int)(levels[i] * scale)}H{i + 1}");
                            await Respond(context, $"<svg width=\"100%\" height=\"100%\" viewBox=\"0 0 {levels.Length} 255\" preserveAspectRatio=\"none\" fill=\"currentColor\"><path d=\"{path}V255Z\" /></svg>");
                        });

                        // One audio track of a video on its own, which the editor plays in place of the
                        // video's sound while levels are changed. The first request waits on ffmpeg.
                        routes.MapGet("videos/audio", async context => {
                            var filePath = ResolveVideo(context.Request.Query["video"]);
                            string audioPath = null;
                            if (filePath != null && int.TryParse(context.Request.Query["track"], out var track) && track >= 0 && track <= 5) {
                                audioPath = await Task.Run(() => Functions.GetOrCreateAudioTrack(filePath, track));
                            }
                            if (audioPath == null) {
                                context.Response.StatusCode = StatusCodes.Status404NotFound;
                                return;
                            }
                            // seeking asks for a part of the file: "bytes=first-" or "bytes=first-last"
                            await using var audio = new FileStream(audioPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                            long first = 0, last = audio.Length - 1;
                            var range = context.Request.Headers["Range"].ToString();
                            if (range.StartsWith("bytes=") && range[6..].Split('-') is [var from, var to] && long.TryParse(from, out var asked) && asked <= last) {
                                first = asked;
                                if (long.TryParse(to, out var end) && end >= first && end < last) last = end;
                                context.Response.StatusCode = StatusCodes.Status206PartialContent;
                                context.Response.Headers["Content-Range"] = $"bytes {first}-{last}/{audio.Length}";
                            }
                            context.Response.ContentType = "audio/mp4";
                            context.Response.Headers["Accept-Ranges"] = "bytes";
                            context.Response.ContentLength = last - first + 1;
                            audio.Position = first;
                            var buffer = new byte[81920];
                            try {
                                for (long left = last - first + 1; left > 0;) {
                                    int read = await audio.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), context.RequestAborted);
                                    if (read == 0) break;
                                    await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted);
                                    left -= read;
                                }
                            }
                            catch (OperationCanceledException) {
                                // the player went on to another part of the file
                            }
                        });

                        routes.MapPost("videos/bookmarks", async context => {
                            var form = await context.Request.ReadFormAsync();
                            var filePath = ResolveVideo(form["video"]);
                            if (filePath != null && double.TryParse(form["time"], NumberStyles.Float, CultureInfo.InvariantCulture, out var time) && time >= 0) {
                                Functions.UpdateMetadata(filePath, metadata => {
                                    metadata.bookmarks.Add(new Bookmark { type = Bookmark.BookmarkType.Manual, time = time });
                                });
                            }
                            await RenderPlayer(context, form["video"]);
                        });

                        // A bookmark dragged to another time. The player has it there already, and
                        // a new render would only take it out of the hand that still holds it.
                        routes.MapPut("videos/bookmarks", async context => {
                            var form = await context.Request.ReadFormAsync();
                            var filePath = ResolveVideo(form["video"]);
                            if (filePath != null && int.TryParse(form["index"], out var index)
                                && double.TryParse(form["time"], NumberStyles.Float, CultureInfo.InvariantCulture, out var time) && time >= 0) {
                                Functions.UpdateMetadata(filePath, metadata => {
                                    if (index >= 0 && index < metadata.bookmarks.Count) metadata.bookmarks[index].time = time;
                                });
                            }
                            await Respond(context);
                        });

                        routes.MapDelete("videos/bookmarks", async context => {
                            var filePath = ResolveVideo(context.Request.Query["video"]);
                            if (filePath != null && int.TryParse(context.Request.Query["index"], out var index)) {
                                Functions.UpdateMetadata(filePath, metadata => {
                                    if (index >= 0 && index < metadata.bookmarks.Count) metadata.bookmarks.RemoveAt(index);
                                });
                            }
                            await RenderPlayer(context, context.Request.Query["video"]);
                        });

                        // What the record keybind does, for where there is no keyboard to press it on
                        routes.MapPost("recording/start", async context => {
                            RecordingService.StartRecording(true);
                            await Respond(context);
                        });

                        // What the screenshot keybind does
                        routes.MapPost("screenshot", async context => {
                            // told apart by what asks without a page of RePlays's to see the result in
                            if (await ScreenshotService.Capture() == null) context.Response.StatusCode = StatusCodes.Status409Conflict;
                            await Respond(context);
                        });

                        // The frame the editor is showing, saved as a screenshot beside its video
                        routes.MapPost("videos/screenshot", async context => {
                            var form = await context.Request.ReadFormAsync();
                            var filePath = ResolveVideo(form["video"]);
                            if (filePath == null || !double.TryParse(form["time"], NumberStyles.Float, CultureInfo.InvariantCulture, out var time) || time < 0) {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                return;
                            }
                            if (await ScreenshotService.FromVideo(filePath, time) == null) DisplayModal("Failed to save screenshot", "Error", "warning");
                            await Respond(context);
                        });

                        routes.MapPost("recording/stop", async context => {
                            RecordingService.StopRecording(true);
                            await Respond(context);
                        });

                        // For what shows the recording from outside the interface, such as the Decky plugin
                        routes.MapGet("recording/status", async context => {
                            var recording = RecordingService.IsRecording;
                            context.Response.ContentType = "application/json";
                            await context.Response.WriteAsync(System.Text.Json.JsonSerializer.Serialize(new {
                                recording,
                                saving = recording && RecordingService.IsStopping,
                                game = recording ? RecordingService.GetCurrentSession().GameTitle : null,
                                seconds = recording ? RecordingService.GetTotalRecordingTimeInSeconds() : 0,
                            }));
                        });

                        // Confirmed from the modal that announces a downloaded update
                        routes.MapPost("restart", async context => {
                            await Respond(context);
                            Updater.Restart();
                        });

                        // Folders and files are opened by what they are rather than by path, so that
                        // these routes cannot be used to open anything else
                        routes.MapPost("show/{target}", async context => {
                            var settings = SettingsService.Settings;
                            switch (context.GetRouteValue("target") as string) {
                                case "videoSaveDir":
                                    Functions.ShowInFileManager(settings.storageSettings.videoSaveDir);
                                    break;
                                case "tempSaveDir":
                                    Functions.ShowInFileManager(settings.storageSettings.tempSaveDir);
                                    break;
                                case "localFolderDir":
                                    Functions.ShowInFileManager(settings.uploadSettings.localFolderSettings.dir);
                                    break;
                                case "logs":
                                    Functions.ShowInFileManager(Path.Join(Functions.GetCfgFolder(), "logs.txt"), true);
                                    break;
                                case "license":
#if DEBUG
                                    var license = Path.Join(Functions.GetSolutionPath(), "LICENSE");
#else
                                    var license = Path.Join(Functions.GetStartupPath(), "LICENSE");
#endif
                                    if (!File.Exists(license)) break;
#if WINDOWS
                                    Process.Start("notepad.exe", $"\"{license}\"");
#else
                                    Process.Start("xdg-open", license);
#endif
                                    break;
                            }
                            await Respond(context);
                        });

                        // Save user settings
                        routes.MapPut("settings", async context => {
                            context.Request.EnableBuffering(); // Important for potentially reading the body multiple times

                            string requestBody = "";
                            using (var reader = new StreamReader(context.Request.Body, Encoding.UTF8)) {
                                requestBody = await reader.ReadToEndAsync();
                            }
                            // passwords are part of the upload settings, so they are kept out of the log
                            Logger.WriteLine(requestBody.Contains("password") ? "{Settings with a password are not logged}" : requestBody);
                            var lanAccess = SettingsService.Settings.generalSettings.lanAccess;
                            try {
                                SettingsService.SaveSetting(requestBody);
                            }
                            catch (JsonException ex) {
                                // an out of range or non numeric field should not take down the request pipeline
                                Logger.WriteLine($"Could not save setting: {ex.Message}");
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync("Invalid setting");
                                return;
                            }

                            if (lanAccess != SettingsService.Settings.generalSettings.lanAccess) {
                                // decided here already, as the tab rendered below shows the address
                                OnDefaultPort = !lanAccess && IsPortFree(80);
                                // the server has to listen somewhere else, which it can only do
                                // once this response is out
                                context.Response.OnCompleted(() => {
                                    _ = Task.Run(Restart);
                                    return Task.CompletedTask;
                                });
                                await Respond(context, RenderPreferences() + RenderSettingsTab("general"));
                                return;
                            }

                            // the theme and language are applied to the document itself, so they are
                            // handed back whenever they may have changed
                            await Respond(context, requestBody.Contains("generalSettings") ? RenderPreferences() : "Ok");
                        });

                        // Renders a settings tab as an out-of-band swap. Settings that change which
                        // controls are visible (or what their options are) respond with this so the
                        // markup never drifts from the model.
                        static Task RenderSettingsPage(HttpContext context, string page) {
                            return Respond(context, RenderSettingsTab(page));
                        }

                        routes.MapGet("settings/{page}", context => {
                            // the upload tab shows one destination at a time, picked through this route
                            var destination = context.Request.Query["destination"].ToString();
                            if (UploadModal.destinations.Contains(destination)) RazorTemplates.SettingsPages.UploadPage.destination = destination;
                            return RenderSettingsPage(context, context.GetRouteValue("page") as string);
                        });

                        // Video quality presets set several fields at once
                        routes.MapPut("settings/capture/preset", async context => {
                            var captureSettings = SettingsService.Settings.captureSettings;
                            var preset = (await ReadJsonBody(context))["preset"]?.ToString();
                            switch (preset) {
                                case "low":
                                    (captureSettings.resolution, captureSettings.frameRate, captureSettings.bitRate) = (480, 15, 5);
                                    break;
                                case "medium":
                                    (captureSettings.resolution, captureSettings.frameRate, captureSettings.bitRate) = (720, 30, 25);
                                    break;
                                case "high":
                                    (captureSettings.resolution, captureSettings.frameRate, captureSettings.bitRate) = (1080, 60, 35);
                                    break;
                                case "ultra":
                                    captureSettings.resolution = captureSettings.maxScreenResolution >= 1440 ? 1440 : 1080;
                                    (captureSettings.frameRate, captureSettings.bitRate) = (60, 50);
                                    break;
                                default:
                                    Logger.WriteLine($"Ignoring unknown video quality preset '{preset}'");
                                    await RenderSettingsPage(context, "capture");
                                    return;
                            }
                            SettingsService.SaveSettings();
                            await RenderSettingsPage(context, "capture");
                        });

                        // FileFormat is immutable, so it is picked out of the cache rather than merged field by field
                        routes.MapPut("settings/capture/fileformat", async context => {
                            var captureSettings = SettingsService.Settings.captureSettings;
                            var format = (await ReadJsonBody(context))["format"]?.ToString();
                            var fileFormat = captureSettings.fileFormatsCache.Find(f => f.format == format);
                            if (fileFormat == null) {
                                Logger.WriteLine($"Ignoring unknown file format '{format}'");
                            }
                            else {
                                captureSettings.fileFormat = fileFormat;
                                SettingsService.SaveSettings();
                            }
                            await RenderSettingsPage(context, "capture");
                        });

                        // Audio devices are a list, which the settings json merge cannot patch in place,
                        // so each mutation gets its own route
                        // With an exe they are those of a custom game, shown on the detection tab
                        static (CaptureProfile profile, string page) GetAudioProfile(HttpContext context) {
                            var exe = context.Request.Query["exe"].ToString();
                            if (exe == "") return (SettingsService.Settings.captureSettings, "capture");
                            var game = SettingsService.Settings.detectionSettings.whitelist.Find(g => g.gameExe == exe);
                            return (game.capture, "detection");
                        }

                        static async Task UnknownAudioProfile(HttpContext context) {
                            context.Response.StatusCode = StatusCodes.Status404NotFound;
                            await context.Response.WriteAsync("Unknown program");
                        }

                        routes.MapPost("settings/capture/audiodevice", async context => {
                            var captureSettings = SettingsService.Settings.captureSettings;
                            var (profile, page) = GetAudioProfile(context);
                            if (profile == null) { await UnknownAudioProfile(context); return; }
                            // encoded as "input:<deviceId>" or "output:<deviceId>" by the dropdown
                            var device = (await ReadJsonBody(context))["device"]?.ToString() ?? "";
                            var isInput = device.StartsWith("input:");
                            var deviceId = device[(device.IndexOf(':') + 1)..];
                            var cache = isInput ? captureSettings.inputDevicesCache : captureSettings.outputDevicesCache;
                            var devices = isInput ? profile.inputDevices : profile.outputDevices;
                            var cached = cache.Find(d => d.deviceId == deviceId);

                            if (cached == null || devices.Exists(d => d.deviceId == deviceId)) {
                                Logger.WriteLine($"Ignoring add of unknown or duplicate audio device '{device}'");
                            }
                            else {
                                devices.Add(new AudioDevice(cached.deviceId, cached.deviceLabel, isInput));
                                SettingsService.SaveSettings();
                            }
                            await RenderSettingsPage(context, page);
                        });

                        routes.MapDelete("settings/capture/audiodevice", async context => {
                            var (profile, page) = GetAudioProfile(context);
                            if (profile == null) { await UnknownAudioProfile(context); return; }
                            var deviceId = context.Request.Query["deviceId"].ToString();
                            var devices = context.Request.Query["isInput"].ToString() == "true" ? profile.inputDevices : profile.outputDevices;
                            if (devices.RemoveAll(d => d.deviceId == deviceId) > 0) {
                                SettingsService.SaveSettings();
                            }
                            await RenderSettingsPage(context, page);
                        });

                        // Volume/denoiser do not change the shape of the page, so they respond with nothing
                        // to avoid yanking the slider out from under the user mid-drag
                        routes.MapPut("settings/capture/audiodevice", async context => {
                            var (profile, _) = GetAudioProfile(context);
                            if (profile == null) { await UnknownAudioProfile(context); return; }
                            var deviceId = context.Request.Query["deviceId"].ToString();
                            var devices = context.Request.Query["isInput"].ToString() == "true" ? profile.inputDevices : profile.outputDevices;
                            var device = devices.Find(d => d.deviceId == deviceId);
                            var body = await ReadJsonBody(context);

                            if (device == null) {
                                context.Response.StatusCode = StatusCodes.Status404NotFound;
                                await context.Response.WriteAsync("Unknown audio device");
                                return;
                            }
                            if (int.TryParse(body["volume"]?.ToString(), out var volume)) {
                                device.deviceVolume = Math.Clamp(volume, 0, 200);
                            }
                            if (bool.TryParse(body["denoiser"]?.ToString(), out var denoiser)) {
                                device.denoiser = denoiser;
                            }
                            SettingsService.SaveSettings();

                            context.Response.StatusCode = StatusCodes.Status200OK;
                            await context.Response.WriteAsync("Ok");
                        });

                        // The download reports its progress through a toast, and pushes the settings
                        // back out once the SDK is in place
                        routes.MapPost("settings/capture/nvidiasdk", async context => {
                            Functions.DownloadNvidiaAudioSDK();
                            await Respond(context);
                        });

                        // Checking for updates is an action rather than a setting, so it gets its own
                        // route. It responds with nothing: the check runs in the background and pushes a
                        // freshly rendered settings page over the websocket once the versions are known.
                        routes.MapPost("settings/general/update", async context => {
                            var force = context.Request.Query["force"].ToString() == "true";
#pragma warning disable CS0612 // Updater.CheckForUpdates is obsolete along with the rest of the Squirrel path
                            Updater.CheckForUpdates(force);
#pragma warning restore CS0612
                            context.Response.StatusCode = StatusCodes.Status200OK;
                            await context.Response.WriteAsync("Ok");
                        });

                        // The changelog of this build in a modal (see ChangelogModal), which an update
                        // brings up by itself with what is new
                        routes.MapGet("changelog", async context => {
                            await Respond(context, RenderChangelog(Changelog.All()));
                        });

                        // Sent by that modal as it closes
                        routes.MapPost("changelog/seen", async context => {
                            Changelog.MarkSeen();
                            await Respond(context);
                        });

                        // Re-encoding enables the rest of the tab, the encoder decides which codecs are
                        // on offer, and "original" fps and "auto" bitrate are the absence of a value,
                        // none of which a field by field merge can express
                        routes.MapPut("settings/editor", async context => {
                            var clipSettings = SettingsService.Settings.clipSettings;
                            var body = await ReadJsonBody(context);

                            if (bool.TryParse(body["reEncode"]?.ToString(), out var reEncode)) clipSettings.reEncode = reEncode;
                            if (body["renderHardware"]?.ToString() is "CPU" or "GPU") {
                                clipSettings.renderHardware = body["renderHardware"].ToString();
                                clipSettings.renderCodec = Functions.GetClipCodecs(clipSettings.renderHardware)[0].value;
                            }
                            if (body.ContainsKey("renderCustomFps")) {
                                clipSettings.renderCustomFps = uint.TryParse(body["renderCustomFps"]?.ToString(), out var fps) && fps > 0 ? fps : null;
                            }
                            if (body.ContainsKey("renderBitrate")) {
                                clipSettings.renderBitrate = uint.TryParse(body["renderBitrate"]?.ToString(), out var bitrate) && bitrate > 0 ? Math.Min(bitrate, 200) : null;
                            }
                            SettingsService.SaveSettings();
                            await RenderSettingsPage(context, "editor");
                        });

                        // Same shape as the capture tab: the whitelist/blacklist markup follows the
                        // model, so every mutation answers with a re-render of the whole tab.
                        // Adding a program means prompting for an executable, so there is nothing to
                        // send in the body beyond which list it lands in
                        routes.MapPost("settings/detection/program", async context => {
                            var detectionSettings = SettingsService.Settings.detectionSettings;
                            var list = context.Request.Query["list"].ToString();
                            if (list != "whitelist" && list != "blacklist") {
                                Logger.WriteLine($"Ignoring add to unknown detection list '{list}'");
                                await RenderSettingsPage(context, "detection");
                                return;
                            }

                            var exe = Functions.PickExecutable();
                            if (exe == null) {
                                // cancelled dialog: leave the tab exactly as it was
                                context.Response.StatusCode = StatusCodes.Status200OK;
                                await context.Response.WriteAsync("Ok");
                                return;
                            }
                            exe = exe.ToLower();

                            if (list == "whitelist") {
                                if (!detectionSettings.whitelist.Exists(g => g.gameExe == exe)) {
                                    detectionSettings.whitelist.Add(new CustomGame(exe, Path.GetFileName(exe)));
                                    Logger.WriteLine($"Added {exe} to custom games");
                                    SettingsService.SaveSettings();
                                }
                            }
                            else if (!detectionSettings.blacklist.Contains(exe)) {
                                detectionSettings.blacklist.Add(exe);
                                Logger.WriteLine($"Added {exe} to blacklist");
                                SettingsService.SaveSettings();
                            }
                            await RenderSettingsPage(context, "detection");
                        });

                        routes.MapDelete("settings/detection/program", async context => {
                            var detectionSettings = SettingsService.Settings.detectionSettings;
                            var list = context.Request.Query["list"].ToString();
                            var exe = context.Request.Query["exe"].ToString();
                            var removed = list switch {
                                "whitelist" => detectionSettings.whitelist.RemoveAll(g => g.gameExe == exe) > 0,
                                "blacklist" => detectionSettings.blacklist.Remove(exe),
                                _ => false
                            };
                            if (removed) {
                                Logger.WriteLine($"Removed {exe} from {list}");
                                SettingsService.SaveSettings();
                            }
                            await RenderSettingsPage(context, "detection");
                        });

                        // Renaming and typed numbers do not change the shape of the page, so they respond
                        // with nothing rather than swapping the field the user is still typing in
                        routes.MapPut("settings/detection/program", async context => {
                            var detectionSettings = SettingsService.Settings.detectionSettings;
                            var exe = context.Request.Query["exe"].ToString();
                            var index = detectionSettings.whitelist.FindIndex(g => g.gameExe == exe);
                            var body = await ReadJsonBody(context);
                            var gameName = body["gameName"]?.ToString();

                            if (index < 0) {
                                context.Response.StatusCode = StatusCodes.Status404NotFound;
                                await context.Response.WriteAsync("Unknown program");
                                return;
                            }
                            // CustomGame is a struct, so it has to be written back into the list
                            var game = detectionSettings.whitelist[index];
                            if (!string.IsNullOrWhiteSpace(gameName)) game.gameName = gameName;

                            // The game's own capture settings arrive as on the capture tab, a field at a
                            // time under "capture", so one added to CaptureProfile needs nothing here.
                            // The audio devices are lists, which have their own routes
                            bool rerender = false;
                            if (bool.TryParse(body["customCapture"]?.ToString(), out var customCapture)) {
                                game.capture ??= GameCaptureSettings.CopyOf(SettingsService.Settings.captureSettings);
                                game.capture.enabled = customCapture;
                                rerender = true;
                            }
                            if (game.capture != null && body["capture"] is JsonObject patch) {
                                var merged = JsonSerializer.SerializeToNode(game.capture).AsObject();
                                foreach (var field in patch) {
                                    if (!merged.ContainsKey(field.Key) || merged[field.Key] is JsonArray || field.Key == "enabled") continue;
                                    // with several games on the page a toggle arrives as the text "true"
                                    bool isFlag = merged[field.Key]?.GetValueKind() is JsonValueKind.True or JsonValueKind.False;
                                    merged[field.Key] = isFlag && bool.TryParse(field.Value?.ToString(), out var flag)
                                        ? flag : field.Value?.DeepClone();
                                    // what decides which controls are shown
                                    if (field.Key == "captureGameAudio") rerender = true;
                                }
                                try {
                                    game.capture = merged.Deserialize<GameCaptureSettings>(SettingsService.jsonOptions);
                                }
                                catch (JsonException ex) {
                                    Logger.WriteLine($"Could not save a game's capture setting: {ex.Message}");
                                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                    await context.Response.WriteAsync("Invalid setting");
                                    return;
                                }
                            }

                            detectionSettings.whitelist[index] = game;
                            SettingsService.SaveSettings();

                            if (rerender) {
                                await RenderSettingsPage(context, "detection");
                                return;
                            }

                            context.Response.StatusCode = StatusCodes.Status200OK;
                            await context.Response.WriteAsync("Ok");
                        });

                        // A keybind is captured by the global key hook rather than by the page (which
                        // would miss mouse buttons and the keys a webview keeps for itself), so the
                        // interface only says which action is listening. Once the keys are released
                        // the hook saves them and pushes the tab back out.
                        routes.MapPut("settings/keybinds", async context => {
                            var keybindSettings = SettingsService.Settings.keybindSettings;
                            var id = context.Request.Query["id"].ToString();
                            var body = await ReadJsonBody(context);

                            if (!keybindSettings.TryGetValue(id, out var keybind)) {
                                context.Response.StatusCode = StatusCodes.Status404NotFound;
                                await context.Response.WriteAsync("Unknown keybind");
                                return;
                            }
                            if (bool.TryParse(body["enabled"]?.ToString(), out var enabled)) {
                                // CustomKeybind is a struct, so it has to be written back into the dictionary
                                keybind.disabled = !enabled;
                                keybindSettings[id] = keybind;
                                SettingsService.SaveSettings();
                            }
                            if (bool.TryParse(body["editing"]?.ToString(), out var editing) && editing) {
                                // the button that was clicked shows that it is listening
                                KeybindService.EditId = id;
                                await RenderSettingsPage(context, "keybinds");
                                return;
                            }
                            // Leaving the button stops the listening. Nothing is swapped for that
                            // (nor for the toggle): the click that took focus away is still in
                            // flight, and replacing its target would swallow it.
                            if (!editing && KeybindService.EditId == id) KeybindService.EditId = null;
                            await Respond(context);
                        });

                        // An empty (or senseless) limit means no limit, which is stored as -1
                        routes.MapPut("settings/storage", async context => {
                            var storageSettings = SettingsService.Settings.storageSettings;
                            var body = await ReadJsonBody(context);

                            static int ParseLimit(JsonNode value) => int.TryParse(value?.ToString(), out var limit) && limit > 0 ? limit : -1;
                            if (body.ContainsKey("manageSpaceLimit")) storageSettings.manageSpaceLimit = ParseLimit(body["manageSpaceLimit"]);
                            if (body.ContainsKey("manageTimeLimit")) storageSettings.manageTimeLimit = ParseLimit(body["manageTimeLimit"]);
                            SettingsService.SaveSettings();
                            await RenderSettingsPage(context, "storage");
                        });

                        // Changing a folder means prompting for one, so there is nothing to send in
                        // the body beyond which folder it is
                        routes.MapPost("settings/folder", async context => {
                            var settings = SettingsService.Settings;
                            var type = context.Request.Query["type"].ToString();
                            if (type is not ("videoSaveDir" or "tempSaveDir" or "localFolderDir")) {
                                context.Response.StatusCode = StatusCodes.Status404NotFound;
                                await context.Response.WriteAsync("Unknown folder");
                                return;
                            }

                            var folder = Functions.PickFolder();
                            if (folder == null) {
                                // cancelled dialog: leave the tab exactly as it was
                                await Respond(context);
                                return;
                            }
                            if (type == "videoSaveDir") settings.storageSettings.videoSaveDir = folder;
                            else if (type == "tempSaveDir") settings.storageSettings.tempSaveDir = folder;
                            else settings.uploadSettings.localFolderSettings.dir = folder;
                            SettingsService.SaveSettings();

                            if (type == "videoSaveDir") UpdateVideos();
                            await RenderSettingsPage(context, type == "localFolderDir" ? "upload" : "storage");
                        });

                        // The custom uploader's headers and url parameters are arrays, which the
                        // settings json merge cannot patch in place, so each mutation gets its own route
                        static KeyValuePair<string, string>[] GetCustomUploaderList(HttpContext context) {
                            var customUploaderSettings = SettingsService.Settings.uploadSettings.customUploaderSettings;
                            return context.Request.Query["list"].ToString() switch {
                                "headers" => customUploaderSettings.headers,
                                "urlparams" => customUploaderSettings.urlparams,
                                _ => null
                            };
                        }

                        static void SetCustomUploaderList(HttpContext context, IEnumerable<KeyValuePair<string, string>> items) {
                            var customUploaderSettings = SettingsService.Settings.uploadSettings.customUploaderSettings;
                            if (context.Request.Query["list"].ToString() == "headers") customUploaderSettings.headers = [.. items];
                            else customUploaderSettings.urlparams = [.. items];
                            SettingsService.SaveSettings();
                        }

                        routes.MapPost("settings/upload/custom", async context => {
                            var items = GetCustomUploaderList(context);
                            if (items != null) SetCustomUploaderList(context, items.Append(new("", "")));
                            await RenderSettingsPage(context, "upload");
                        });

                        routes.MapDelete("settings/upload/custom", async context => {
                            var items = GetCustomUploaderList(context);
                            if (items != null && int.TryParse(context.Request.Query["index"], out var index)) {
                                SetCustomUploaderList(context, items.Where((_, i) => i != index));
                            }
                            await RenderSettingsPage(context, "upload");
                        });

                        // Editing a row does not change the shape of the page, so it responds with
                        // nothing rather than swapping the field the user is still typing in
                        routes.MapPut("settings/upload/custom", async context => {
                            var items = GetCustomUploaderList(context);
                            var body = await ReadJsonBody(context);

                            if (items == null || !int.TryParse(context.Request.Query["index"], out var index) || index < 0 || index >= items.Length) {
                                context.Response.StatusCode = StatusCodes.Status404NotFound;
                                await context.Response.WriteAsync("Unknown entry");
                                return;
                            }
                            items[index] = new(body["key"]?.ToString() ?? items[index].Key, body["value"]?.ToString() ?? items[index].Value);
                            SetCustomUploaderList(context, items);
                            await Respond(context);
                        });

#if !WINDOWS
                        // Decky Loader downloads the helper plugin from here, see DeckyService
                        routes.MapGet("decky/" + DeckyService.PluginName + ".zip", async context => {
                            if (!File.Exists(DeckyService.PluginZip)) {
                                context.Response.StatusCode = StatusCodes.Status404NotFound;
                                return;
                            }
                            context.Response.ContentType = "application/zip";
                            await context.Response.SendFileAsync(DeckyService.PluginZip);
                        });

                        routes.MapPost("settings/general/decky", async context => {
                            await DeckyService.Offer(true);
                            await RenderSettingsPage(context, "general");
                        });
#endif

                        // Anything not matched above (static files are served earlier in the
                        // pipeline) does not exist
                        routes.MapGet("{*path}", async context => {
                            if (context.Response.HasStarted) return;
                            context.Response.StatusCode = StatusCodes.Status404NotFound;
                            await context.Response.WriteAsync($"404 - Resource '{context.GetRouteValue("path")}' Not Found.");
                        });
                    });
                })
                .Build();
            server.RunAsync();
            isRunning = true;
            if (lanAccess) MdnsResponder.Start();
            Logger.WriteLine("Local web server started with WebRoot dir: " + webRootDir);
        }

        public static void Stop() {
            MdnsResponder.Stop();
            server?.StopAsync();
            isRunning = false;
        }

        static async Task Restart() {
            // open websockets would hold the shutdown until it times out, and so would the ones the
            // interface reconnects with right away, so those are turned down until the new server is up
            isRestarting = true;
            restarting.Cancel();
            restarting = new();
            MdnsResponder.Stop();
            try {
                await server.StopAsync();
                server.Dispose();
            }
            catch (Exception e) {
                Logger.WriteLine($"Failed to stop local web server: {e.Message}");
            }
            isRunning = false;
            isRestarting = false;
            Start();
        }

        public static List<WebSocket> GetActiveSockets() {
            lock (activeSockets) return [.. activeSockets];
        }

        private static async Task HandleWebSocket(HttpContext context, WebSocket webSocket) {
            var buffer = new byte[1024 * 4];
            // drops the connection itself, which aborting the websocket alone leaves open
            using var aborting = restarting.Token.Register(context.Abort);

            try {
                while (webSocket.State == WebSocketState.Open) {
                    var result = await webSocket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);

                    if (result.MessageType == WebSocketMessageType.Text) {
                        var receivedMessage = Encoding.UTF8.GetString(buffer, 0, result.Count);
                        Logger.WriteLine($"Websocket message received: {receivedMessage}");
                    }
                    else if (result.MessageType == WebSocketMessageType.Close) {
                        await webSocket.CloseAsync(result.CloseStatus.Value, result.CloseStatusDescription, CancellationToken.None);
                    }
                }
            }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException) {
                // the interface went away without saying goodbye (i.e. its webview was disposed),
                // or the server is restarting
            }
            finally {
                lock (activeSockets) activeSockets.Remove(webSocket);
            }
        }
    }
}
