using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using static RePlays.Utils.Functions;

namespace RePlays.Utils {
    public class CompressClip {
        private string _filePath;
        public string filePath {
            get {
                return _filePath.Replace("/", "\\");
            }
            set {
                _filePath = value;
            }
        }

        public string game { get; set; }
        public string quality { get; set; }
    }
    public static class Compression {
        static Dictionary<int, double> fileTime = new Dictionary<int, double>();
        /// <summary> Done once the compressed file has taken the original's place, or failed to. </summary>
        public static async Task CompressFile(string filePath, CompressClip data) {
            ProcessStartInfo startInfo = new ProcessStartInfo {
                FileName = Path.Join(GetFFmpegFolder(), "ffmpeg"),
                Arguments = string.Format("-i \"{0}\" -vcodec libx264 -preset \"{1}\" \"{2}\"", filePath, data.quality, filePath.Replace(".mkv", "-compressed.mkv").Replace(".mp4", "-compressed.mp4")),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            Process process = new Process {
                StartInfo = startInfo,
                EnableRaisingEvents = true
            };

            process.OutputDataReceived += (s, e) => ffmpeg_input(e.Data, process, data.game);
            process.ErrorDataReceived += (s, e) => ffmpeg_input(e.Data, process, data.game);
            process.Start();
            ChildProcesses.Add(process);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            fileTime.Add(process.Id, 0);

            WebInterface.DisplayToast(process.Id.ToString(), data.game, "Compressing", "none", (long)0, 100);

            await process.WaitForExitAsync();
            await p_ExitedAsync(process, EventArgs.Empty, filePath, process);
        }

        // The picture stays at 1080p, so the bitrate is what gives: under the first of these
        // (kbps) it is 30 fps instead of 60, and under the second the video is too long to fit.
        const int discordMin60FpsKbps = 1500;
        const int discordMinVideoKbps = 700;

        /// <summary> Makes a copy of the video that fits a Discord upload, as a new clip beside it. </summary>
        /// <param name="megabytes">The upload limit to fit under.</param>
        public static Task CompressForDiscord(string filePath, string game, int megabytes) {
            return Task.Run(() => {
                long discordLimit = megabytes * 1000L * 1000L;
                // leaves room for the container, and for the encoder running over its bitrate by ~5%
                long discordTarget = discordLimit / 100 * 90;
                string id = Guid.NewGuid().ToString();
                string outputFile = Path.Combine(Path.GetDirectoryName(filePath), DateTime.Now.ToString("yyyy_MM_dd_HH_mm_ss") + "-clp.mp4");
                bool done = false;
                try {
                    if (new FileInfo(filePath).Length <= discordLimit) {
                        WebInterface.DisplayModal($"This video is already under {megabytes} MB.", "Compression size", "info");
                        return;
                    }

                    double duration = GetVideoDuration(filePath);
                    if (duration <= 0) {
                        WebInterface.DisplayModal("Failed to compress the file", "Error", "warning");
                        return;
                    }

                    double totalKbps = discordTarget * 8 / 1000.0 / duration;
                    int audioKbps = totalKbps >= 4000 ? 128 : 96;
                    int videoKbps = (int)(totalKbps - audioKbps);
                    if (videoKbps < discordMinVideoKbps) {
                        int maxSeconds = (int)(discordTarget * 8 / 1000.0 / (discordMinVideoKbps + 96));
                        WebInterface.DisplayModal($"This video is too long to fit in {megabytes} MB without looking bad. Clip it down to under {maxSeconds / 60}:{maxSeconds % 60:00} first.", "Compression size", "warning");
                        return;
                    }

                    int fps = videoKbps >= discordMin60FpsKbps ? 60 : 30;
                    string filters = "scale=-2:'min(1080,ih)'";
                    if (GetVideoFps(filePath) > fps + 1) filters += $",fps={fps}";

                    void Progress(double seconds) =>
                        WebInterface.DisplayToast(id, game, "Compressing", "none", (long)seconds, (long)duration);
                    Progress(0);

                    // AV1 holds up far better than H.264 at these bitrates. If it still runs over, go again with less.
                    for (int attempt = 0; attempt < 3; attempt++) {
                        bool ok = RunFFmpeg($"-y -i \"{filePath}\" -c:v libsvtav1 -preset 6 -b:v {videoKbps}k -g {fps * 5} -vf \"{filters}\" -pix_fmt yuv420p " +
                            $"-c:a aac -b:a {audioKbps}k -movflags +faststart \"{outputFile}\"", Progress);
                        long size = ok && File.Exists(outputFile) ? new FileInfo(outputFile).Length : 0;
                        if (size == 0) break;
                        if (size <= discordLimit) {
                            done = true;
                            WebInterface.UpdateVideos();
                            WebInterface.DisplayModal("Saved a " + GetReadableFileSize(size) + " copy for Discord as a new clip.", "Success", "success");
                            return;
                        }
                        videoKbps = (int)(videoKbps * ((double)discordTarget / size) * 0.95);
                    }
                    WebInterface.DisplayModal("Failed to compress the file", "Error", "warning");
                }
                catch (Exception ex) {
                    Logger.WriteLine($"Error: {ex.Message}");
                    WebInterface.DisplayModal("Failed to compress the file", "Error", "warning");
                }
                finally {
                    WebInterface.DestroyToast(id);
                    try {
                        if (!done) File.Delete(outputFile);
                    }
                    catch (Exception ex) {
                        Logger.WriteLine($"Error: {ex.Message}");
                    }
                }
            });
        }

        /// <summary> Runs ffmpeg to the end, reporting how far into the video it is. </summary>
        static bool RunFFmpeg(string arguments, Action<double> onTime) {
            Logger.WriteLine(arguments);
            using var process = new Process {
                StartInfo = new ProcessStartInfo {
                    FileName = Path.Join(GetFFmpegFolder(), "ffmpeg"),
                    Arguments = "-v warning -hide_banner -stats " + arguments,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                }
            };
            process.ErrorDataReceived += (s, e) => {
                if (e.Data == null) return;
                var match = Regex.Match(e.Data, @"time=(\d{2}:\d{2}:\d{2}(?:\.\d+)?)");
                if (match.Success && TimeSpan.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out TimeSpan time)) onTime(time.TotalSeconds);
                else Logger.WriteLine("E: " + e.Data);
            };
            process.Start();
            ChildProcesses.Add(process);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            process.WaitForExit();
            return process.ExitCode == 0;
        }

