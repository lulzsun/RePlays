using RePlays.Recorders;
using RePlays.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.Http;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Timers;
using Process = System.Diagnostics.Process;
using Timer = System.Timers.Timer;

namespace RePlays.Utils {
    public static class Functions {
        static string[] programArgs;

        public static void SetProgramArgs(string[] args) {
            programArgs = args;
        }

        public static string[] GetProgramArgs() {
            return programArgs;
        }

#if DEBUG
        public static string GetSolutionPath() {
            DirectoryInfo? directory = new(AppContext.BaseDirectory);
            while (directory != null && !directory.GetFiles("*.sln").Any()) {
                directory = directory.Parent;
            }
            if (directory != null) {
                return directory.FullName;
            }
            try {
                return Directory.GetParent(Directory.GetCurrentDirectory()).Parent.Parent.Parent.FullName;
            }
            catch (NullReferenceException) {
                return Directory.GetCurrentDirectory();
            }
        }
#endif
        /// <summary>
        /// Prompts the user for an executable, returning null if they cancelled or the platform
        /// has no picker. The dialog must run on the interface's UI thread: web server routes are
        /// serviced on threadpool threads, which are not STA.
        /// </summary>
        public static string? PickExecutable() {
#if WINDOWS
            static string? ShowDialog() {
                using System.Windows.Forms.OpenFileDialog dialog = new() {
                    Filter = "Executable files (*.exe)|*.exe"
                };
                if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return null;
                return string.IsNullOrWhiteSpace(dialog.FileName) ? null : dialog.FileName;
            }

            var form = WindowsInterface.Instance;
            if (form == null || form.IsDisposed) return null;
            return (string?)form.Invoke((Func<string?>)ShowDialog);
#else
            Logger.WriteLine("File picker is not implemented on this platform");
            return null;
#endif
        }

        /// <summary>
        /// Prompts the user for a folder, returning null if they cancelled or the platform has no
        /// picker. Runs on the interface's UI thread for the same reason as PickExecutable.
        /// </summary>
        public static string? PickFolder() {
#if WINDOWS
            static string? ShowDialog() {
                using System.Windows.Forms.FolderBrowserDialog dialog = new();
                if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return null;
                return string.IsNullOrWhiteSpace(dialog.SelectedPath) ? null : dialog.SelectedPath;
            }

            var form = WindowsInterface.Instance;
            if (form == null || form.IsDisposed) return null;
            return (string?)form.Invoke((Func<string?>)ShowDialog);
#else
            Logger.WriteLine("Folder picker is not implemented on this platform");
            return null;
#endif
        }

        /// <summary>
        /// Opens a folder in the platform's file manager. With select, path is a file and the
        /// folder it is in opens with that file highlighted.
        /// </summary>
        public static void ShowInFileManager(string path, bool select = false) {
            path = Path.GetFullPath(path);
            if (select ? !File.Exists(path) : !Directory.Exists(path)) {
                Logger.WriteLine($"Nothing to show at '{path}'");
                return;
            }
#if WINDOWS
            Process.Start("explorer.exe", select ? $"/select,\"{path}\"" : $"\"{path}\"");
#else
            Process.Start("xdg-open", select ? Path.GetDirectoryName(path) : path);
#endif
        }

        /// <summary>
        /// The ffmpeg encoders a clip can be re-encoded with (value, display name): those of the
        /// GPU's vendor when rendering on the GPU, the software ones otherwise.
        /// </summary>
        public static List<(string value, string name)> GetClipCodecs(string renderHardware) {
            var gpuManufacturer = renderHardware == "GPU" ? SettingsService.Settings.generalSettings.device.gpuManufacturer : null;
            return gpuManufacturer switch {
                "NVIDIA" => [("h264_nvenc", "H.264 (NVENC)"), ("hevc_nvenc", "H.265 (NVENC)")],
                "AMD" => [("h264_amf", "H.264 (AMF)"), ("hevc_amf", "H.265 (AMF)")],
                "Intel" => [("h264_qsv", "H.264 (Quick Sync)"), ("hevc_qsv", "H.265 (Quick Sync)")],
                _ => [("libx264", "H.264 (libx264)"), ("libx265", "H.265 (libx265)")],
            };
        }

        public static void PlaySound(string fileName) {
#if WINDOWS
            System.Media.SoundPlayer bookmarkSound = new(fileName);
            bookmarkSound.Play();
#endif
        }

        public static string GenerateShortID() {
            var ticks = new DateTime(2021, 1, 1).Ticks;
            var ans = DateTime.Now.Ticks - ticks;
            return ans.ToString("x");
        }

        public static string GetStartupPath() {
            return Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location);
        }

        public static string GetRePlaysURI() {
            // the interface is rendered by the local web server (see WebServer), so there is no
            // file to open: every build loads it from there
            return "http://localhost:3001/";
        }

        public static string GetPlaysLtcFolder() {
            //var path = Path.Join(GetStartupPath(), @"Plays-ltc\0.54.7\"); this doesnt work for some reason, plays-ltc has to be in the localappdata folder
            var path = Environment.GetEnvironmentVariable("LocalAppData") + @"\Plays-ltc\0.54.7\";
            return path;
        }

        public static string GetPlaysFolder() {
            var videoSaveDir = SettingsService.Settings.storageSettings.videoSaveDir.Replace('\\', '/');
            if (!DriveInfo.GetDrives().Where(drive => drive.Name.StartsWith(videoSaveDir[..1])).Any()) {
                SettingsService.Settings.storageSettings.videoSaveDir = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Plays");
                SettingsService.SaveSettings();

                WebInterface.DisplayModal("The program was unable to access the drive. As a result, the storage location has been reverted to the default location.", "Drive Disconnected", "info");
                return SettingsService.Settings.storageSettings.videoSaveDir.Replace('\\', '/');
            }

            if (!Directory.Exists(videoSaveDir))
                Directory.CreateDirectory(videoSaveDir);
            return videoSaveDir;
        }

        public static string GetTempFolder() {
            var tempSaveDir = SettingsService.Settings.storageSettings.tempSaveDir.Replace('\\', '/');
            if (!Directory.Exists(tempSaveDir))
                Directory.CreateDirectory(tempSaveDir);
            return tempSaveDir;
        }

        static string cfgFolder;
        static readonly object cfgFolderLock = new();

        // settings, logs, detections and the webview profile. they used to live in the install
        // folder (cfg next to the current version), which velopack's setup wipes when it installs
        // over an existing install. an installed RePlays keeps them in the roaming AppData folder
        // (AppData/Roaming/RePlays) instead and moves what it finds in the old place there once.
        // a development build is not installed and keeps using the cfg folder next to its output
        public static string GetCfgFolder() {
            lock (cfgFolderLock) {
                if (cfgFolder != null) return cfgFolder;
                var legacyDir = Path.GetFullPath(Path.Join(GetStartupPath(), @"../cfg/"));
#if WINDOWS
                var installed = File.Exists(Path.Join(GetStartupPath(), @"../Update.exe"));
#elif DEBUG
                var installed = false;
#else
                // a packaged build (the flatpak) sits in a read-only folder: ~/.config/RePlays,
                // which inside the flatpak is ~/.var/app/io.github.lulzsun.RePlays/config/RePlays
                var installed = true;
#endif
                if (!installed) {
                    Directory.CreateDirectory(legacyDir);
                    return cfgFolder = legacyDir;
                }
                var dir = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"RePlays/");
                string moved = null;
                if (!File.Exists(Path.Join(dir, "userSettings.json")) && File.Exists(Path.Join(legacyDir, "userSettings.json"))) {
                    try {
                        CopyDirectory(legacyDir, dir);
                        moved = $"Moved the cfg folder from {legacyDir} to {dir}";
                        try {
                            Directory.Delete(legacyDir, true);
                        }
                        catch (Exception exception) {
                            moved += $" (the old folder could not be removed: {exception.Message})";
                        }
                    }
                    catch (Exception exception) {
                        moved = $"Could not move the cfg folder from {legacyDir} to {dir}: {exception.Message}";
                    }
                }
                Directory.CreateDirectory(dir);
                cfgFolder = dir;
                if (moved != null) Logger.WriteLine(moved);
                return cfgFolder;
            }
        }

        static void CopyDirectory(string source, string destination) {
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.EnumerateFiles(source))
                File.Copy(file, Path.Join(destination, Path.GetFileName(file)), true);
            foreach (var directory in Directory.EnumerateDirectories(source))
                CopyDirectory(directory, Path.Join(destination, Path.GetFileName(directory)));
        }

        public static string GetResourcesFolder() {
#if (DEBUG)
            return GetSolutionPath() + @"/Resources/";
#elif (RELEASE)
            return GetStartupPath() + @"/Resources/";
#endif
        }

        public static string GetFFmpegFolder() {
#if !WINDOWS
            // the system's own, from its package manager: the first folder of the PATH with both
            var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
            string ffmpegFolder = folders.FirstOrDefault(folder => File.Exists(Path.Join(folder, "ffmpeg")) && File.Exists(Path.Join(folder, "ffprobe")));
            if (ffmpegFolder != null) {
                return ffmpegFolder;
            }
            else {
                throw new FileNotFoundException("Missing ffmpeg and/or ffprobe on the PATH");
            }
#else
            // on Windows they come with libobs (see build-libobs.cmd), next to the app
            string ffmpegFolder = GetStartupPath();
            if (File.Exists(Path.Join(ffmpegFolder, "ffmpeg.exe")) && File.Exists(Path.Join(ffmpegFolder, "ffprobe.exe"))) {
                return ffmpegFolder;
            }
            else {
                throw new FileNotFoundException($"Missing ffmpeg and/or ffprobe in '{ffmpegFolder}'");
            }
#endif
        }

        public static string MakeValidFolderNameSimple(string folderName) {
            if (string.IsNullOrEmpty(folderName)) return folderName;

            foreach (var c in Path.GetInvalidFileNameChars())
                folderName = folderName.Replace(c.ToString(), string.Empty);

            foreach (var c in Path.GetInvalidPathChars())
                folderName = folderName.Replace(c.ToString(), string.Empty);

            return folderName;
        }

