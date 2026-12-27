using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RePlays.Services {
    /// <summary>
    /// Copies the screenshots Steam takes (F12, or Steam + R1 on a handheld) next to the game's
    /// videos, while RePlays runs and unless the setting for it is off. Steam keeps them by user
    /// and app, as userdata/(user)/760/remote/(app id)/screenshots/(name).jpg.
    /// </summary>
    public static class SteamScreenshotService {
        // by the folder watched
        static readonly Dictionary<string, FileSystemWatcher> watchers = new(StringComparer.OrdinalIgnoreCase);
        // "app id/file name" of what was taken in: a file is reported more than once, and on
        // Linux Steam's folder is reached by more than one path
        static readonly HashSet<string> imported = new(StringComparer.OrdinalIgnoreCase);
        static Timer timer;

        public static void Start() {
            // looked for again now and then: Steam may be installed later, and makes a user's
            // folder for screenshots with their first one
            timer = new Timer(_ => Watch(), null, 0, 60000);
        }

        static IEnumerable<string> SteamRoots() {
#if WINDOWS
            string path = null;
            try {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
                path = key?.GetValue("SteamPath") as string;
            }
            catch (Exception) {
                // the usual place will do
            }
            if (!string.IsNullOrEmpty(path)) yield return Path.GetFullPath(path);
            yield return @"C:\Program Files (x86)\Steam";
#else
            foreach (var root in LinuxService.GetSteamRoots()) yield return root;
#endif
        }

        static void Watch() {
            try {
                foreach (var root in SteamRoots()) {
                    var userdata = Path.Join(root, "userdata");
                    if (!Directory.Exists(userdata)) continue;
                    foreach (var user in Directory.GetDirectories(userdata)) {
                        var folder = Path.Join(user, "760", "remote");
                        lock (watchers) {
                            if (watchers.ContainsKey(folder) || !Directory.Exists(folder)) continue;
                            // the apps' folders in it come and go, so it is watched whole
                            var watcher = new FileSystemWatcher(folder, "*.jpg") {
                                IncludeSubdirectories = true,
                                NotifyFilter = NotifyFilters.FileName,
                            };
                            watcher.Created += (_, file) => Found(file.FullPath);
                            watcher.Renamed += (_, file) => Found(file.FullPath);
                            watcher.EnableRaisingEvents = true;
                            watchers[folder] = watcher;
                            Logger.WriteLine($"Watching for Steam screenshots in {folder}");
                        }
                    }
                }
            }
            catch (Exception e) {
                Logger.WriteLine($"Could not watch for Steam screenshots: {e.Message}");
            }
        }

        static void Found(string file) {
            if (!SettingsService.Settings.storageSettings.importSteamScreenshots) return;
            // (app id)/screenshots/(name).jpg, and not the small copy in screenshots/thumbnails
            var folder = Path.GetDirectoryName(file);
            if (!string.Equals(Path.GetFileName(folder), "screenshots", StringComparison.OrdinalIgnoreCase)) return;
            if (!uint.TryParse(Path.GetFileName(Path.GetDirectoryName(folder)), out uint appId)) return;
            lock (imported) {
                if (!imported.Add(appId + "/" + Path.GetFileName(file))) return;
            }
            Task.Run(async () => {
                try {
                    if (!await Written(file)) {
                        Logger.WriteLine($"Steam screenshot {file} was not there to copy");
                        return;
                    }
                    await ScreenshotService.Import(file, GameTitle(appId));
                }
                catch (Exception e) {
                    Logger.WriteLine($"Could not import Steam screenshot {file}: {e.Message}");
                }
            });
        }

        // whether Steam is done writing the file: it is reported as soon as it is there
        static async Task<bool> Written(string file) {
            long size = -1;
            for (int attempt = 0; attempt < 40; attempt++) {
                await Task.Delay(250);
                try {
                    using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (stream.Length > 0 && stream.Length == size) return true;
                    size = stream.Length;
                }
                catch (IOException) {
                    // still being written, or gone again
                }
            }
            return false;
        }

        // The folder its videos are in, where that can be told: the title RePlays has the game
        // under, else Steam's name for it.
        static string GameTitle(uint appId) {
            var session = RecordingService.GetCurrentSession();
            if (session.SteamAppId == appId) return session.GameTitle;
            // a game from outside Steam has an id of Steam's making, and no name there
            return AppName(appId) ?? (RecordingService.IsRecording ? session.GameTitle : "Steam Screenshots");
        }

        // from the app's manifest in one of Steam's libraries
        static string AppName(uint appId) {
            try {
                HashSet<string> libraries = new(StringComparer.OrdinalIgnoreCase);
                foreach (var root in SteamRoots()) {
                    var steamApps = Path.Join(root, "steamapps");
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
    }
}