        static void ffmpeg_input(string e, Process process, string game) {
            if (e == null)
                return;

            if (e.Contains("Duration: ")) {
                fileTime[process.Id] = TimeSpan.Parse(e.ToString().Trim().Substring(10, 11)).TotalSeconds;
            }

            if (e.Contains("frame=") && e.Contains("speed=") && !e.Contains("Lsize=")) {
                Logger.WriteLine(e);
                try {
                    WebInterface.DisplayToast(process.Id.ToString(), game, "Compressing", "none", Convert.ToInt32(TimeSpan.Parse(e.Trim().Substring(48, 11)).TotalSeconds), Convert.ToInt32(fileTime[process.Id]));
                }
                catch (Exception ex) {
                    Logger.WriteLine("Error: {}", ex.Message);
                }
            }
        }

        static async Task p_ExitedAsync(object sender, EventArgs e, string filePathOriginal, Process process) {
            WebInterface.DestroyToast(process.Id.ToString());
            process.Kill();

            string filePathCompressed = filePathOriginal.Replace(".mp4", "-compressed.mp4");

            long originalFileSize = new FileInfo(filePathOriginal).Length;
            long compressedFileSize = new FileInfo(filePathCompressed).Length;

            var startInfo = new ProcessStartInfo {
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                FileName = Path.Join(GetFFmpegFolder(), "ffprobe"),
                Arguments = $"-v error -i \"{compressedFileSize}\""
            };

            using var verifyProcess = ChildProcesses.Start(startInfo);
            string output = verifyProcess.StandardOutput.ReadToEnd();
            Logger.WriteLine("Output: " + output);
            verifyProcess.WaitForExit();

            if (compressedFileSize > originalFileSize || compressedFileSize == 0 || !string.IsNullOrWhiteSpace(output)) {
                if (compressedFileSize == 0 || !string.IsNullOrWhiteSpace(output)) WebInterface.DisplayModal("Failed to compress the file", "Error", "warning");
                if (compressedFileSize > originalFileSize) WebInterface.DisplayModal("The compressed file turned out to be larger than the original file. We will keep the original file.", "Compression size", "warning");
                File.Delete(filePathCompressed);
                return;
            }

            try {
                OpenVideos.Release(filePathOriginal);
                File.Delete(filePathOriginal);
                File.Move(filePathCompressed, filePathOriginal);
            }
            catch (Exception ex) {
                Logger.WriteLine($"Error: {ex.Message}");
                WebInterface.DisplayModal("Failed to compress the file", "Error", "warning");
                return;
            }

            WebInterface.UpdateVideos();
            WebInterface.DisplayModal("Successfully compressed the file from " + GetReadableFileSize(originalFileSize) + " to " + GetReadableFileSize(compressedFileSize), "Success", "success");

        }
    }
}