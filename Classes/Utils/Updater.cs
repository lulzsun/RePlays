using RePlays.Services;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Velopack;
using Velopack.Locators;
using Velopack.Logging;
using Velopack.Sources;
using static RePlays.Utils.Functions;

namespace RePlays.Utils {
    internal sealed class Updater {
#if WINDOWS
        public static string currentVersion = "?";
#else
        // velopack only knows the version of an install it made, which a flatpak is not.
        // the publish writes the version next to the executable instead
        public static string currentVersion = ReadVersionFile();

        static string ReadVersionFile() {
            try { return File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "version.txt")).Trim(); }
            catch { return "?"; }
        }
#endif
        public static string latestVersion = "Offline";
        public static bool applyingUpdate { get; internal set; }
        // the release channel this build was made for (UpdateChannel property in RePlays.csproj)
#if NIGHTLY
        public const string BuildChannel = "Nightly";
#else
        public const string BuildChannel = "Stable";
#endif
        // set by the velopack first run hook: this launch is the first after a setup ran
        public static bool firstRunAfterSetup;
        // the manager of the most recent update check, kept so a restart can install the update it downloaded
        static UpdateManager manager;

        static UpdateManager CreateManager() {
            // for testing a build before it is released: a folder holding the output of a release
            // build (releases.win.json and the packages) can be used as the update feed instead
            var localFeed = Environment.GetEnvironmentVariable("REPLAYS_UPDATE_FEED");
            if (!string.IsNullOrWhiteSpace(localFeed)) {
                Logger.WriteLine($"Using local update feed {localFeed}");
                return new UpdateManager(localFeed);
            }
            // releases are read through the github api. every recent release that carries a
            // releases.win.json feed is merged into one list (prereleases included on the nightly
            // channel), so the highest version across the stable and nightly releases wins
            bool nightly = SettingsService.Settings.generalSettings.updateChannel != "stable";
            return new UpdateManager(new GithubSource("https://github.com/lulzsun/RePlays", null, nightly));
        }

        // true while running from an install that squirrel laid out (an app-x.y.z folder instead of
        // current). such an install is migrated to the velopack layout by "Update.exe start", which
        // is what the launcher stub and shortcuts run, so this only lasts until the next relaunch
        public static bool IsSquirrelLayout() {
            var folder = Path.GetFileName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
            return folder.StartsWith("app-", StringComparison.OrdinalIgnoreCase);
        }

        // running a setup is a deliberate choice of channel: a nightly setup installs a version
        // that no stable release reaches for a long time, so left on the stable channel (the
        // default of a fresh install, or whatever a reinstall finds in the settings) it would
        // never update again. so the first launch after a setup puts the update channel on the
        // channel of the installed build. updates do not run this, a channel picked in the
        // settings survives them
        public static void ApplyBuildChannel() {
            if (!firstRunAfterSetup) return;
            var settings = SettingsService.Settings.generalSettings;
            if (string.Equals(settings.updateChannel, BuildChannel, StringComparison.OrdinalIgnoreCase)) return;
            Logger.WriteLine($"First run after the setup of a {BuildChannel} build, switching the update channel from {settings.updateChannel} to {BuildChannel}");
            settings.updateChannel = BuildChannel;
        }

        public static async void CheckForUpdates(bool forceUpdate = false) {
            if (applyingUpdate) {
                Logger.WriteLine($"Currently in the middle of applying an update. Cannot check for updates.");
                return;
            }
#if !WINDOWS
            await CheckFlatpak(forceUpdate);
            return;
#else
            try {
                if (forceUpdate) WebInterface.DisplayToast("CheckUpdateProgress", "Checking for updates", "Update", "none", (long)40, (long)100);

                manager = CreateManager();
                if (!manager.IsInstalled) {
                    // running from a build folder rather than an installed copy, there is nothing to update
                    Logger.WriteLine("RePlays is not installed, skipping the update check.");
                    if (forceUpdate) WebInterface.DestroyToast("CheckUpdateProgress");
                    return;
                }
                currentVersion = manager.CurrentVersion.ToString();
                Logger.Version = $"[v{currentVersion}]";

                if (forceUpdate) WebInterface.DisplayToast("CheckUpdateProgress", "Checking for updates", "Update", "none", (long)70, (long)100);

                var updateInfo = await manager.CheckForUpdatesAsync();
                if (forceUpdate) {
                    WebInterface.DisplayToast("CheckUpdateProgress", "Checking for updates", "Update", "none", (long)100, (long)100);
                    await Task.Delay(500);
                    WebInterface.DestroyToast("CheckUpdateProgress");
                }
                // null means there is nothing newer than the installed version
                latestVersion = updateInfo?.TargetFullRelease.Version.ToString() ?? currentVersion;
                SettingsService.SaveSettings();
                WebInterface.UpdateSettings();
                if (SettingsService.Settings.generalSettings.update == "none") return;

                if (updateInfo == null) {
                    Logger.WriteLine($"Found no updates higher than current version {currentVersion}");
                    return;
                }
                if (SettingsService.Settings.generalSettings.update != "automatic" && !forceUpdate) {
                    WebInterface.DisplayToast("ManualUpdate", "New version available!", "Update", "info");
                    return;
                }

                Logger.WriteLine($"New version found! Preparing to download version {updateInfo.TargetFullRelease.Version} from {currentVersion}");
                WebInterface.DestroyToast("ManualUpdate");
                applyingUpdate = true;
                await manager.DownloadUpdatesAsync(updateInfo, (progressValue) => {
                    try {
                        WebInterface.DisplayToast("UpdateProgress", "Downloading update", "Updating", "none", (long)progressValue, (long)100);
                    }
                    catch (Exception exception) {
                        // reporting progress must never abort the update itself, otherwise the
                        // release gets downloaded but the user is never asked to restart
                        Logger.WriteLine($"Failed to display update progress: {exception.Message}");
                    }
                });
                WebInterface.DestroyToast("UpdateProgress");
                applyingUpdate = false;
                // velopack installs a downloaded package while RePlays is not running, so the
                // update only takes effect once the user restarts (see Restart below)
                Logger.WriteLine($"Update to version {updateInfo.TargetFullRelease.Version} downloaded, it will be installed on the next restart");
                WebInterface.DisplayModal("New update downloaded! Click Confirm to restart and complete the update.", "Update", "update", "/restart");
            }
            catch (Exception exception) {
                Logger.WriteLine("Error: Issue fetching update releases: " + exception.ToString());
                // otherwise the progress toast is stuck on screen (and replayed on every
                // interface reload) with no way for the user to dismiss it
                WebInterface.DestroyToast("UpdateProgress");
                if (forceUpdate) {
                    WebInterface.DestroyToast("CheckUpdateProgress");
                    WebInterface.DisplayModal("Failed to check for update. More information written to logs.", "Error", "warning");
                }
            }
            applyingUpdate = false;
#endif
        }

