using RePlays.Recorders;
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using static RePlays.Utils.Functions;

namespace RePlays.Services {
    /// <summary>
    /// Saves pictures next to a game's videos, as "(time)-scr.png" with a small copy in .thumbs:
    /// of the game on screen, recorded or not, or of a moment in a video.
    /// </summary>
    public static class ScreenshotService {
        public const string Suffix = "-scr";
        public static readonly string[] Extensions = [".png", ".jpg", ".jpeg", ".webp"];

        static int capturing;

        /// <summary>
        /// Takes a picture of the game being recorded, or of the one on screen when none is.
        /// A key asks for the game to be in front: it is pressed in other programs too.
        /// Gives its path, or null.
        /// </summary>
        public static async Task<string> Capture(bool inFront = false) {
            // a held key, or both keybinds on the same key
            if (Interlocked.Exchange(ref capturing, 1) != 0) return null;
            try {
                bool recording = RecordingService.IsRecording && !RecordingService.IsStopping;
                var session = RecordingService.GetCurrentSession();
                double time = recording ? RecordingService.GetTotalRecordingTimeInSecondsWithDecimals() : 0;
                var game = recording ? (window: session.WindowHandle, title: session.GameTitle) : GameOnScreen(inFront);
                if (game == null) {
                    Logger.WriteLine("Cannot take a screenshot, no game is on screen");
                    return null;
                }
                var frame = recording ? await RecordingService.SessionRecorder.GrabFrame() : null;
                // nothing is recorded, or by Steam's recorder, which hands out no frames
                frame ??= await LibObsSnapshot.Capture(game.Value.window);
                if (frame == null) {
                    Logger.WriteLine("Cannot take a screenshot, there was no picture of the game to take");
                    return null;
                }
                var (pixels, width, height) = frame.Value;
                // now, with the frame taken: writing the picture takes a moment longer
                PlaySound(GetResourcesFolder() + "screenshot.wav");
                string path = NewPath(Path.Join(GetPlaysFolder(), MakeValidFolderNameSimple(game.Value.title)));
                string[] input = ["-f", "rawvideo", "-pix_fmt", "nv12", "-s", $"{width}x{height}", "-i", "-"];
                // a raw frame does not say what its colours are: the recorder's, see ResetVideo
                if (!await Encode(input, path, pixels, ":in_color_matrix=bt709:in_range=tv")) return null;

                if (recording) BookmarkService.AddTimed(new Bookmark { type = Bookmark.BookmarkType.Event, time = time, title = "Screenshot" });
                Saved(path);
                return path;
            }
            catch (Exception e) {
                Logger.WriteLine($"Failed to take a screenshot: {e}");
                return null;
            }
            finally {
                capturing = 0;
            }
        }

        // The game in front, when it is one: the one detection has ready to record, or one it
        // knows. Unless it has to be in front, the one that is ready will do wherever it is.
        static (nint window, string title)? GameOnScreen(bool inFront) {
            var session = RecordingService.GetCurrentSession();
#if WINDOWS
            if (WindowService.GetForegroundWindow(out int pid, out nint window) && window != 0) {
                if (window == session.WindowHandle || (pid != 0 && pid == session.Pid)) return (window, session.GameTitle);
                WindowService.GetExecutablePathFromProcessId(pid, out string exe);
                if (!string.IsNullOrEmpty(exe) && !DetectionService.IsMatchedNonGame(exe)) {
                    var known = DetectionService.IsMatchedGame(exe);
                    if (known.isGame) return (window, known.gameTitle == "Game Unknown" ? Path.GetFileNameWithoutExtension(exe) : known.gameTitle);
                }
            }
            // a window that has gone belongs to no process
            bool open = session.WindowHandle != 0 && WindowService.GetWindowThreadProcessId(session.WindowHandle, out _) != 0;
#else
            var window = LinuxService.GetActive();
            if (window != null) {
                if (window.Handle == session.WindowHandle) return (window.Handle, session.GameTitle);
                if (window.SteamAppId != 0) {
                    string title = LinuxService.GetSteamAppName(window.SteamAppId);
                    return (window.Handle, string.IsNullOrWhiteSpace(title) ? window.Title.Trim() : title);
                }
            }
            bool open = session.Exe != DetectionService.DesktopSession && LinuxService.Get(session.WindowHandle) != null;
#endif
            return !inFront && open ? (session.WindowHandle, session.GameTitle) : null;
        }

