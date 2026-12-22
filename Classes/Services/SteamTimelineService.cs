#if !WINDOWS
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RePlays.Services {
    /// <summary>
    /// Turns what a game marked on its Steam Timeline (through Steamworks' ISteamTimeline) into
    /// bookmarks. Steam keeps a timeline of every game it runs, with its recorder on or off, in a
    /// file that it writes to while the game runs.
    /// </summary>
    public static class SteamTimelineService {
        public static void AddBookmarks(uint appId, DateTime recordingStart) {
            if (appId == 0) return;
            try {
                // one Steam folder is often a link to another
                HashSet<string> seen = [];
                foreach (var root in LinuxService.GetSteamRoots()) {
                    var userdata = Path.Join(root, "userdata");
                    if (!Directory.Exists(userdata)) continue;
                    foreach (var user in Directory.GetDirectories(userdata)) {
                        var timelines = Path.Join(user, "gamerecordings", "timelines");
                        if (!Directory.Exists(timelines)) continue;
                        foreach (var file in Directory.GetFiles(timelines, $"timeline_{appId}*.json")) {
                            // the app id is followed by when the timeline began
                            if (!Regex.IsMatch(Path.GetFileName(file), $@"^timeline_{appId}\d{{8}}_\d{{6}}\.json$")) continue;
                            if (File.GetLastWriteTime(file) < recordingStart.AddSeconds(-5)) continue;
                            if (seen.Add(Path.GetFileName(user) + "/" + Path.GetFileName(file))) Read(file, recordingStart);
                        }
                    }
                }
            }
            catch (Exception e) {
                Logger.WriteLine($"Could not read the Steam timeline of app {appId}: {e.Message}");
            }
        }

        static void Read(string file, DateTime recordingStart) {
            using var timeline = JsonDocument.Parse(File.ReadAllText(file));
            if (!timeline.RootElement.TryGetProperty("entries", out var entries)) return;
            long began = Number(timeline.RootElement, "daterecorded");
            foreach (var entry in entries.EnumerateArray()) {
                string kind = Text(entry, "type");
                // the rest describe the game's state, or what Steam itself did
                if (kind is not ("event" or "usermarker" or "achievement")) continue;
                var when = DateTimeOffset.FromUnixTimeMilliseconds(began * 1000 + Number(entry, "time")).LocalDateTime;
                double time = (when - recordingStart).TotalSeconds;
                if (time < 0) continue;
                BookmarkService.AddTimed(new Bookmark {
                    type = kind == "usermarker" ? Bookmark.BookmarkType.Manual
                        : Text(entry, "icon") == "steam_death" ? Bookmark.BookmarkType.Death
                        : Bookmark.BookmarkType.Event,
                    time = time,
                    title = Text(entry, "title") ?? Text(entry, "description"),
                });
            }
        }

        static string Text(JsonElement element, string name) {
            return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }

        // Steam writes its numbers as text
        static long Number(JsonElement element, string name) {
            if (!element.TryGetProperty(name, out var value)) return 0;
            if (value.ValueKind == JsonValueKind.Number) return value.GetInt64();
            return long.TryParse(value.GetString(), out long number) ? number : 0;
        }
    }
}
#endif