#if !WINDOWS
        // what the nightly job publishes next to the flatpak repository, so this is the version
        // a `flatpak update` installs
        const string flatpakVersionUrl = "https://lulzsun.github.io/RePlays/flatpak/version.txt";
        const string releasesUrl = "https://api.github.com/repos/lulzsun/RePlays/releases?per_page=20";

        // an update that flatpak installed, which a restart puts to use
        static bool flatpakUpdated;

        // the check is RePlays's own, the install is flatpak's, asked for through its portal
        static async Task CheckFlatpak(bool forceUpdate) {
            try {
                if (forceUpdate) WebInterface.DisplayToast("CheckUpdateProgress", "Checking for updates", "Update", "none", (long)40, (long)100);
                using var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                client.DefaultRequestHeaders.UserAgent.ParseAdd("RePlays");

                Version latest = null;
                try {
                    Version.TryParse((await client.GetStringAsync(flatpakVersionUrl)).Trim(), out latest);
                }
                catch (Exception exception) {
                    Logger.WriteLine($"Could not read the version of the flatpak repository: {exception.Message}");
                }
                // the releases carry the flatpak as RePlays-x.y.z.flatpak
                latest ??= await LatestFlatpakRelease(client);

                if (forceUpdate) WebInterface.DestroyToast("CheckUpdateProgress");
                if (latest == null) {
                    if (forceUpdate) WebInterface.DisplayModal("Failed to check for update. More information written to logs.", "Error", "warning");
                    return;
                }
                latestVersion = latest.ToString();
                WebInterface.UpdateSettings();
                if (!Version.TryParse(currentVersion, out var current) || latest <= current) {
                    Logger.WriteLine($"Found no updates higher than current version {currentVersion}");
                    return;
                }
                Logger.WriteLine($"Version {latestVersion} is available, current version is {currentVersion}");
                if (SettingsService.Settings.generalSettings.update == "none" && !forceUpdate) return;
                if (SettingsService.Settings.generalSettings.update != "automatic" && !forceUpdate) {
                    WebInterface.DisplayToast("ManualUpdate", "New version available!", "Update", "info");
                    return;
                }
                if (!FlatpakPortal.IsFlatpak) {
                    if (forceUpdate) WebInterface.DisplayModal($"Version {latestVersion} is available, but this copy of RePlays is not a flatpak and cannot update itself.", "Update", "info");
                    return;
                }

                WebInterface.DestroyToast("ManualUpdate");
                applyingUpdate = true;
                try {
                    flatpakUpdated |= await FlatpakPortal.Update(progressValue => {
                        try { WebInterface.DisplayToast("UpdateProgress", "Downloading update", "Updating", "none", (long)progressValue, (long)100); }
                        catch (Exception exception) { Logger.WriteLine($"Failed to display update progress: {exception.Message}"); }
                    });
                }
                catch (Exception exception) {
                    // most likely nothing could ask the user for the permission, as in a gamescope session
                    Logger.WriteLine($"Flatpak could not update RePlays: {exception.Message}");
                    WebInterface.DestroyToast("UpdateProgress");
                    if (forceUpdate) WebInterface.DisplayModal($"Version {latestVersion} is available, but RePlays could not install it ({exception.Message}). Update it with your software centre or `flatpak update`.", "Update", "warning");
                    else WebInterface.DisplayToast("ManualUpdate", "New version available!", "Update", "info");
                    return;
                }
                finally {
                    applyingUpdate = false;
                }
                WebInterface.DestroyToast("UpdateProgress");
                if (!flatpakUpdated) {
                    Logger.WriteLine("Flatpak found nothing to update");
                    return;
                }
                Logger.WriteLine($"Update to version {latestVersion} installed, it is used from the next restart");
                WebInterface.DisplayModal("New update downloaded! Click Confirm to restart and complete the update.", "Update", "update", "/restart");
            }
            catch (Exception exception) {
                Logger.WriteLine("Error: Issue fetching update releases: " + exception.ToString());
                if (forceUpdate) {
                    WebInterface.DestroyToast("CheckUpdateProgress");
                    WebInterface.DisplayModal("Failed to check for update. More information written to logs.", "Error", "warning");
                }
            }
        }

        static async Task<Version> LatestFlatpakRelease(System.Net.Http.HttpClient client) {
            Version latest = null;
            using var releases = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync(releasesUrl));
            foreach (var release in releases.RootElement.EnumerateArray()) {
                foreach (var asset in release.GetProperty("assets").EnumerateArray()) {
                    var name = asset.GetProperty("name").GetString() ?? "";
                    if (!name.StartsWith("RePlays-") || !name.EndsWith(".flatpak")) continue;
                    if (Version.TryParse(name["RePlays-".Length..^".flatpak".Length], out var version) && (latest == null || version > latest)) latest = version;
                }
            }
            return latest;
        }