        /// <summary>Saves the frame of a video at a time in it, next to the video.</summary>
        public static async Task<string> FromVideo(string videoPath, double time) {
            try {
                string path = NewPath(Path.GetDirectoryName(videoPath));
                string[] input = ["-ss", time.ToString("0.###", CultureInfo.InvariantCulture), "-i", videoPath];
                if (!await Encode(input, path)) return null;
                PlaySound(GetResourcesFolder() + "screenshot.wav");
                Saved(path);
                return path;
            }
            catch (Exception e) {
                Logger.WriteLine($"Failed to save a frame of {videoPath}: {e}");
                return null;
            }
        }

        /// <summary>Takes in a picture made elsewhere, as a game's: a copy, the file itself is left.</summary>
        public static async Task<string> Import(string file, string game) {
            string path;
            // one at a time: two taken in the same second would be given the same name
            lock (Extensions) {
                path = NewPath(Path.Join(GetPlaysFolder(), MakeValidFolderNameSimple(game)), Path.GetExtension(file).ToLowerInvariant());
                File.Copy(file, path);
            }
            // the page of photos shows the picture itself where it has no small one
            await Encode(["-i", path], path, thumbnailOnly: true);
            if (RecordingService.IsRecording && !RecordingService.IsStopping) {
                BookmarkService.AddTimed(new Bookmark { type = Bookmark.BookmarkType.Event, time = RecordingService.GetTotalRecordingTimeInSecondsWithDecimals(), title = "Screenshot" });
            }
            Saved(path);
            return path;
        }

        static string NewPath(string folder, string extension = ".png") {
            Directory.CreateDirectory(Path.Join(folder, ".thumbs"));
            string name = DateTime.Now.ToString("yyyy_MM_dd_HH_mm_ss");
            string path = Path.Join(folder, name + Suffix + extension);
            for (int n = 2; File.Exists(path); n++) path = Path.Join(folder, $"{name}_{n}{Suffix}{extension}");
            return path;
        }

        public static string ThumbnailPath(string path) {
            return Path.Join(Path.GetDirectoryName(path), ".thumbs", Path.GetFileNameWithoutExtension(path) + ".jpg");
        }

        // one frame of the input, written twice: as it is, and small for the page of photos
        static async Task<bool> Encode(string[] input, string path, byte[] stdin = null, string colours = "", bool thumbnailOnly = false) {
            var ffmpeg = new ProcessStartInfo {
                FileName = Path.Join(GetFFmpegFolder(), "ffmpeg"),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = stdin != null,
                RedirectStandardError = true,
            };
            List<string> arguments = ["-v", "error", "-y", .. input];
            if (!thumbnailOnly) arguments.AddRange(["-frames:v", "1", "-update", "1", "-vf", "scale=iw:ih" + colours, "-pix_fmt", "rgb24", path]);
            arguments.AddRange(["-frames:v", "1", "-update", "1", "-vf", "scale=640:-2" + colours, ThumbnailPath(path)]);
            foreach (var argument in arguments) ffmpeg.ArgumentList.Add(argument);

            using var process = ChildProcesses.Start(ffmpeg);
            var errors = process.StandardError.ReadToEndAsync();
            if (stdin != null) {
                try {
                    await process.StandardInput.BaseStream.WriteAsync(stdin);
                    process.StandardInput.Close();
                }
                catch (IOException) {
                    // ffmpeg gave up on it, and says why below
                }
            }
            await process.WaitForExitAsync();
            if (process.ExitCode == 0 && File.Exists(path) && new FileInfo(path).Length > 0) return true;
            Logger.WriteLine($"ffmpeg did not write {path}: {(await errors).Trim()}");
            return false;
        }

        static void Saved(string path) {
            Logger.WriteLine($"Saved screenshot {path}");
            WebInterface.DisplayToast("Screenshot", Path.GetFileName(Path.GetDirectoryName(path)), "toast.screenshot");
            WebInterface.UpdateVideos();
            _ = Task.Delay(3000).ContinueWith(_ => WebInterface.DestroyToast("Screenshot"));
        }
    }
}
