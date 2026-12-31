#if !WINDOWS
using RePlays.Services;
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace RePlays.Recorders {
    /// <summary>
    /// Records with Steam's own game recorder, through what the Decky plugin puts in Steam's
    /// interface for it (decky/src/steamRecorder.ts). Steam records only the games it runs, so
    /// this takes a session when it can and libobs records the rest, see RecordingService.
    /// </summary>
    public class SteamRecorder : BaseRecorder {
        public static readonly SteamRecorder Instance = new();

        class Reply {
            public bool ok { get; set; }
            public string error { get; set; }
            public string clipId { get; set; }
            public string folder { get; set; }
            public double durationMs { get; set; }
            public double progress { get; set; }
            public bool done { get; set; }
        }

        string gameId;

        /// <summary>Game Mode with Decky Loader, where the plugin can reach Steam's recorder.</summary>
        public static bool Offered => LinuxService.IsGamescope && DeckyService.Status != "absent";

        public static bool CanRecord(RecordingService.Session session) {
            if (SettingsService.Settings.captureSettings.recorder != "steam" || !Offered) return false;
            // a shortcut to a non-Steam game has an id of another kind, with the top bit set
            return session.SteamAppId is > 0 and < 0x80000000;
        }

        static string Json(object value) => JsonSerializer.Serialize(value);

        static async Task<Reply> Call(string call) {
            string code = $$"""
                (async () => JSON.stringify(typeof RePlaysSteam === 'undefined'
                    ? { ok: false, done: true, error: 'the Decky plugin is missing or outdated' }
                    : await RePlaysSteam.{{call}}))()
                """;
            var text = await DeckyService.Execute(code);
            if (text == null) return new Reply { done = true, error = "Decky did not answer" };
            return JsonSerializer.Deserialize<Reply>(text);
        }

        public override void Start() {
        }

        public override async Task<bool> StartRecording() {
            var session = RecordingService.GetCurrentSession();
            gameId = session.SteamAppId.ToString();
            // Steam's own settings are set to RePlays's for the recording, and put back after it
            var capture = DetectionSettings.CaptureFor(session.Exe);
            var quality = new { height = capture.resolution, fps = capture.frameRate, mbps = capture.bitRate };
            var reply = await Call($"start({Json(gameId)}, {Json(quality)})");
            if (!reply.ok) {
                Logger.WriteLine($"Steam did not start recording app {gameId}: {reply.error}");
                return false;
            }
            // the one format Steam writes
            session.VideoSavePath = Path.ChangeExtension(session.VideoSavePath, "mp4");
            Logger.WriteLine($"Steam started recording [{gameId}] [{session.GameTitle}]");
            IntegrationService.Start(session.GameTitle);
            return true;
        }

        /// <summary>Like the other recorders, answers whether it went wrong.</summary>
        public override async Task<bool> StopRecording() {
            var session = RecordingService.GetCurrentSession();
            var stopped = await Call($"stop({Json(gameId)})");
            if (!stopped.ok && !stopped.done) stopped = await AwaitClip(stopped.folder);
            if (!stopped.ok) {
                Logger.WriteLine($"Steam did not stop recording app {gameId}: {stopped.error}");
                return true;
            }

            // Steam keeps a recording as a clip of its own, in pieces. Putting those together
            // here takes a moment; Steam does it on request too, at about half the speed of the
            // recording, for where its folder cannot be read
            string clip = Json(stopped.clipId);
            string path = session.VideoSavePath;
            bool saved = await Remux(FindClip(stopped.clipId, stopped.folder), path);
            if (!saved) {
                Logger.WriteLine($"Could not read {stopped.clipId} (in {stopped.folder}?), asking Steam to write it");
                var export = await Call($"exportClip({clip}, {Json(path)})");
                var deadline = DateTime.Now.AddHours(2);
                // this takes minutes, so it is shown in place of the recording
                WebInterface.DestroyToast("Recording");
                while (export.ok && !export.done && DateTime.Now < deadline) {
                    WebInterface.DisplayToast("Saving", session.GameTitle, "Saving", "none", (long)(export.progress * 100), 100);
                    await Task.Delay(500);
                    export = await Call($"exportState({clip})");
                }
                WebInterface.DestroyToast("Saving");
                saved = export.ok && export.done && File.Exists(path);
                if (!saved) Logger.WriteLine($"Steam did not write {stopped.clipId} to {path}: {export.error}");
            }
            // Steam's copy goes once RePlays has its own, and stays when it does not
            await Call($"finish({clip}, {Json(saved)})");
            if (!saved) return true;

            RecordingService.lastVideoDuration = stopped.durationMs / 1000;
            Logger.WriteLine($"Steam's recording of [{gameId}] [{session.GameTitle}] saved to {path}");
            return false;
        }

        /// <summary>
        /// A game that quit ended its recording itself, and Steam announces the clip only once it
        /// has put it together, which takes longer the longer the recording. So it is waited for
        /// for as long as Steam is seen making it, and briefly when there is no sign of one.
        /// </summary>
        async Task<Reply> AwaitClip(string clips) {
            var asked = DateTime.UtcNow;
            bool seen = false;
            WebInterface.DestroyToast("Recording");
            WebInterface.DisplayToast("Saving", RecordingService.GetCurrentSession().GameTitle, "Saving");
            while (true) {
                await Task.Delay(500);
                if (!seen && (seen = ClipStarted(clips, asked.AddMinutes(-2)))) Logger.WriteLine($"Steam is making the clip of app {gameId}, waiting for it");
                bool giveUp = DateTime.UtcNow - asked > (seen ? TimeSpan.FromHours(2) : TimeSpan.FromMinutes(2));
                var reply = await Call($"clip({Json(gameId)}, {Json(giveUp)})");
                if (!reply.ok && !reply.done) continue;
                WebInterface.DestroyToast("Saving");
                return reply;
            }
        }

        /// <summary>Whether Steam has begun a clip of the game since then.</summary>
        bool ClipStarted(string clips, DateTime since) {
            try {
                List<string> folders = [];
                if (clips != null) folders.Add(clips);
                foreach (var root in LinuxService.GetSteamRoots()) {
                    var userdata = Path.Join(root, "userdata");
                    if (!Directory.Exists(userdata)) continue;
                    foreach (var user in Directory.GetDirectories(userdata)) folders.Add(Path.Join(user, "gamerecordings", "clips"));
                }
                foreach (var folder in folders) {
                    if (!Directory.Exists(folder)) continue;
                    foreach (var clip in Directory.GetDirectories(folder, $"clip_{gameId}_*")) {
                        if (Directory.GetLastWriteTimeUtc(clip) >= since) return true;
                    }
                }
            }
            catch (Exception e) {
                Logger.WriteLine($"Could not look for a clip of app {gameId}: {e.Message}");
            }
            return false;
        }

        /// <summary>
        /// Where Steam keeps a clip: the folder its settings name, though a folder changed there
        /// is used only once Steam has restarted, or its usual one.
        /// </summary>
        static string FindClip(string clipId, string folder) {
            try {
                if (folder != null && Directory.Exists(folder)) return folder;
                foreach (var root in LinuxService.GetSteamRoots()) {
                    var userdata = Path.Join(root, "userdata");
                    if (!Directory.Exists(userdata)) continue;
                    foreach (var user in Directory.GetDirectories(userdata)) {
                        var clip = Path.Join(user, "gamerecordings", "clips", clipId);
                        if (Directory.Exists(clip)) return clip;
                    }
                }
            }
            catch (Exception e) {
                Logger.WriteLine($"Could not look for {clipId}: {e.Message}");
            }
            return null;
        }

        /// <summary>
        /// Writes a clip as a video, without encoding it again. Steam starts a new piece whenever
        /// the picture changes size, as when a game of another shape than the screen takes it, and
        /// its own export encodes them all again to fit one size, at a few times the speed of the
        /// recording. Here they are only put one after the other: the picture then changes size
        /// partway through the video, which the interface's player follows.
        /// </summary>
        static async Task<bool> Remux(string folder, string path) {
            string list = null;
            try {
                if (folder == null || !Directory.Exists(Path.Join(folder, "video"))) return false;
                var pieces = Directory.GetFiles(Path.Join(folder, "video"), "session.mpd", SearchOption.AllDirectories);
                if (pieces.Length == 0) return false;
                // their folders are named after when they began
                Array.Sort(pieces, StringComparer.Ordinal);
                var ffmpeg = new ProcessStartInfo {
                    FileName = Path.Join(Functions.GetFFmpegFolder(), "ffmpeg"),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                string[] input = ["-i", pieces[0]];
                if (pieces.Length > 1) {
                    Logger.WriteLine($"Joining the clip's {pieces.Length} pieces");
                    list = Path.Join(Path.GetTempPath(), $"replays-{Guid.NewGuid():N}.ffconcat");
                    File.WriteAllLines(list, pieces.Select(piece => $"file '{piece.Replace("'", "'\\''")}'").Prepend("ffconcat version 1.0"));
                    input = ["-f", "concat", "-safe", "0", "-i", list];
                }
                foreach (var argument in (string[])["-v", "error", "-y", .. input, "-c", "copy", path]) ffmpeg.ArgumentList.Add(argument);
                using var process = ChildProcesses.Start(ffmpeg);
                await process.WaitForExitAsync();
                return process.ExitCode == 0 && File.Exists(path) && new FileInfo(path).Length > 0;
            }
            catch (Exception e) {
                Logger.WriteLine($"Could not put the clip together: {e.Message}");
                return false;
            }
            finally {
                if (list != null) File.Delete(list);
            }
        }

        public override void LostFocus() {
        }

        public override void GainedFocus() {
        }

        public override bool? TrySaveReplayBufferAndBookmarks() {
            return null;
        }
    }
}
#endif
