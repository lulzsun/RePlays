using RePlays.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace RePlays.Utils {
    /// <summary> A commit of the changelog. The kind is the prefix of its message: feat, fix, perf... </summary>
    public record ChangelogEntry(string commit, string date, string kind, string text);

    /// <summary>
    ///  The changelog the release workflows bundle with a build (see .github/scripts/changelog.sh):
    ///  every commit since the last stable release, newest first, so the first one is this build.
    /// </summary>
    public static partial class Changelog {
        // the commits shown at most, of a list that grows until the next stable release
        const int limit = 150;

        [GeneratedRegex(@"^- ([0-9a-f]{7,40}) (?:(\w+)(?:\([^)]*\))?!?: )?(.+)$")]
        private static partial Regex EntryPattern();

        static readonly Lazy<List<ChangelogEntry>> entries = new(Read);

        static List<ChangelogEntry> Read() {
            var list = new List<ChangelogEntry>();
            try {
                var path = Path.Join(AppContext.BaseDirectory, "changelog.md");
                if (!File.Exists(path)) return list;
                var date = "";
                foreach (var line in File.ReadLines(path)) {
                    if (line.StartsWith("## ")) date = line[3..].Trim();
                    else if (EntryPattern().Match(line.TrimEnd()) is { Success: true } match) {
                        var text = match.Groups[3].Value;
                        list.Add(new ChangelogEntry(match.Groups[1].Value, date, match.Groups[2].Value, char.ToUpper(text[0]) + text[1..]));
                    }
                }
            }
            catch (Exception exception) {
                Logger.WriteLine($"Could not read the changelog: {exception.Message}");
            }
            return list;
        }

        /// <summary> Whether this build came with a changelog. One made by hand has none. </summary>
        public static bool Available => entries.Value.Count > 0;

        // what a user would notice
        static bool Notable(ChangelogEntry entry) => entry.kind is "feat" or "fix" or "perf";

        // a commit is abbreviated to as many digits as tell it apart, which grows with the repository
        static bool Same(string a, string b) => a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase);

        /// <summary> Everything of note in the changelog. </summary>
        public static List<ChangelogEntry> All() => entries.Value.Where(Notable).Take(limit).ToList();

        /// <summary>
        ///  What is of note since the build whose changelog the user last saw, however many builds
        ///  were skipped in between. All of it when that build is from before the changelog starts.
        /// </summary>
        public static List<ChangelogEntry> Unseen() {
            var seen = SettingsService.Settings.generalSettings.changelogSeen;
            if (string.IsNullOrEmpty(seen)) return [];
            return entries.Value.TakeWhile(entry => !Same(entry.commit, seen)).Where(Notable).Take(limit).ToList();
        }

        /// <summary> Takes the changelog as seen up to this build. </summary>
        public static void MarkSeen() {
            if (!Available) return;
            var settings = SettingsService.Settings.generalSettings;
            if (settings.changelogSeen == entries.Value[0].commit) return;
            settings.changelogSeen = entries.Value[0].commit;
            SettingsService.SaveSettings();
        }

        /// <summary>
        ///  Run once the settings are loaded: brings up what is new when this is the first launch
        ///  of an update. An install that has not seen a changelog yet, a new one above all, only
        ///  takes note of its build.
        /// </summary>
        public static void NoticeUpdate() {
            if (!Available) return;
            var unseen = Unseen();
            // also when the update holds nothing of note. otherwise it is the modal that does, once it is closed
            if (unseen.Count == 0) MarkSeen();
            else WebInterface.DisplayChangelog(unseen, true);
        }
    }
}