#endif

        // restarts RePlays, installing a downloaded update on the way if there is one waiting
        public static void Restart() {
            try {
#if !WINDOWS
                var arguments = Functions.GetProgramArgs() ?? [];
                // delayed a moment so this instance is gone by the time the new one starts
                string[] command = ["/bin/sh", "-c", "sleep 1; exec \"$0\" \"$@\"", FlatpakPortal.IsFlatpak ? "/app/bin/replays" : Environment.ProcessPath, .. arguments];
                if (FlatpakPortal.IsFlatpak) {
                    // only the portal can start the version an update installed
                    Logger.WriteLine(flatpakUpdated ? "Restarting into the installed update" : "Restarting RePlays");
                    FlatpakPortal.Spawn(command).GetAwaiter().GetResult();
                }
                else {
                    var start = new ProcessStartInfo { FileName = command[0], UseShellExecute = false };
                    foreach (var argument in command[1..]) start.ArgumentList.Add(argument);
                    Process.Start(start);
                }
#else
                manager ??= CreateManager();
                if (manager.IsInstalled && IsSquirrelLayout()) {
                    // "Update.exe start" performs the one time migration to the velopack layout,
                    // installs whatever full package is waiting in the packages folder (a newer
                    // one if an update was downloaded) and then launches the migrated RePlays
                    Logger.WriteLine("Restarting RePlays through Update.exe to migrate the install");
                    Process.Start(new ProcessStartInfo {
                        FileName = VelopackLocator.Current.UpdateExePath,
                        Arguments = $"start --waitPid {Environment.ProcessId}",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                }
                else if (manager.IsInstalled && manager.IsUpdatePendingRestart) {
                    Logger.WriteLine("Restarting to install the downloaded update");
                    // Update.exe waits for this process to exit, installs the update and relaunches RePlays
                    manager.WaitExitThenApplyUpdates(manager.UpdatePendingRestart);
                }
                else {
                    // plain relaunch of this executable, delayed a moment so the single instance
                    // mutex of this process is gone by the time the new one starts
                    Process.Start(new ProcessStartInfo {
                        FileName = "cmd.exe",
                        Arguments = $"/C timeout /t 1 & start \"\" \"{Environment.ProcessPath}\"",
                        UseShellExecute = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    });
                }
#endif
            }
            catch (Exception exception) {
                // better to keep the current instance running than to exit without a replacement
                Logger.WriteLine("Error: Failed to restart RePlays: " + exception.ToString());
                return;
            }
            Process.GetCurrentProcess().Kill(); // this is not a clean exit, need to look into why we can't cleanly exit
        }

        // finishes cleaning up an install that was migrated from clowd.squirrel, once RePlays
        // runs from the current folder of the velopack layout:
        // - squirrel placed a launcher stub for every executable in the package next to Update.exe
        //   (issue #192). nothing but Update.exe and the RePlays.exe launcher belongs in the root of
        //   a velopack install, so every other executable there is a leftover stub
        // - the migration deletes the old app-x.y.z folders, but the one of the version that was
        //   running can still be locked by its exiting child processes at that moment, so that
        //   is retried here on every launch until it is gone
        public static void RemoveSquirrelLeftovers() {
            try {
                var root = VelopackLocator.Current.RootAppDir;
                if (root == null) return;
                var folder = Path.GetFileName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
                if (!folder.Equals("current", StringComparison.OrdinalIgnoreCase)) return;
                foreach (var file in Directory.EnumerateFiles(root, "*.exe")) {
                    var name = Path.GetFileName(file);
                    if (name.Equals("Update.exe", StringComparison.OrdinalIgnoreCase)) continue;
                    if (name.Equals("RePlays.exe", StringComparison.OrdinalIgnoreCase)) continue;
                    File.Delete(file);
                    Logger.WriteLine($"Removed leftover squirrel launcher stub: {name}");
                }
                foreach (var directory in Directory.EnumerateDirectories(root, "app-*")) {
                    try {
                        Directory.Delete(directory, true);
                        Logger.WriteLine($"Removed leftover squirrel version folder: {Path.GetFileName(directory)}");
                    }
                    catch (Exception exception) {
                        Logger.WriteLine($"Could not remove leftover squirrel version folder {Path.GetFileName(directory)} yet: {exception.Message}");
                    }
                }
            }
            catch (Exception exception) {
                Logger.WriteLine("Failed to clean up squirrel leftovers: " + exception.Message);
            }
        }
    }

    // forwards velopack's own log output into the RePlays log, so install and update problems
    // show up in the log users already send along with their reports
    internal sealed class VelopackLogger : IVelopackLogger {
        public void Log(VelopackLogLevel logLevel, string? message, Exception? exception) {
            if (logLevel < VelopackLogLevel.Information) return;
            Logger.WriteLine($"[velopack] {logLevel}: {message}{(exception != null ? Environment.NewLine + exception : "")}");
        }
    }
}
