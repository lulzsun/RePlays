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
    /// of the game while it is recorded, or of a moment in a video.
    /// </summary>
    public static class ScreenshotService {
        public const string Suffix = "-scr";
        public static readonly string[] Extensions = [".png", ".jpg", ".jpeg", ".webp"];

        static int capturing;

        /// <summary>Takes a picture of the game being recorded. Gives its path, or null.</summary>
        public static async Task<string> Capture() {
            if (!RecordingService.IsRecording || RecordingService.IsStopping) {
                Logger.WriteLine("Cannot take a screenshot, no recording in progress");
                return null;
            }
            // a held key, or both keybinds on the same key
            if (Interlocked.Exchange(ref capturing, 1) != 0) return null;
            try {
                var session = RecordingService.GetCurrentSession();
                double time = RecordingService.GetTotalRecordingTimeInSecondsWithDecimals();
                var frame = await RecordingService.SessionRecorder.GrabFrame();
                if (frame == null) {
                    Logger.WriteLine("Cannot take a screenshot, the recorder gave no frame");
                    return null;
                }
                var (pixels, width, height) = frame.Value;
                // now, with the frame taken: writing the picture takes a moment longer
                PlaySound(GetResourcesFolder() + "screenshot.wav");
                string path = NewPath(Path.Join(GetPlaysFolder(), MakeValidFolderNameSimple(session.GameTitle)));
                string[] input = ["-f", "rawvideo", "-pix_fmt", "nv12", "-s", $"{width}x{height}", "-i", "-"];
                // a raw frame does not say what its colours are: the recorder's, see ResetVideo
                if (!await Encode(input, path, pixels, ":in_color_matrix=bt709:in_range=tv")) return null;

                BookmarkService.AddTimed(new Bookmark { type = Bookmark.BookmarkType.Event, time = time, title = "Screenshot" });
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

        static string NewPath(string folder) {
            Directory.CreateDirectory(Path.Join(folder, ".thumbs"));
            string name = DateTime.Now.ToString("yyyy_MM_dd_HH_mm_ss");
            string path = Path.Join(folder, name + Suffix + ".png");
            for (int n = 2; File.Exists(path); n++) path = Path.Join(folder, $"{name}_{n}{Suffix}.png");
            return path;
        }

        public static string ThumbnailPath(string path) {
            return Path.Join(Path.GetDirectoryName(path), ".thumbs", Path.GetFileNameWithoutExtension(path) + ".jpg");
        }

        // one frame of the input, written twice: as it is, and small for the page of photos
        static async Task<bool> Encode(string[] input, string path, byte[] stdin = null, string colours = "") {
            var ffmpeg = new ProcessStartInfo {
                FileName = Path.Join(GetFFmpegFolder(), "ffmpeg"),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = stdin != null,
                RedirectStandardError = true,
            };
            List<string> arguments = ["-v", "error", "-y", .. input,
                "-frames:v", "1", "-update", "1", "-vf", "scale=iw:ih" + colours, "-pix_fmt", "rgb24", path,
                "-frames:v", "1", "-update", "1", "-vf", "scale=640:-2" + colours, ThumbnailPath(path)];
            foreach (var argument in arguments) ffmpeg.ArgumentList.Add(argument);

            using var process = Process.Start(ffmpeg);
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