#if !WINDOWS
        static List<(string name, string label)> ListPulseDevices(string kind) {
            List<(string, string)> devices = [];
            try {
                using Process pactl = Process.Start(new ProcessStartInfo("pactl", $"-f json list {kind}") {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                });
                string output = pactl.StandardOutput.ReadToEnd();
                pactl.WaitForExit(5000);
                foreach (var device in JsonDocument.Parse(output).RootElement.EnumerateArray()) {
                    string name = device.GetProperty("name").GetString();
                    string label = device.TryGetProperty("description", out var description) ? description.GetString() : name;
                    if (!string.IsNullOrEmpty(name)) devices.Add((name, label));
                }
            }
            catch (Exception e) {
                Logger.WriteLine($"Could not list audio {kind} with pactl: {e.Message}");
            }
            return devices;
        }
#endif

        public static void GetAudioDevices() {
            var outputCache = SettingsService.Settings.captureSettings.outputDevicesCache;
            var inputCache = SettingsService.Settings.captureSettings.inputDevicesCache;
            outputCache.Clear();
            inputCache.Clear();
            outputCache.Add(new("default", "Default Device", false));
            inputCache.Add(new("default", "Default Device", true, false));
#if WINDOWS
            outputCache.Add(new("communications", "Default Communication Device", false));
            inputCache.Add(new("communications", "Default Communication Device", true, false));
            ManagementObjectSearcher searcher = new("Select * From Win32_PnPEntity");
            ManagementObjectCollection deviceCollection = searcher.Get();
            foreach (ManagementObject obj in deviceCollection) {
                if (obj == null) continue;
                if (obj.Properties["PNPClass"].Value == null) continue;

                if (obj.Properties["PNPClass"].Value.ToString() == "AudioEndpoint") {
                    string id = obj.Properties["PNPDeviceID"].Value.ToString().Split('\\').Last();
                    bool isOutput = id.StartsWith("{0.0.0.00000000}");
                    AudioDevice dev = new(id, obj.Properties["Name"].Value.ToString(), !isOutput) {
                        deviceId = id.ToLower(),
                        deviceLabel = obj.Properties["Name"].Value.ToString(),
                        deviceVolume = 100
                    };
                    if (isOutput) outputCache.Add(dev);
                    else inputCache.Add(dev);
                    Logger.WriteLine(dev.deviceId + " | " + dev.deviceLabel);

                }
            }
#else
            // PulseAudio's names (PipeWire answers to them too). an output is recorded through
            // its monitor source, which is what libobs's pulse_output_capture wants
            foreach (var (name, label) in ListPulseDevices("sinks")) outputCache.Add(new(name + ".monitor", label, false));
            foreach (var (name, label) in ListPulseDevices("sources")) {
                if (!name.EndsWith(".monitor")) inputCache.Add(new(name, label, true, false));
            }
#endif
            if (SettingsService.Settings.captureSettings.inputDevices.Count == 0) {
                SettingsService.Settings.captureSettings.inputDevices.Add(inputCache[0]);
            }
            if (SettingsService.Settings.captureSettings.outputDevices.Count == 0) {
                SettingsService.Settings.captureSettings.outputDevices.Add(outputCache[0]);
            }
            SettingsService.SaveSettings();
        }

        static readonly StringComparer pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        // a video that failed to probe or thumbnail is not retried until its file changes
        static bool FailedBefore(VideoMetadata metadata, FileInfo video) {
            return video != null && metadata.failedSize == video.Length && metadata.failedWrite == video.LastWriteTimeUtc;
        }

        static void MarkFailed(VideoMetadata metadata, FileInfo video) {
            lock (_metafileLock) {
                var saved = GetMetadata(video.FullName) ?? metadata;
                saved.failedSize = metadata.failedSize = video.Length;
                saved.failedWrite = metadata.failedWrite = video.LastWriteTimeUtc;
                File.WriteAllText(metadata.filePath, JsonSerializer.Serialize(saved));
            }
        }

        public static VideoList GetAllVideos(string game, string sortBy, bool isVideoList, bool isRePlaysWebView = false) {
            if (sortBy is not ("Latest" or "Oldest" or "Smallest" or "Largest")) return null;

            var videoExtensions = new[] { ".mp4", ".mkv", ".mov", ".flv" };
            string[] thumbnailExtensions = [".jpg", ".webp", ".png"];
            string playsFolder = GetPlaysFolder();

            // thumbnails are looked up in this one listing, a File.Exists per video is slow on hard drives
            List<FileInfo> allfiles = [], photos = [];
            HashSet<string> thumbnails = new(pathComparer);
            foreach (FileInfo file in new DirectoryInfo(playsFolder).EnumerateFiles("*.*", SearchOption.AllDirectories)) {
                if (videoExtensions.Any(file.Extension.Equals)) allfiles.Add(file);
                else if (file.Directory.Name != ".thumbs" && Path.GetFileNameWithoutExtension(file.Name).EndsWith(ScreenshotService.Suffix)
                    && ScreenshotService.Extensions.Any(ext => ext.Equals(file.Extension, StringComparison.OrdinalIgnoreCase))) photos.Add(file);
                else if (thumbnailExtensions.Any(file.Extension.Equals)) thumbnails.Add(file.FullName);
            }
            List<FileInfo> Sorted(List<FileInfo> files) => (sortBy switch {
                "Latest" => files.OrderByDescending(file => file.CreationTime),
                "Oldest" => files.OrderBy(file => file.CreationTime),
                "Smallest" => files.OrderBy(file => file.Length),
                _ => files.OrderByDescending(file => file.Length),
            }).ToList();
            allfiles = Sorted(allfiles);

            VideoList videoList = new() {
                game = game,
                games = [],
                sortBy = sortBy,
                sessions = [],
                clips = [],
                photos = [],
                corrupted = []
            };

            Logger.WriteLine($"Found '{allfiles.Count}' video files in {playsFolder}");

            foreach (FileInfo file in allfiles) {
                var fileWithoutExt = Path.GetFileNameWithoutExtension(file.FullName);
                if (!(fileWithoutExt.EndsWith("-ses") || fileWithoutExt.EndsWith("-man") || fileWithoutExt.EndsWith("-clp")) || !file.Exists) continue;
                if (RecordingService.IsRecording && RecordingService.GetCurrentSession().VideoSavePath.Equals(file.FullName)) continue;

                Video video = new() {
                    size = file.Length,
                    metadata = GetOrCreateMetadata(file.FullName, file),
                    date = file.CreationTime,
                    fileName = Path.GetFileName(file.FullName),
                    game = Path.GetFileName(Path.GetDirectoryName(file.FullName)),
                };

                bool failedBefore = FailedBefore(video.metadata, file);
                if (!failedBefore && (video.metadata.duration == 0 || video.metadata.fps == 0)) MarkFailed(video.metadata, file);

                // the interface is a page of the local web server, which cannot load file:// urls,
                // so the videos are served to it by that same server (empty: relative to the page)
                video.folder = "";
#if DEBUG && WINDOWS
                if (isRePlaysWebView) video.folder = "https://videos.replays.app/";
#endif

                if (!videoList.games.Contains(video.game)) videoList.games.Add(video.game);

                // One that cannot be read is listed whichever game is asked for, as it has no card
                // to be found by. A file that was written to a moment ago may only not be done yet.
                bool settled = DateTime.UtcNow - file.LastWriteTimeUtc > TimeSpan.FromMinutes(1);
                if (video.metadata.duration == 0 && settled) videoList.corrupted.Add(video);

                if (!game.Equals(Path.GetFileName(Path.GetDirectoryName(file.FullName))) && !game.Equals("All Games")) continue;

                string thumbsDir = Path.Combine(file.DirectoryName, ".thumbs");
                var thumb = thumbnailExtensions.Select(ext => Path.Combine(thumbsDir, fileWithoutExt + ext)).FirstOrDefault(thumbnails.Contains);
                if (thumb == null) {
                    // with a duration but no fps the marker may only stand for the fps probe
                    bool unreadable = failedBefore && !(video.metadata.duration > 0 && video.metadata.fps == 0);
                    if (!unreadable) {
                        thumb = GetOrCreateThumbnail(file.FullName, video.metadata.duration);
                        if (!File.Exists(thumb)) {
                            if (!FailedBefore(video.metadata, file)) MarkFailed(video.metadata, file);
                            unreadable = true;
                        }
                    }
                    if (unreadable) {
                        if (settled && !videoList.corrupted.Contains(video)) videoList.corrupted.Add(video);
                        continue;
                    }
                }
                video.thumbnail = Path.GetFileName(thumb);

                if (fileWithoutExt.EndsWith("-ses") || fileWithoutExt.EndsWith("-man")) {
                    videoList.sessions.Add(video);
                    videoList.sessionsSize += video.size;
                }
                else {
                    videoList.clips.Add(video);
                    videoList.clipsSize += video.size;
                }
            }
            foreach (FileInfo file in Sorted(photos)) {
                Video photo = new() {
                    size = file.Length,
                    date = file.CreationTime,
                    fileName = file.Name,
                    game = file.Directory.Name,
                    folder = "",
                };
                if (!videoList.games.Contains(photo.game)) videoList.games.Add(photo.game);
                if (!game.Equals(photo.game) && !game.Equals("All Games")) continue;
                if (thumbnails.Contains(ScreenshotService.ThumbnailPath(file.FullName))) photo.thumbnail = Path.GetFileName(ScreenshotService.ThumbnailPath(file.FullName));
                videoList.photos.Add(photo);
                videoList.photosSize += photo.size;
            }
            Logger.WriteLine($"Parsed '{videoList.sessions.Count + videoList.clips.Count}' video files. Sessions: {videoList.sessions.Count}, Clips: {videoList.clips.Count}, Photos: {videoList.photos.Count}, Corrupted: {videoList.corrupted.Count}.");

            videoList.games.Sort();

            return videoList;
        }

        public static double GetVideoDuration(string videoPath) {
            var startInfo = new ProcessStartInfo {
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                FileName = Path.Join(GetFFmpegFolder(), "ffprobe"),
                Arguments = string.Format("-i \"{0}\" -show_entries format=duration -v quiet -of csv=\"p = 0\"", videoPath),
            };

            var process = new Process {
                StartInfo = startInfo
            };
            process.Start();
            ChildProcesses.Add(process);
            string stdout = "", stderr = "";
            double duration;
            try {
                stdout = process.StandardOutput.ReadToEnd();
                stderr = process.StandardError.ReadToEnd();
                duration = double.Parse(stdout, CultureInfo.InvariantCulture);
            }
            catch (Exception e) {
                // if exception happens, usually means video is not valid?
                Logger.WriteLine($"Issue retrieving duration of video? exception: '{e.Message}'");
                Logger.WriteLine($"arguments: {startInfo.Arguments}");
                Logger.WriteLine($"reason: {stdout + stderr}");
                duration = 0;
            }
            process.WaitForExit();
            process.Close();

            return duration;
        }

        public static double GetVideoFps(string videoPath) {
            var startInfo = new ProcessStartInfo {
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                FileName = Path.Join(GetFFmpegFolder(), "ffprobe"),
                Arguments = string.Format("-i \"{0}\" -select_streams v:0 -show_entries stream=avg_frame_rate -v quiet -of csv=\"p = 0\"", videoPath),
            };

            var process = new Process {
                StartInfo = startInfo
            };
            process.Start();
            ChildProcesses.Add(process);
            string stdout = "", stderr = "";
            double fps;
            try {
                stdout = process.StandardOutput.ReadToEnd().Trim();
                stderr = process.StandardError.ReadToEnd();
                // ffprobe reports the frame rate as a fraction, e.g. "60/1" or "30000/1001"
                string[] fraction = stdout.Split('/');
                fps = double.Parse(fraction[0], CultureInfo.InvariantCulture);
                if (fraction.Length == 2) fps /= double.Parse(fraction[1], CultureInfo.InvariantCulture);
                if (double.IsNaN(fps) || double.IsInfinity(fps)) fps = 0;
            }
            catch (Exception e) {
                Logger.WriteLine($"Issue retrieving fps of video? exception: '{e.Message}'");
                Logger.WriteLine($"arguments: {startInfo.Arguments}");
                Logger.WriteLine($"reason: {stdout + stderr}");
                fps = 0;
            }
            process.WaitForExit();
            process.Close();

            return fps;
        }

        public static string GetOrCreateThumbnail(string videoPath, double duration = 0) {
            string thumbsDir = Path.Combine(Path.GetDirectoryName(videoPath), ".thumbs/");
            string[] thumbnailExtensions = [".jpg", ".webp", ".png"];
            string thumbnailPath = thumbnailExtensions.Select(ext => Path.Combine(thumbsDir, Path.GetFileNameWithoutExtension(videoPath) + ext))
                .FirstOrDefault(File.Exists);
            string metadataPath = Path.Combine(thumbsDir, Path.GetFileNameWithoutExtension(videoPath) + ".metadata");

            if (thumbnailPath != null) return thumbnailPath;
            else thumbnailPath = Path.Combine(thumbsDir, Path.GetFileNameWithoutExtension(videoPath) + ".jpg");
            if (!Directory.Exists(thumbsDir)) Directory.CreateDirectory(thumbsDir);

            if (duration == 0) {
                if (!File.Exists(metadataPath)) {
                    duration = GetVideoDuration(videoPath);
                    if (duration == 0) {
                        Logger.WriteLine($"Failed to create thumbnail {thumbnailPath}, details: duration of video is 0, corrupted video?");
                        return thumbnailPath;
                    }
                }
            }

            var startInfo = new ProcessStartInfo {
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                FileName = Path.Join(GetFFmpegFolder(), "ffmpeg"),
                Arguments = string.Format("-ss {0} -y -i \"{1}\" -vframes 1 -s 1024x576 \"{2}\"",
                    (duration / 2).ToString(CultureInfo.InvariantCulture), videoPath, thumbnailPath),
            };

            var process = new Process {
                StartInfo = startInfo
            };
            process.Start();
            ChildProcesses.Add(process);
            var details = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();

            if (!File.Exists(thumbnailPath)) {
                Logger.WriteLine(startInfo.Arguments);
                Logger.WriteLine($"Failed to create thumbnail {thumbnailPath}, details: {details}");
            }
            else Logger.WriteLine($"Created new thumbnail: {thumbnailPath}");

            process.WaitForExit();
            process.Close();

            return thumbnailPath;
        }

        private static readonly object _waveformLock = new();

        /// <summary>
        ///  How loud the video is along its length: a byte for each fifth of a second, on a square
        ///  root scale so that the quiet parts still show. Kept beside the thumbnail, as ffmpeg has
        ///  to go through all of the audio for it.
        /// </summary>
        public static byte[] GetOrCreateWaveform(string videoPath, int track = 0) {
            string thumbsDir = Path.Combine(Path.GetDirectoryName(videoPath), ".thumbs/");
            // the first audio track is the mix of all the others, which have a waveform each as well
            string waveformPath = Path.Combine(thumbsDir, Path.GetFileNameWithoutExtension(videoPath) + ".waveform" + (track > 0 ? track : ""));
            // one that was made before does not wait for the ones being made
            try {
                if (File.Exists(waveformPath)) return File.ReadAllBytes(waveformPath);
            }
            catch (IOException) {
                // being written right now, which the lock below waits for
            }
            // one at a time, as each has the disk seeking through a whole video
            lock (_waveformLock) {
                try {
                    if (File.Exists(waveformPath)) return File.ReadAllBytes(waveformPath);
                    if (!File.Exists(videoPath) || IsBeingRecorded(videoPath)) return null;

                    // a track that has a file of its own is read from there, which is far less to go through
                    string trackPath = track > 0 ? GetAudioTrackPath(videoPath, track) : null;
                    bool fromTrack = trackPath != null && File.Exists(trackPath);

                    const int sampleRate = 8000;
                    var process = new Process {
                        StartInfo = new ProcessStartInfo {
                            CreateNoWindow = true,
                            RedirectStandardOutput = true,
                            UseShellExecute = false,
                            FileName = Path.Join(GetFFmpegFolder(), "ffmpeg"),
                            Arguments = $"-v error -nostdin -i \"{(fromTrack ? trackPath : videoPath)}\" -map 0:a:{(fromTrack ? 0 : track)} -ac 1 -ar {sampleRate} -f s16le -",
                        }
                    };
                    process.Start();
                    ChildProcesses.Add(process);

                    var levels = new List<byte>();
                    var samples = new byte[sampleRate / 5 * 2];
                    int read;
                    while ((read = process.StandardOutput.BaseStream.ReadAtLeast(samples, samples.Length, false)) > 0) {
                        int peak = 0;
                        for (int i = 0; i + 1 < read; i += 2) peak = Math.Max(peak, Math.Abs((int)BitConverter.ToInt16(samples, i)));
                        levels.Add((byte)Math.Round(Math.Sqrt(Math.Min(peak / 32768.0, 1)) * 255));
                    }
                    process.WaitForExit();
                    process.Close();

                    // a video without sound gets an empty one, so that it is not gone through again
                    if (!Directory.Exists(thumbsDir)) Directory.CreateDirectory(thumbsDir);
                    File.WriteAllBytes(waveformPath, levels.ToArray());
                    Logger.WriteLine($"Created new waveform: {waveformPath}");
                    return levels.ToArray();
                }
                catch (Exception ex) {
                    Logger.WriteLine($"Failed to create waveform {waveformPath}, details: {ex.Message}");
                    return null;
                }
            }
        }

        /// <summary>
        ///  The titles of a video's audio tracks, in their order. Where there are several, the first
        ///  is the mix of the others (see LibObsRecorder), and null stands for one without a title.
        /// </summary>
        public static List<string> GetAudioTracks(string videoPath) {
            var tracks = new List<string>();
            try {
                using var process = ChildProcesses.Start(new ProcessStartInfo {
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    FileName = Path.Join(GetFFmpegFolder(), "ffprobe"),
                    Arguments = $"-v error -select_streams a -show_entries stream=index:stream_tags=title -of csv=p=0 \"{videoPath}\"",
                });
                foreach (var line in process.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                    var comma = line.IndexOf(',');
                    tracks.Add(comma < 0 || comma == line.Length - 1 ? null : line[(comma + 1)..]);
                }
                process.WaitForExit();
                // mp4 keeps no titles, so the recorder notes them in the metadata as well
                var noted = tracks.Contains(null) ? GetMetadata(videoPath)?.audioTracks : null;
                if (noted?.Count == tracks.Count) {
                    for (int i = 0; i < tracks.Count; i++) tracks[i] ??= noted[i];
                }
            }
            catch (Exception ex) {
                Logger.WriteLine($"Failed to read the audio tracks of {videoPath}, details: {ex.Message}");
            }
            return tracks;
        }

        private static readonly object _audioTrackLock = new();

        /// <summary>
        ///  One audio track of a video as a file of its own, which is what the editor plays in place
        ///  of the video's sound while tracks have their levels changed. Kept in the temp folder for a day.
        ///  Taking a track out means reading the whole video, which takes minutes for a long one, so
        ///  the first track that is asked for brings the others along.
        /// </summary>
        /// <summary> Where an audio track of a video is kept as a file of its own, beside its thumbnail. </summary>
        public static string GetAudioTrackPath(string videoPath, int track) {
            return Path.Combine(Path.GetDirectoryName(videoPath), ".thumbs", $"{Path.GetFileNameWithoutExtension(videoPath)}.track{track}.m4a");
        }

        public static string GetOrCreateAudioTrack(string videoPath, int track) {
            string folder, name, audioPath;
            try {
                var video = new FileInfo(videoPath);
                if (!video.Exists || IsBeingRecorded(videoPath)) return null;
                // made with the recording
                if (File.Exists(GetAudioTrackPath(videoPath, track))) return GetAudioTrackPath(videoPath, track);
                folder = Path.Join(GetTempFolder(), "audio");
                Directory.CreateDirectory(folder);
                // named by what it was taken from, so a video that changed gets new ones
                var source = Encoding.UTF8.GetBytes($"{video.FullName}|{video.Length}|{video.LastWriteTimeUtc.Ticks}");
                name = Convert.ToHexString(SHA1.HashData(source))[..16];
                audioPath = Path.Join(folder, $"{name}-{track}.m4a");
                // one that is there does not wait for another video's to be taken out
                if (File.Exists(audioPath)) return audioPath;
            }
            catch (Exception ex) {
                Logger.WriteLine($"Failed to look for audio track {track} of {videoPath}, details: {ex.Message}");
                return null;
            }
            // one video at a time, as each is read from start to end
            lock (_audioTrackLock) {
                try {
                    if (File.Exists(audioPath)) return audioPath;
                    foreach (var old in new DirectoryInfo(folder).GetFiles("*.m4a*")) {
                        try {
                            if (DateTime.UtcNow - old.LastWriteTimeUtc > TimeSpan.FromDays(1)) old.Delete();
                        }
                        catch (IOException) {
                            // still playing somewhere, so it goes the next time
                        }
                    }

                    // the one asked for and the rest of those that the editor plays (all but the mix)
                    var missing = Enumerable.Range(1, Math.Max(GetAudioTracks(videoPath).Count - 1, 0)).Append(track).Distinct()
                        .Select(each => (track: each, path: Path.Join(folder, $"{name}-{each}.m4a")))
                        .Where(each => !File.Exists(each.path)).ToList();
                    TakeOutAudioTracks(videoPath, missing);
                    return File.Exists(audioPath) ? audioPath : null;
                }
                catch (Exception ex) {
                    Logger.WriteLine($"Failed to take audio track {track} out of {videoPath}, details: {ex.Message}");
                    return null;
                }
            }
        }

        /// <summary> Copies audio tracks of a video to files of their own, in one read of the video. </summary>
        static void TakeOutAudioTracks(string videoPath, List<(int track, string path)> tracks) {
            if (tracks.Count == 0) return;
            using var process = ChildProcesses.Start(new ProcessStartInfo {
                CreateNoWindow = true,
                UseShellExecute = false,
                FileName = Path.Join(GetFFmpegFolder(), "ffmpeg"),
                Arguments = $"-v error -nostdin -y -i \"{videoPath}\" " +
                    string.Join(' ', tracks.Select(each => $"-map 0:a:{each.track} -c copy -movflags +faststart -f mp4 \"{each.path}.part\"")),
            });
            process.WaitForExit();
            foreach (var each in tracks) {
                if (process.ExitCode == 0) File.Move(each.path + ".part", each.path, true);
                else File.Delete(each.path + ".part");
            }
        }

        /// <summary>
        ///  Makes the files that the editor plays the audio tracks of a recording from, and keeps them
        ///  beside its thumbnail. For a recording that did not write them itself.
        /// </summary>
        public static void CreateAudioTrackFiles(string videoPath) {
            lock (_audioTrackLock) {
                try {
                    if (!File.Exists(videoPath)) return;
                    var missing = Enumerable.Range(1, Math.Max(GetAudioTracks(videoPath).Count - 1, 0))
                        .Select(track => (track, path: GetAudioTrackPath(videoPath, track)))
                        .Where(each => !File.Exists(each.path)).ToList();
                    if (missing.Count == 0) return;
                    Directory.CreateDirectory(Path.GetDirectoryName(missing[0].path));
                    TakeOutAudioTracks(videoPath, missing);
                }
                catch (Exception ex) {
                    Logger.WriteLine($"Failed to make the audio track files of {videoPath}, details: {ex.Message}");
                }
            }
        }

        /// <summary>
        ///  The filter that mixes the separate audio tracks of a video back into one for a clip, with
        ///  the sections that have another level than recorded. Takes the part of the video that the clip is.
        /// </summary>
        static string GetAudioMixFilter(string videoPath, AudioSection[] audioSections, double start, double duration) {
            int tracks = GetAudioTracks(videoPath).Count;
            string number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
            var filter = new StringBuilder();
            for (int track = 1; track < tracks; track++) {
                // the clip starts at 0, wherever in the video it was cut from
                var levels = audioSections
                    .Where(section => section.track == track)
                    .Select(section => (start: section.start - start, end: section.start + section.duration - start, section.level))
                    .Where(section => section.end > 0 && section.start < duration)
                    .Select(section => $"volume={number(section.level)}:enable='between(t,{number(Math.Max(section.start, 0))},{number(section.end)})'")
                    .ToList();
                filter.Append($"[0:a:{track}]{(levels.Count > 0 ? string.Join(',', levels) : "anull")}[a{track}];");
            }
            for (int track = 1; track < tracks; track++) filter.Append($"[a{track}]");
            return filter.Append($"amix=inputs={tracks - 1}:normalize=0[a]").ToString();
        }

        /// <summary> Where the last keyframe at or before a time of a video is, which is where a copy of it has to start. </summary>
        static double GetKeyframeBefore(string videoPath, double time) {
            try {
                using var process = ChildProcesses.Start(new ProcessStartInfo {
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    FileName = Path.Join(GetFFmpegFolder(), "ffprobe"),
                    Arguments = $"-v error -select_streams v:0 -read_intervals \"{time.ToString(CultureInfo.InvariantCulture)}%+#1\" -show_entries packet=pts_time -of csv=p=0 \"{videoPath}\"",
                });
                string first = process.StandardOutput.ReadToEnd().Split('\n')[0].Trim().TrimEnd(',');
                process.WaitForExit();
                if (double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out var keyframe) && keyframe >= 0 && keyframe <= time) return keyframe;
            }
            catch (Exception ex) {
                Logger.WriteLine($"Failed to find the keyframe before {time} in {videoPath}, details: {ex.Message}");
            }
            return time;
        }

        private static readonly object _metafileLock = new();

        public static VideoMetadata GetMetadata(string videoPath) {
            lock (_metafileLock) {
                string thumbsDir = Path.Combine(Path.GetDirectoryName(videoPath), ".thumbs/");
                string metadataPath = Path.Combine(thumbsDir, Path.GetFileNameWithoutExtension(videoPath) + ".metadata");

                if (File.Exists(metadataPath)) {
                    try {
                        var metadata = JsonSerializer.Deserialize<VideoMetadata>(File.ReadAllText(metadataPath));
                        metadata.filePath = metadataPath;
                        return metadata;
                    }
                    catch (Exception ex) {
                        Logger.WriteLine($"Error deserializing video metadata for '{Path.GetFileName(videoPath)}': {ex.Message}");
                        File.Delete(metadataPath);
                        return null;
                    }
                }
                return null;
            }
        }

        // Probing the file the recorder is still writing yields no duration (mp4 has
        // no moov atom yet) or a partial one, so it must wait until the recording stops.
        private static bool IsBeingRecorded(string videoPath) {
            return RecordingService.IsRecording &&
                string.Equals(RecordingService.GetCurrentSession()?.VideoSavePath, videoPath, StringComparison.OrdinalIgnoreCase);
        }

        public static VideoMetadata GetOrCreateMetadata(string videoPath, FileInfo video = null) {
            lock (_metafileLock) {
                string thumbsDir = Path.Combine(Path.GetDirectoryName(videoPath), ".thumbs/");
                string metadataPath = Path.Combine(thumbsDir, Path.GetFileNameWithoutExtension(videoPath) + ".metadata");
                var metadata = GetMetadata(videoPath);

                if (metadata != null) {
                    // a metadata created while its video was still recording has no
                    // duration yet, and one created before fps was tracked has no fps -
                    // fill them in once the file is finished
                    if ((metadata.duration == 0 || metadata.fps == 0) && !IsBeingRecorded(videoPath) && !FailedBefore(metadata, video)) {
                        var probedDuration = metadata.duration > 0 ? metadata.duration : GetVideoDuration(videoPath);
                        var probedFps = probedDuration > 0 ? GetVideoFps(videoPath) : 0;
                        if (probedDuration != metadata.duration || probedFps != metadata.fps) {
                            metadata.duration = probedDuration;
                            metadata.fps = probedFps;
                            if (probedFps > 0) (metadata.failedSize, metadata.failedWrite) = (null, null);
                            File.WriteAllText(metadataPath, JsonSerializer.Serialize(metadata));
                        }
                    }
                    return metadata;
                }

                metadata = new VideoMetadata();

                if (!Directory.Exists(thumbsDir)) Directory.CreateDirectory(thumbsDir);

                metadata.duration = IsBeingRecorded(videoPath) ? 0 : GetVideoDuration(videoPath);
                metadata.fps = metadata.duration > 0 ? GetVideoFps(videoPath) : 0;
                metadata.filePath = metadataPath;

                Logger.WriteLine($"Created video metadata for '{Path.GetFileName(videoPath)}'");
                File.WriteAllText(metadataPath, JsonSerializer.Serialize(metadata));
                return metadata;
            }
        }

        public static VideoMetadata UpdateMetadata(string videoPath, Action<VideoMetadata> update) {
            lock (_metafileLock) {
                var metadata = GetOrCreateMetadata(videoPath);
                update(metadata);
                File.WriteAllText(metadata.filePath, JsonSerializer.Serialize(metadata));
                return metadata;
            }
        }

        // automatic is set by storage cleanup, which has its own recycle bin setting
        public static void DeleteVideo(string filePath, bool automatic = false) {
            OpenVideos.Release(filePath);
            var metaPath = Path.Join(Path.GetDirectoryName(filePath), ".thumbs/");
            string[] metaFileExtensions = new string[] { ".png", ".jpg", ".webp", ".metadata", ".waveform", ".waveform?", ".track?.m4a" };
            // a picture that was put in the folder by hand has no .thumbs beside it
            IEnumerable<string> metaFilesToDelete = !Directory.Exists(metaPath) ? [] :
                metaFileExtensions.SelectMany(ext => Directory.GetFiles(metaPath, Path.GetFileNameWithoutExtension(filePath) + ext)).ToList();

            var storageSettings = SettingsService.Settings.storageSettings;
            if (automatic ? storageSettings.cleanupToRecycleBin : storageSettings.deleteToRecycleBin) {
                Logger.WriteLine($"Recycling file: {filePath}");
                RecycleFile(filePath);
                // the metadata goes along, so a restored video keeps its bookmarks and stats
                foreach (string metaFile in metaFilesToDelete) RecycleFile(metaFile);
                return;
            }

            Logger.WriteLine($"Deleting file: {filePath}");
            File.Delete(filePath);
            foreach (string metaFile in metaFilesToDelete) {
                Logger.WriteLine($"Deleting file: {metaFile}");
                File.Delete(metaFile);
            }
        }

        /// <summary>
        ///  Notes whether the user asked to hear no more of a video that cannot be read. Written
        ///  straight to its metadata: an update of it would probe the video again, which takes
        ///  seconds for a large one that cannot be read.
        /// </summary>
        public static void DismissCorrupted(string videoPath, bool dismissed) {
            lock (_metafileLock) {
                var metadata = GetMetadata(videoPath);
                if (metadata == null || (metadata.corruptedDismissed == true) == dismissed) return;
                metadata.corruptedDismissed = dismissed ? true : null;
                File.WriteAllText(metadata.filePath, JsonSerializer.Serialize(metadata));
            }
        }

        /// <summary>
        ///  Tries to make a video that cannot be read readable, by having ffmpeg write what it can
        ///  still make out of it to a new file. That one takes the place of the video, which goes to
        ///  the recycle bin. A video that was cut off before its index was written has nothing to go by.
        /// </summary>
        public static bool RepairVideo(string videoPath) {
            string repairedPath = Path.Combine(Path.GetDirectoryName(videoPath),
                Path.GetFileNameWithoutExtension(videoPath) + ".repaired" + Path.GetExtension(videoPath));
            try {
                using (var process = ChildProcesses.Start(new ProcessStartInfo {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    FileName = Path.Join(GetFFmpegFolder(), "ffmpeg"),
                    Arguments = $"-v error -nostdin -y -err_detect ignore_err -fflags +discardcorrupt -i \"{videoPath}\" -map 0 -c copy \"{repairedPath}\"",
                })) {
                    process.WaitForExit();
                }
                if (!File.Exists(repairedPath) || GetVideoDuration(repairedPath) <= 0) {
                    Logger.WriteLine($"Could not repair {videoPath}");
                    File.Delete(repairedPath);
                    return false;
                }
                RecycleFile(videoPath);
                File.Move(repairedPath, videoPath);
                // its file is another one now, so it is probed again the next time it is listed
                UpdateMetadata(videoPath, metadata => metadata.corruptedDismissed = null);
                Logger.WriteLine($"Repaired {videoPath}");
                return true;
            }
            catch (Exception ex) {
                Logger.WriteLine($"Failed to repair {videoPath}, details: {ex.Message}");
                try {
                    File.Delete(repairedPath);
                }
                catch (IOException) {
                    // still held by something, and not a video that the list shows
                }
                return false;
            }
        }

        private static void RecycleFile(string filePath) {
#if WINDOWS
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(filePath,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
#else
            using var process = Process.Start(new ProcessStartInfo("gio") {
                ArgumentList = { "trash", filePath },
                CreateNoWindow = true,
                UseShellExecute = false
            });
            process.WaitForExit();
            if (process.ExitCode != 0) throw new IOException($"Failed to move '{filePath}' to the trash");
#endif
        }

        public static string CreateClip(string game, string videoPath, ClipSegment[] clipSegments, int index = 0, int progress = 0, string uuid = null, AudioSection[] audioSections = null) {
            string inputFile = Path.Join(GetPlaysFolder(), videoPath).Replace("\\", "/");
            // a clip is named by its time, to the second, and several can be made within one
            string outputFile;
            var clipTime = DateTime.Now;
            do {
                outputFile = Path.Combine(Path.GetDirectoryName(inputFile), clipTime.ToString("yyyy_MM_dd_HH_mm_ss") + "-clp.mp4");
                clipTime = clipTime.AddSeconds(1);
            } while (File.Exists(outputFile));

            var startInfo = new ProcessStartInfo {
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                FileName = Path.Join(GetFFmpegFolder(), "ffmpeg"),
            };

            if (clipSegments.Length > 1 && index != clipSegments.Length) {
                if (index == 0) File.Delete(Path.Join(GetTempFolder(), "list.txt"));
                outputFile = Path.Join(GetTempFolder(), "temp" + index + ".mp4").Replace("\\", "/");
                File.AppendAllLines(Path.Join(GetTempFolder(), "list.txt"), new[] { "file 'temp" + index + ".mp4'" });
            }

            string codecArgs = "";
            if (SettingsService.Settings.clipSettings.reEncode) {
                codecArgs = $"-c:v {SettingsService.Settings.clipSettings.renderCodec}";
                if (SettingsService.Settings.clipSettings.renderBitrate is uint bitrate) {
                    codecArgs += $" -b:v {bitrate}M -maxrate {bitrate}M -bufsize {bitrate * 2}M";
                }
                else if (SettingsService.Settings.clipSettings.renderHardware == "GPU") {
                    codecArgs += $" -cq:v {SettingsService.Settings.clipSettings.renderQuality}";
                }
                else {
                    codecArgs += $" -crf {SettingsService.Settings.clipSettings.renderQuality}";
                }

                if (SettingsService.Settings.clipSettings.renderCustomFps.HasValue) {
                    codecArgs += $" -r {SettingsService.Settings.clipSettings.renderCustomFps.Value}";
                }
            }
            else {
                codecArgs = "-c:v copy -c:a copy";
            }

            if (clipSegments.Length > 1 && index == clipSegments.Length) {
                startInfo.Arguments =
                "-v warning -hide_banner -stats " +
                "-f concat -safe 0 " +
                $"-i \"{Path.Join(GetTempFolder(), "list.txt").Replace("\\", "/")}\" " +
                $"{codecArgs} " +
                $"\"{outputFile}\"";
                Logger.WriteLine(startInfo.Arguments);
            }
            else {
                // tracks with a changed level have to be mixed again, which the video can be copied through
                double start = clipSegments[index].start, duration = clipSegments[index].duration;
                if (audioSections is { Length: > 0 } && GetAudioTracks(inputFile).Count > 1) {
                    // A copied video starts at the keyframe before the clip, and brings the sound from
                    // there along. Sound that is mixed again would only start at the clip, so the
                    // clip is asked for from that keyframe instead.
                    if (!SettingsService.Settings.clipSettings.reEncode) {
                        double keyframe = GetKeyframeBefore(inputFile, start);
                        duration += start - keyframe;
                        start = keyframe;
                    }
                    string audioFilter = GetAudioMixFilter(inputFile, audioSections, start, duration);
                    codecArgs = $"-filter_complex \"{audioFilter}\" -map 0:v:0 -map \"[a]\" " +
                        (SettingsService.Settings.clipSettings.reEncode ? codecArgs : "-c:v copy") + " -c:a aac -b:a 192k";
                }
                startInfo.Arguments =
                "-v warning -hide_banner -stats " +
                "-ss " + start.ToString(CultureInfo.InvariantCulture) + " " +
                "-i \"" + inputFile + "\" " +
                "-t " + duration.ToString(CultureInfo.InvariantCulture) + " " +
                $"{codecArgs} " +
                "-avoid_negative_ts make_zero -fflags +genpts -y " +
                $"\"{outputFile}\"";
                Logger.WriteLine(startInfo.Arguments);
            }

            var process = new Process {
                StartInfo = startInfo
            };

            uuid ??= Guid.NewGuid().ToString();

            long totalRenderTime = (long)(clipSegments.Sum(segment => segment.duration) * (clipSegments.Length > 1 ? 2 : 1));
            process.OutputDataReceived += new DataReceivedEventHandler((s, e) => {
                Logger.WriteLine("O: " + e.Data);
            });
            process.ErrorDataReceived += new DataReceivedEventHandler((s, e) => {
                if (e.Data != null && e.Data.Contains("frame=") && e.Data.Contains("speed=") && !e.Data.Contains("Lsize=")) {
                    var match = Regex.Match(e.Data, @"time=(\d{2}:\d{2}:\d{2}(?:\.\d+)?)");
                    if (!match.Success) {
                        return;
                    }
                    string timeString = match.Groups[1].Value;
                    if (TimeSpan.TryParse(timeString, out TimeSpan parsedTime)) {
                        WebInterface.DisplayToast(uuid, game, "Creating clip", "none", Convert.ToInt32(parsedTime.TotalSeconds) + progress, totalRenderTime);
                    }
                }
                Logger.WriteLine("E: " + e.Data);
            });

            process.Start();
            ChildProcesses.Add(process);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            process.WaitForExit();
            process.Close();

            var verifyClip = new ProcessStartInfo {
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                FileName = Path.Join(GetFFmpegFolder(), "ffprobe"),
                Arguments = $"-v error -i \"{outputFile}\""
            };

            using var verifyClipProcess = ChildProcesses.Start(verifyClip);
            string output = verifyClipProcess.StandardOutput.ReadToEnd();
            Logger.WriteLine("Output: " + output);
            verifyClipProcess.WaitForExit();

            if (!File.Exists(outputFile) || !string.IsNullOrWhiteSpace(output)) {
                WebInterface.DestroyToast(uuid);
                Logger.WriteLine(string.Format("FFMPEG error. Failed to create clip: {0}", outputFile));
                File.Delete(outputFile);
                return null;
            }

            if (clipSegments.Length > 1 && index != clipSegments.Length) return CreateClip(game, videoPath, clipSegments, index + 1, (int)(progress + clipSegments[index].duration), uuid, audioSections);
            else if (clipSegments.Length > 1 && index == clipSegments.Length) {
                WebInterface.DestroyToast(uuid);
                Logger.WriteLine(string.Format("Created new multiclip: {0}", outputFile));
            }
            else {
                WebInterface.DestroyToast(uuid);
                Logger.WriteLine(string.Format("Created new clip: {0}", outputFile));
            }

            return outputFile;
        }

        public static void DirectoryCopy(string sourceDirName, string destDirName, bool copySubDirs) {
            // Get the subdirectories for the specified directory.
            DirectoryInfo dir = new DirectoryInfo(sourceDirName);

            if (!dir.Exists) {
                throw new DirectoryNotFoundException(
                    "Source directory does not exist or could not be found: "
                    + sourceDirName);
            }

            DirectoryInfo[] dirs = dir.GetDirectories();

            // If the destination directory doesn't exist, create it.       
            Directory.CreateDirectory(destDirName);

            // Get the files in the directory and copy them to the new location.
            FileInfo[] files = dir.GetFiles();
            foreach (FileInfo file in files) {
                string tempPath = Path.Combine(destDirName, file.Name);
                file.CopyTo(tempPath, true);
            }

            // If copying subdirectories, copy them and their contents to new location.
            if (copySubDirs) {
                foreach (DirectoryInfo subdir in dirs) {
                    string tempPath = Path.Combine(destDirName, subdir.Name);
                    DirectoryCopy(subdir.FullName, tempPath, copySubDirs);
                }
            }
        }

        // deletes thumbnails, metadata, waveforms and audio tracks in .thumbs folders whose video no longer exists
        public static void PurgeOrphanedThumbs() {
            try {
                string[] thumbsExtensions = [".jpg", ".webp", ".png", ".metadata", ".waveform", ".waveform1", ".waveform2", ".waveform3", ".waveform4", ".waveform5", ".m4a"];
                HashSet<string> videos = new(pathComparer);
                List<FileInfo> thumbsFiles = [], partFiles = [];
                foreach (FileInfo file in new DirectoryInfo(GetPlaysFolder()).EnumerateFiles("*.*", SearchOption.AllDirectories)) {
                    if (Path.GetFileName(file.DirectoryName) != ".thumbs") videos.Add(Path.Combine(file.DirectoryName, Path.GetFileNameWithoutExtension(file.Name)));
                    else if (thumbsExtensions.Contains(file.Extension)) thumbsFiles.Add(file);
                    else if (file.Extension == ".part") partFiles.Add(file);
                }

                // what an ffmpeg that was ended on exit left half written; none is being written under the lock
                if (partFiles.Count > 0) {
                    lock (_audioTrackLock) {
                        foreach (FileInfo file in partFiles) {
                            try {
                                file.Delete();
                            }
                            catch (Exception e) {
                                Logger.WriteLine($"Failed to delete {file.FullName} : {e.Message}");
                            }
                        }
                    }
                }

                int purged = 0;
                HashSet<string> purgedFolders = new(pathComparer);
                foreach (FileInfo file in thumbsFiles) {
                    string gameFolder = Path.GetDirectoryName(file.DirectoryName);
                    // an audio track is named video.track1.m4a
                    string video = Path.GetFileNameWithoutExtension(file.Name);
                    if (file.Extension == ".m4a") video = Path.GetFileNameWithoutExtension(video);
                    if (videos.Contains(Path.Combine(gameFolder, video))) continue;
                    // a recent file may belong to a video that is still being written
                    if (DateTime.UtcNow - file.LastWriteTimeUtc < TimeSpan.FromHours(1)) continue;
                    try {
                        file.Delete();
                        purgedFolders.Add(file.DirectoryName);
                        purged++;
                    }
                    catch (Exception e) {
                        Logger.WriteLine($"Failed to delete {file.FullName} : {e.Message}");
                    }
                }

                // Directory.Delete only removes a folder that is empty
                foreach (string thumbsFolder in purgedFolders) {
                    try {
                        lock (_metafileLock) Directory.Delete(thumbsFolder);
                    }
                    catch (Exception) { }
                }

                if (purged > 0) Logger.WriteLine($"Purged {purged} thumbnail and metadata files without a video");
            }
            catch (Exception e) {
                Logger.WriteLine($"Failed to purge thumbnails and metadata without a video: {e.Message}");
            }
        }

        public static void PurgeTempVideos() {
            // with what an ffmpeg that was ended on exit left half written
            string[] tempVideos = [.. Directory.GetFiles(GetTempFolder(), "*.mp4*", SearchOption.AllDirectories),
                .. Directory.GetFiles(GetTempFolder(), "*.part", SearchOption.AllDirectories)];

            if (tempVideos.Length == 0) return;

            Logger.WriteLine("Purging temporary video files");

            foreach (string video in tempVideos) {
                try {
                    File.Delete(video);
                }
                catch (Exception e) {
                    Logger.WriteLine(string.Format("Failed to delete video {0} : {1}", video, e));
                }
            }
        }

        public static string EncryptString(string stringToEncrypt, string optionalEntropy = null) {
#if WINDOWS
            return Convert.ToBase64String(
                ProtectedData.Protect(
                    Encoding.UTF8.GetBytes(stringToEncrypt)
                    , optionalEntropy != null ? Encoding.UTF8.GetBytes(optionalEntropy) : null
                    , DataProtectionScope.CurrentUser));
#else
            return stringToEncrypt;
#endif
        }

        public static string DecryptString(string encryptedString, string optionalEntropy = null) {
#if WINDOWS
            return Encoding.UTF8.GetString(
                ProtectedData.Unprotect(
                    Convert.FromBase64String(encryptedString)
                    , optionalEntropy != null ? Encoding.UTF8.GetBytes(optionalEntropy) : null
                    , DataProtectionScope.CurrentUser));
#else
            return encryptedString;
#endif
        }

        public static string GetReadableFileSize(double bytes) {
            string[] sizes = { "B", "KB", "MB", "GB", "TB" };
            int order = 0;
            while (bytes >= 1024 && order < sizes.Length - 1) {
                order++;
                bytes = bytes / 1024;
            }

            return string.Format("{0:0.##} {1}", bytes, sizes[order]);
        }

        public static string GetAspectRatio(int width, int height) {
            BigInteger gcd = BigInteger.GreatestCommonDivisor(width, height);
            if (gcd == 0)
                return $"0:0";

            int aspectWidth = width / (int)gcd;
            int aspectHeight = height / (int)gcd;
            return $"{aspectWidth}:{aspectHeight}";
        }

        public static bool IsValidAspectRatio(int width, int height) {
            if (width <= 0 || height <= 0)
                return false;

            // standard gaming aspect ratios: 5:4, 4:3, 3:2, 16:10, 16:9, 21:9 variants (64:27, 43:18, 12:5), 32:9
            double[] validRatios = { 5 / 4d, 4 / 3d, 3 / 2d, 16 / 10d, 16 / 9d, 64 / 27d, 43 / 18d, 12 / 5d, 32 / 9d };
            double ratio = width / (double)height;
            // tolerance catches near-standard resolutions (e.g. 1366x768, 1360x768) that don't reduce to an exact ratio
            return validRatios.Any(valid => Math.Abs(ratio - valid) < 0.01);
        }

        public static IEnumerable<(T item, int index)> WithIndex<T>(this IEnumerable<T> source) {
            return source.Select((item, index) => (item, index));
        }

        public static float CalculateStringSimilarity(string path1, string path2) {
            int maxLength = Math.Max(path1.Length, path2.Length);
            int distance = GetDamerauLevenshteinDistance(path1, path2);
            float similarity = 1 - (float)distance / maxLength;

            return similarity;
        }

        public static int GetDamerauLevenshteinDistance(string s, string t) {
            int n = s.Length; // length of s
            int m = t.Length; // length of t

            if (n == 0) {
                return m;
            }

            if (m == 0) {
                return n;
            }

            int[] p = new int[n + 1]; //'previous' cost array, horizontally
            int[] d = new int[n + 1]; // cost array, horizontally

            // indexes into strings s and t
            int i; // iterates through s
            int j; // iterates through t

            for (i = 0; i <= n; i++) {
                p[i] = i;
            }

            for (j = 1; j <= m; j++) {
                char tJ = t[j - 1]; // jth character of t
                d[0] = j;

                for (i = 1; i <= n; i++) {
                    int cost = s[i - 1] == tJ ? 0 : 1; // cost
                    // minimum of cell to the left+1, to the top+1, diagonally left and up +cost                
                    d[i] = Math.Min(Math.Min(d[i - 1] + 1, p[i] + 1), p[i - 1] + cost);
                }

                // copy current distance counts to 'previous row' distance counts
                int[] dPlaceholder = p; //placeholder to assist in swapping p and d
                p = d;
                d = dPlaceholder;
            }

            // our last action in the above loop was to switch d and p, so p now 
            // actually has the most recent cost counts
            return p[n];
        }

        public static string? GetGpuManufacturer() {
#if !WINDOWS
            // the vendor ids of the graphics cards, the one the firmware booted with first
            try {
                string found = null;
                foreach (var card in Directory.GetDirectories("/sys/class/drm", "card?")) {
                    string vendorFile = Path.Join(card, "device/vendor");
                    if (!File.Exists(vendorFile)) continue;
                    string vendor = File.ReadAllText(vendorFile).Trim().ToLower() switch {
                        "0x10de" => "NVIDIA",
                        "0x1002" => "AMD",
                        "0x8086" => "Intel",
                        _ => null,
                    };
                    if (vendor == null) continue;
                    string bootVga = Path.Join(card, "device/boot_vga");
                    if (File.Exists(bootVga) && File.ReadAllText(bootVga).Trim() == "1") return vendor;
                    found ??= vendor;
                }
                return found;
            }
            catch (Exception ex) {
                Logger.WriteLine($"Error detecting GPU type on Linux: {ex.Message}");
            }
            return null;
#else
            try {
                using (var searcher = new ManagementObjectSearcher("SELECT * FROM Win32_VideoController")) {
                    foreach (var obj in searcher.Get()) {
                        string name = obj["Name"]?.ToString() ?? string.Empty;
                        if (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) {
                            return "NVIDIA";
                        }
                        else if (name.Contains("AMD", StringComparison.OrdinalIgnoreCase) || name.Contains("ATI", StringComparison.OrdinalIgnoreCase)) {
                            return "AMD";
                        }
                        else if (name.Contains("Intel", StringComparison.OrdinalIgnoreCase)) {
                            return "Intel";
                        }
                    }
                }
            }
            catch (Exception ex) {
                Logger.WriteLine($"Error detecting GPU type: {ex.Message}");
            }
            return null;
#endif
        }

        private static int elapsedSeconds;
        private static Timer checkForNvidiaUpdateTimer;

        public static async void DownloadNvidiaAudioSDK() {
            var query = new ObjectQuery("SELECT * FROM Win32_VideoController");
            var searcher = new ManagementObjectSearcher(query);

            // Regex pattern to extract the graphics card version (Example: 3060, 4090 TI, 2070)
            Regex regex = new Regex(@"\b[2-4]0[0-9]0\b");
            string gpuRTX = null;

            // Retrieve and display the graphics card information
            foreach (ManagementObject obj in searcher.Get()) {
                string gpuName = obj["Name"].ToString();
                Logger.WriteLine("Detected GPU: " + gpuName);
                Match match = regex.Match(gpuName);

                if (match.Success) {
                    gpuRTX = match.Value;
                }
            }

            if (gpuRTX == null) {
                WebInterface.DisplayModal("You must have an RTX graphics card to use NVIDIA Noise Removal", "Warning", "warning");
                return;
            }

            int versionNumber = int.Parse(gpuRTX[..2]);
            string url;

            switch (versionNumber) {
                case 20:
                    url = "https://international.download.nvidia.com/Windows/broadcast/sdk/AFX/2022-12-22_nvidia_afx_sdk_win_v1.3.0.21_turing.exe";
                    break;
                case 30:
                    url = "https://international.download.nvidia.com/Windows/broadcast/sdk/AFX/2022-12-22_nvidia_afx_sdk_win_v1.3.0.21_ampere.exe";
                    break;
                case 40:
                    url = "https://international.download.nvidia.com/Windows/broadcast/sdk/AFX/2022-12-22_nvidia_afx_sdk_win_v1.3.0.21_ada.exe";
                    break;
                default:
                    WebInterface.DisplayModal("You must have an RTX graphics card to use NVIDIA Noise Removal", "Warning", "warning");
                    return;
            }

            string savePath = Path.Join(GetTempFolder(), "nvidia.exe");

            using (HttpClient client = new HttpClient()) {
                using (HttpResponseMessage response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead)) {
                    response.EnsureSuccessStatusCode();

                    long? totalBytes = response.Content.Headers.ContentLength;

                    using (Stream contentStream = await response.Content.ReadAsStreamAsync()) {
                        await ProcessContentStream(contentStream, totalBytes, savePath);
                    }
                }
            }

            WebInterface.DestroyToast("Nvidia");
            Logger.WriteLine("Download completed!");

            ProcessStartInfo startInfo = new ProcessStartInfo(savePath) {
                UseShellExecute = true,
                Verb = "runas"
            };
            Process.Start(startInfo);

            elapsedSeconds = 0;
            checkForNvidiaUpdateTimer = new Timer(1000);
            checkForNvidiaUpdateTimer.Elapsed += TimerElapsed;
            checkForNvidiaUpdateTimer.AutoReset = true;
            checkForNvidiaUpdateTimer.Start();
        }

        private static void TimerElapsed(object sender, ElapsedEventArgs e) {
            elapsedSeconds++;

            LibObsRecorder activeRecorder = (LibObsRecorder)RecordingService.ActiveRecorder;
            if (activeRecorder.HasNvidiaAudioSDK()) {
                checkForNvidiaUpdateTimer.Stop();
                WebInterface.UpdateSettings();
            }

            const int maxSeconds = 600;
            if (elapsedSeconds >= maxSeconds) {
                checkForNvidiaUpdateTimer.Stop();
            }
        }

        public static string GetGitSHA1Hash(string filePath) {
            var hash = "";
            try {
                using var sha1 = SHA1.Create();
                using var stream = File.OpenRead(filePath);
                byte[] contentBytes = Encoding.ASCII.GetBytes($"blob {stream.Length}\0");
                sha1.TransformBlock(contentBytes, 0, contentBytes.Length, contentBytes, 0);

                byte[] fileBytes = new byte[4096];
                int bytesRead;
                while ((bytesRead = stream.Read(fileBytes, 0, fileBytes.Length)) > 0) {
                    sha1.TransformBlock(fileBytes, 0, bytesRead, fileBytes, 0);
                }
                sha1.TransformFinalBlock(fileBytes, 0, 0);
                hash = BitConverter.ToString(sha1.Hash).Replace("-", "").ToLower();
            }
            catch (Exception ex) {
                Logger.WriteLine($"Error retrieving sha1 file hash: {ex.Message}");
            }
            return hash;
        }

        static async Task ProcessContentStream(Stream contentStream, long? totalBytes, string savePath) {
            long totalDownloaded = 0;
            byte[] buffer = new byte[8192];
            int bytesRead;

            using (FileStream fileStream = new FileStream(savePath, FileMode.Create, FileAccess.Write, FileShare.None, 8192, true)) {
                while ((bytesRead = await contentStream.ReadAsync(buffer, 0, buffer.Length)) > 0) {
                    await fileStream.WriteAsync(buffer, 0, bytesRead);
                    totalDownloaded += bytesRead;

                    if (totalBytes.HasValue) {
                        int progressPercentage = (int)((totalDownloaded * 100) / totalBytes.Value);
                        WebInterface.DisplayToast("Nvidia", "Nvidia Audio SDK", "Downloading", "none", progressPercentage, 100);
                    }
                }
            }
        }
    }
}