using RePlays.Services;
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RePlays.Integrations {
    // Deadlock does not have GSI (Game State Integration) yet, unlike CS2. The only
    // window into game state is console.log, which is written when the game is
    // launched with the "-condebug" Steam launch option. This is the same approach
    // used by https://github.com/Jelloge/Deadlock-Rich-Presence - regex patterns and
    // state-machine logic below are ported from that project's config.json /
    // console_log.py, tracking game phase (for in-game/not-in-game detection) and
    // the player's current hero. Party/match-mode tracking was stripped out since
    // it's not needed for either of those.
    internal class DeadlockIntegration : Integration {

        private enum GamePhase {
            NotRunning,
            MainMenu,
            Hideout,
            InQueue,
            MatchIntro,
            InMatch,
            PostMatch,
            Spectating
        }

        private class GameState {
            public GamePhase Phase = GamePhase.NotRunning;
            public string MapName;
            public string ServerAddress;
            public bool IsLoopback;
            public DateTime? MatchStartTime;
            public DateTime? QueueStartTime;
            public int? GameStateId;
            public string HeroKey; // internal codename, e.g. "abrams", "wraith"
            public bool IsTransformed; // Silver's wolf form

            // What we actually care about: is the player in a live match (or
            // spectating one from within), as opposed to menu/hideout/queue.
            public bool IsInGame =>
                Phase == GamePhase.MatchIntro ||
                Phase == GamePhase.InMatch ||
                Phase == GamePhase.Spectating;

            public void EnterMainMenu() {
                Phase = GamePhase.MainMenu;
                ClearMatch();
            }

            public void EnterHideout() {
                Phase = GamePhase.Hideout;
                ClearMatch();
                IsLoopback = true;
            }

            public void EnterQueue() {
                Phase = GamePhase.InQueue;
                QueueStartTime = DateTime.Now;
            }

            public void LeaveQueue() {
                QueueStartTime = null;
                EnterHideout();
            }

            public void EnterSpectating() {
                Phase = GamePhase.Spectating;
                HeroKey = null;
                IsTransformed = false;
                MatchStartTime = null;
                QueueStartTime = null;
            }

            public void EnterMatchIntro() {
                Phase = GamePhase.MatchIntro;
                GameStateId = 4;
            }

            public void StartMatch() {
                Phase = GamePhase.InMatch;
                if (MatchStartTime == null) {
                    MatchStartTime = DateTime.Now;
                }
                QueueStartTime = null;
                GameStateId = 5;
            }

            public void EndMatch() {
                Phase = GamePhase.PostMatch;
                MatchStartTime = null;
                GameStateId = 6;
            }

            // No hero-name database here (unlike the reference project's HeroDataStore,
            // which fetches hero list from deadlock-api.com), so this uses the same
            // "no store" fallback it does: strip exactly one trailing "_xxx" segment
            // if present. Handles VMDL variant folder names like "mirage_v2" -> "mirage".
            // Legitimate hero keys are almost always single words after the "hero_"
            // prefix is stripped, so this rarely misfires.
            public void SetHero(string heroKey) {
                string normalized = heroKey;
                int lastUnderscore = normalized.LastIndexOf('_');
                if (lastUnderscore > 0) {
                    normalized = normalized.Substring(0, lastUnderscore);
                }

                if (normalized != HeroKey) {
                    HeroKey = normalized;
                    IsTransformed = false; // reset form on hero change
                }
            }

            public void ConnectToServer(string address) {
                ServerAddress = address;
                IsLoopback = address.IndexOf("loopback", StringComparison.OrdinalIgnoreCase) >= 0;
            }

            public void ClearMatch() {
                MatchStartTime = null;
                ServerAddress = null;
                MapName = null;
                GameStateId = null;
                IsTransformed = false;
            }

            public void Reset() {
                ClearMatch();
                Phase = GamePhase.NotRunning;
                HeroKey = null;
                QueueStartTime = null;
                IsLoopback = false;
            }
        }

        // Ported verbatim from Jelloge/Deadlock-Rich-Presence's config.json "log_patterns".
        // (Party-only patterns like "bot_init", "player_info", "local_account_id", and
        // "hideout_lobby_state" were dropped - they only affect match-mode classification
        // and party size, not in-game/not-in-game state or hero.)
        private static readonly Dictionary<string, Regex> Patterns = new Dictionary<string, Regex> {
            // Two variants: the hideout/sandbox embedded server logs "ChangeGameState:",
            // while the client in a dedicated-server match logs "OnGameStateChanged:".
            ["change_game_state"] = new Regex(@"(?:ChangeGameState|OnGameStateChanged):\s+(\w+)\s+\((\d+)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            ["server_connect"] = new Regex(@"\[Client\] CL:\s+Connected to '([^']+)'", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            ["loaded_hero"] = new Regex(@"\[Server\] Loaded hero \d+/(hero_\w+)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            ["client_hero_vmdl"] = new Regex(@"VMDL Camera Pose Success!.*models/heroes(?:_wip|_staging)?/(\w+)/", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            ["silver_wolf_form_on"] = new Regex(@"werewolf_transform\.vmdl", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            ["silver_wolf_form_off"] = new Regex(@"werewolf\.vmdl", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            ["server_disconnect"] = new Regex(@"\[Client\] Disconnecting from server:\s+(\S+)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            ["server_shutdown"] = new Regex(@"\[Server\] SV:\s+Server shutting down:\s+(\S+)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            ["map_created_physics"] = new Regex(@"\[Client\] Created physics for\s+([^\s]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            ["map_info"] = new Regex("\\[Client\\] Map:\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            ["host_activate"] = new Regex(@"\[HostStateManager\] Host activate:.*\(([^)]+)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            ["app_shutdown"] = new Regex(@"Dispatching EventAppShutdown_t", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            ["source2_shutdown"] = new Regex(@"Source2Shutdown", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            ["precaching_heroes"] = new Regex(@"Precaching (\d+) heroes in CCitadelGameRules", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            ["loop_mode_menu"] = new Regex(@"LoopMode:\s*menu", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            ["lobby_created"] = new Regex(@"Lobby\s+(\d+)\s+for\s+Match\s+(\d+)\s+created", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            ["lobby_destroyed"] = new Regex(@"Lobby\s+\d+\s+for\s+Match\s+\d+\s+destroyed", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            ["spectate_broadcast"] = new Regex(@"Playing Broadcast", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            ["mm_start"] = new Regex(@"\[GCClient\] Send msg 9010 \(k_EMsgClientToGCStartMatchmaking\)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            ["mm_stop"] = new Regex(@"\[GCClient\] Send msg 9012 \(k_EMsgClientToGCStopMatchmaking\)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            // Death notice, e.g. "Killer: hero_synth, Dying: hero_atlas, Number of Assisters: 1".
            // Not from the reference project - found by mining a real console.log. CAVEAT: this
            // line is only written when the game runs its embedded local server (sandbox,
            // tutorial, hideout). A real matchmade game runs on a dedicated server and the
            // client logs no kill feed at all - matchmade KDA instead comes from the
            // post-match metadata backfill (see StartMetadataBackfill / DeadlockMatchMetadata).
            ["death_notice"] = new Regex(@"Killer:\s+(\S+?),\s+Dying:\s+(\S+?),\s+Number of Assisters:\s+(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        };

        // Log lines are prefixed with e.g. "08/30 16:20:07 " (no year).
        private static readonly Regex LineTimestampPattern = new Regex(@"^(\d{2})/(\d{2})\s+(\d{2}):(\d{2}):(\d{2})\s", RegexOptions.Compiled);

        private static readonly HashSet<string> HideoutMaps = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "dl_hideout"
        };

        // Known match maps that aren't always reliably caught by change_game_state
        // alone (mirrors the "map_to_mode" keys from the reference project's config).
        private static readonly HashSet<string> KnownMatchMaps = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "street_test", "street_test_bridge", "new_player_basics", "dl_midtown"
        };

        // Matches "resync_max_bytes" in the reference project's config.json. 100 KB (its
        // hardcoded fallback) is not enough - Deadlock writes several MB per match, so a
        // small window can cut off the map_info/lobby_created lines that establish the
        // current phase when we attach to an already-running game.
        private const long ResyncMaxBytes = 10 * 1024 * 1024;
        private const int PollIntervalMs = 1000;

        // How long after a match ends before the recording is split, so the post-game
        // scoreboard (and a bit of the aftermath) stays in the match's video.
        private const int MatchEndRestartDelayMs = 2 * 60 * 1000;

        // Logs which pattern actually handled each line and every phase/hero transition.
        // Cheap enough to leave on while confirming things work; turn off once happy.
        private const bool VerboseLogging = false;

        // Dumps every single line read from console.log. Only for debugging the reader
        // itself (file paths, rotation, encoding) - a live match writes thousands of
        // lines a minute and this will flood the log file.
        private const bool VerboseRawLines = false;

        private readonly GameState state = new GameState();
        private string logPath;
        private FileStream fileStream;
        private StreamReader reader;
        private long lastSize;
        private bool hideoutLoaded;
        private bool heroWindowOpen = true;
        private CancellationTokenSource cts;
        private Task watchTask;
        private string lastHandledPattern; // set by MatchPattern, for verbose logging only
        private bool wasInGame; // last IsInGame value seen by OnStateChanged, for match-end detection
        private CancellationTokenSource restartDelayCts; // pending post-match recording split

        // Per-video stats written into the session's .metadata on recorder stop (see
        // LibObsRecorder.StopRecording), mirroring LeagueOfLegendsIntegration. Kept
        // separate from GameState because Reset() (fired by the game-exit log lines,
        // which usually arrive before the recorder stops) clears HeroKey.
        private string lastHeroKey;
        private int killCount;
        private int deathCount;
        private int assistCount;
        private bool? matchWin;
        private bool awaitingStats; // a matchmade match ended and its metadata has not landed yet

        // Matchmade-game KDA backfill. The dedicated server logs no kill feed, but once
        // the post-game screen loads, the client downloads the match's metadata (with
        // per-death game-clock times) and Steam caches it locally - so after a match
        // ends we poll the Steam http cache and turn that into bookmarks + stats while
        // the post-match recording buffer (MatchEndRestartDelayMs) is still running.
        private long currentMatchId; // from the "Lobby X for Match Y created" line; 0 = unknown
        private DateTime? matchClockStartWall; // wall time of the transition to InMatch = game clock ~0
        private DateTime? matchEndWall; // wall time of the transition to PostMatch
        private CancellationTokenSource metadataCts; // pending metadata backfill poll

        private string GetConsoleLogPath() {
            const string searchPath = "\\game\\bin\\win64\\deadlock.exe";
            const string replacePath = "\\game\\citadel\\console.log";

            var currentSession = RecordingService.GetCurrentSession();
            if (currentSession == null || string.IsNullOrEmpty(currentSession.Exe)) {
                throw new Exception("Could not get Deadlock path, Session path: " + currentSession?.Exe);
            }

            string exePath = currentSession.Exe;
            Logger.WriteLine($"Deadlock integration: exe path is '{exePath}'");

            // Case-insensitive replace - plain string.Replace is case-sensitive and will
            // silently no-op (returning exePath unchanged) if Windows gives us different
            // casing than expected, e.g. "\Game\Bin\Win64\" instead of "\game\bin\win64\".
            string logPath = Regex.Replace(exePath, Regex.Escape(searchPath), replacePath.Replace("$", "$$"), RegexOptions.IgnoreCase);

            if (string.Equals(logPath, exePath, StringComparison.Ordinal)) {
                Logger.WriteLine(
                    $"Deadlock integration: could not derive console.log path from exe path " +
                    $"(expected it to end with '{searchPath}'). Falling back to directory-relative lookup.");

                // Fallback: exe is .../game/bin/win64/project8.exe -> walk up to .../game
                // and append citadel/console.log, regardless of exact exe filename/casing.
                string win64Dir = Path.GetDirectoryName(exePath);
                string gameDir = win64Dir != null ? Directory.GetParent(win64Dir)?.Parent?.FullName : null;
                if (gameDir != null) {
                    logPath = Path.Combine(gameDir, "citadel", "console.log");
                }
                else {
                    throw new Exception($"Could not resolve Deadlock's console.log path from exe path: {exePath}");
                }
            }

            Logger.WriteLine($"Deadlock integration: resolved console.log path to '{logPath}'");
            return logPath;
        }

        public override async Task Start() {
            Logger.WriteLine("Starting Deadlock integration");

            try {
                logPath = GetConsoleLogPath();
            }
            catch (Exception ex) {
                Logger.WriteLine($"Deadlock integration could not resolve console.log path: {ex.Message}");
                return;
            }

            if (!File.Exists(logPath)) {
                Logger.WriteLine(
                    $"Deadlock console.log not found at {logPath}. Deadlock does not support GSI yet - " +
                    "add \"-condebug\" to Deadlock's Steam launch options so this file gets written.");
            }

            state.EnterMainMenu();
            hideoutLoaded = false;
            heroWindowOpen = true;
            wasInGame = false;
            cts = new CancellationTokenSource();
            watchTask = Task.Run(() => WatchLoop(cts.Token));

            await Task.CompletedTask;
        }

        private void WatchLoop(CancellationToken token) {
            while (!token.IsCancellationRequested) {
                try {
                    if (!File.Exists(logPath)) {
                        Thread.Sleep(PollIntervalMs * 3);
                        continue;
                    }

                    if (fileStream == null || IsFileRotated()) {
                        OpenLog();
                        Resync();
                    }

                    string line;
                    bool changed = false;
                    int linesRead = 0;
                    while ((line = reader.ReadLine()) != null) {
                        linesRead++;
                        line = line.Trim();
                        if (line.Length > 0) {
                            changed = ProcessLine(line, isResync: false) || changed;
                        }
                    }
                    long newLength = fileStream.Length;

                    if (VerboseRawLines && linesRead > 0) {
                        Logger.WriteLine($"[Deadlock poll] readLines={linesRead} fileLength={newLength} lastKnown={lastSize}");
                    }

                    lastSize = newLength;

                    if (changed) {
                        OnStateChanged();
                    }
                }
                catch (Exception ex) {
                    Logger.WriteLine($"Deadlock integration watch loop error: {ex.Message}");
                }

                Thread.Sleep(PollIntervalMs);
            }
        }

        private bool IsFileRotated() {
            try {
                var info = new FileInfo(logPath);
                return info.Length < lastSize;
            }
            catch {
                return true;
            }
        }

        private void OpenLog() {
            CloseLog();
            fileStream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            fileStream.Seek(0, SeekOrigin.End);
            lastSize = fileStream.Position;
            reader = new StreamReader(fileStream, Encoding.UTF8);
            Logger.WriteLine($"Opened Deadlock console.log at byte {lastSize}");
        }

        private void CloseLog() {
            reader?.Dispose();
            fileStream?.Dispose();
            reader = null;
            fileStream = null;
        }

        // Reads the tail of console.log (up to ResyncMaxBytes) so state is correct
        // even if we start watching mid-session (e.g. player already in a match).
        private void Resync() {
            try {
                var info = new FileInfo(logPath);
                long readStart = Math.Max(0, info.Length - ResyncMaxBytes);

                if (VerboseLogging) {
                    Logger.WriteLine($"[Deadlock resync] ===== BEGIN backlog replay ({info.Length - readStart} bytes) - " +
                        "lines tagged 'resync' below are historical, not live =====");
                }

                using (var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var sr = new StreamReader(fs, Encoding.UTF8)) {
                    if (readStart > 0) {
                        fs.Seek(readStart, SeekOrigin.Begin);
                        sr.ReadLine(); // discard partial line
                    }

                    string line;
                    while ((line = sr.ReadLine()) != null) {
                        line = line.Trim();
                        if (line.Length > 0) {
                            ProcessLine(line, isResync: true);
                        }
                    }
                }

                if (VerboseLogging) {
                    Logger.WriteLine("[Deadlock resync] ===== END backlog replay - everything from here on is live =====");
                }

                lastSize = info.Length;
                OnStateChanged();
            }
            catch (Exception ex) {
                Logger.WriteLine($"Deadlock integration resync error: {ex.Message}");
            }
        }

        // Returns true if this line caused a phase change. Order mirrors the
        // elif-chain in the reference project's LogWatcher._process_line.
        private bool ProcessLine(string line, bool isResync = false) {
            if (VerboseRawLines) {
                Logger.WriteLine($"[Deadlock raw:{(isResync ? "resync" : "live")}] {line}");
            }

            var oldPhase = state.Phase;
            var oldHero = state.HeroKey;
            var oldTransformed = state.IsTransformed;
            string mapLower = state.MapName != null ? state.MapName.ToLowerInvariant() : "";
            bool inHideoutMap = HideoutMaps.Contains(mapLower);

            lastHandledPattern = null;
            Match m;

            if ((m = MatchPattern("death_notice", line)) != null) {
                if (!isResync) {
                    HandleDeathNotice(m, line);
                }
            }
            else if ((m = MatchPattern("map_info", line)) != null) {
                ApplyMap(m.Groups[1].Value);
            }
            else if ((m = MatchPattern("map_created_physics", line)) != null) {
                ApplyMap(m.Groups[1].Value);
            }
            else if (MatchPattern("mm_start", line) != null) {
                if (state.Phase == GamePhase.Hideout || state.Phase == GamePhase.MainMenu) {
                    state.EnterQueue();
                }
            }
            else if (MatchPattern("mm_stop", line) != null) {
                if (state.Phase == GamePhase.InQueue) {
                    state.LeaveQueue();
                }
            }
            else if ((m = MatchPattern("lobby_created", line)) != null) {
                if (long.TryParse(m.Groups[2].Value, out long matchId) && matchId != currentMatchId) {
                    currentMatchId = matchId;
                    matchClockStartWall = null;
                    matchEndWall = null;
                    if (!isResync) {
                        Logger.WriteLine($"Deadlock match id: {matchId}");
                    }
                }
                state.MatchStartTime = DateTime.Now;
                state.QueueStartTime = null;
                PrepareMatchHeroTracking();
                if (state.Phase == GamePhase.MainMenu || state.Phase == GamePhase.Hideout || state.Phase == GamePhase.InQueue) {
                    state.EnterMatchIntro();
                }
            }
            else if (MatchPattern("lobby_destroyed", line) != null) {
                state.EndMatch();
            }
            else if (MatchPattern("spectate_broadcast", line) != null) {
                state.EnterSpectating();
                hideoutLoaded = false;
            }
            else if ((m = MatchPattern("server_connect", line)) != null) {
                string addr = m.Groups[1].Value;
                state.ConnectToServer(addr);
                bool isRealServer = addr.IndexOf("loopback", StringComparison.OrdinalIgnoreCase) < 0;
                bool wasInQueue = state.Phase == GamePhase.InQueue;

                if (isRealServer) {
                    PrepareMatchHeroTracking();
                }
                if (isRealServer && (state.Phase == GamePhase.MainMenu || state.Phase == GamePhase.Hideout || state.Phase == GamePhase.InQueue)) {
                    state.EnterMatchIntro();
                }
                if (wasInQueue && isRealServer) {
                    state.QueueStartTime = null;
                }
            }
            else if ((m = MatchPattern("loaded_hero", line)) != null) {
                // Skip during the initial hideout load - hero window isn't open yet,
                // this just avoids a spurious hero pop-in as the hideout loads.
                bool isHideout = state.Phase == GamePhase.Hideout;
                if (!(isHideout && !hideoutLoaded)) {
                    ApplyHeroSignal(m.Groups[1].Value);
                }
            }
            else if ((m = MatchPattern("client_hero_vmdl", line)) != null) {
                // Also handles Silver's wolf-form swap (same VMDL line, different model path)
                string heroNorm = m.Groups[1].Value.ToLowerInvariant();
                ApplyHeroSignal(heroNorm);
                if (state.HeroKey == "werewolf" && heroNorm == "werewolf") {
                    state.IsTransformed = line.ToLowerInvariant().Contains("werewolf_transform");
                }
            }
            else if (MatchPattern("silver_wolf_form_on", line) != null) {
                state.IsTransformed = true;
            }
            else if (MatchPattern("silver_wolf_form_off", line) != null) {
                state.IsTransformed = false;
            }
            else if ((m = MatchPattern("server_disconnect", line)) != null) {
                string reason = m.Groups[1].Value;
                if (reason.IndexOf("EXITING", StringComparison.OrdinalIgnoreCase) >= 0) {
                    OpenHeroWindow();
                    state.Reset();
                }
                else if (reason.IndexOf("LOOPDEACTIVATE", StringComparison.OrdinalIgnoreCase) >= 0) {
                    // no-op, matches upstream
                }
                else if (state.Phase == GamePhase.InMatch || state.Phase == GamePhase.MatchIntro || state.Phase == GamePhase.Spectating) {
                    state.EndMatch();
                }
            }
            else if (MatchPattern("loop_mode_menu", line) != null) {
                if (state.Phase == GamePhase.InMatch || state.Phase == GamePhase.MatchIntro || state.Phase == GamePhase.Spectating) {
                    state.EndMatch();
                }
            }
            else if ((m = MatchPattern("change_game_state", line)) != null) {
                if (state.Phase != GamePhase.Spectating && !inHideoutMap) {
                    // Match on state names only - the numeric ids differ between the two
                    // log variants (6 is PostGame in the embedded server's numbering but
                    // PreGameWait in the client's), so ids cannot be trusted.
                    string stateName = m.Groups[1].Value.ToLowerInvariant();
                    state.GameStateId = int.Parse(m.Groups[2].Value);

                    if (!hideoutLoaded) {
                        if (stateName == "matchintro") {
                            state.EnterMatchIntro();
                        }
                        else if (stateName == "gameinprogress" || stateName == "inprogress") {
                            // This line is the moment the match clock starts, and is the
                            // authoritative bookmark anchor: for a verified real match, the
                            // GameInProgress -> PostGame wall-time span equals the metadata's
                            // duration_s exactly. Overwrites the rougher map-load-derived
                            // anchor the InMatch phase transition may have set.
                            state.StartMatch();
                            matchClockStartWall = ParseLineTimestamp(line) ?? (isResync ? matchClockStartWall : DateTime.Now);
                        }
                        else if (stateName == "postgame" || stateName == "end") {
                            if (stateName == "postgame") {
                                matchEndWall = ParseLineTimestamp(line) ?? (isResync ? matchEndWall : DateTime.Now);
                            }
                            state.EndMatch();
                        }
                    }
                }
            }
            else if ((m = MatchPattern("host_activate", line)) != null) {
                string mapName = m.Groups[1].Value.ToLowerInvariant().Trim();
                if (HideoutMaps.Contains(mapName)) {
                    hideoutLoaded = true;
                }
            }
            else if ((m = MatchPattern("server_shutdown", line)) != null) {
                string reason = m.Groups[1].Value;
                if (reason.IndexOf("EXITING", StringComparison.OrdinalIgnoreCase) >= 0) {
                    OpenHeroWindow();
                    state.Reset();
                }
            }
            else if (MatchPattern("app_shutdown", line) != null || MatchPattern("source2_shutdown", line) != null) {
                OpenHeroWindow();
                state.Reset();
            }
            else if ((m = MatchPattern("precaching_heroes", line)) != null) {
                if (int.Parse(m.Groups[1].Value) > 0) {
                    hideoutLoaded = false;
                }
            }

            if (state.HeroKey != null) {
                lastHeroKey = state.HeroKey;
            }

            // Wall-clock anchors for mapping the match metadata's game-clock times onto
            // the recording. Line timestamps work for resynced lines too - they carry
            // the time the line was written, not the time we read it.
            if (state.Phase == GamePhase.InMatch && oldPhase != GamePhase.InMatch) {
                matchClockStartWall ??= ParseLineTimestamp(line) ?? (isResync ? (DateTime?)null : DateTime.Now);
            }
            if (state.Phase == GamePhase.PostMatch && oldPhase != GamePhase.PostMatch) {
                matchEndWall = ParseLineTimestamp(line) ?? (isResync ? matchEndWall : DateTime.Now);
            }

            bool changed = state.Phase != oldPhase || state.HeroKey != oldHero || state.IsTransformed != oldTransformed;

            if (VerboseLogging && lastHandledPattern != null) {
                string tag = isResync ? "resync" : "live";
                string transition = changed
                    ? $" -> {oldPhase}/{oldHero ?? "-"} => {state.Phase}/{state.HeroKey ?? "-"}"
                    : "";
                Logger.WriteLine($"[Deadlock {tag}:{lastHandledPattern}]{transition} {line}");
            }

            return changed;
        }

        private void ApplyMap(string mapName) {
            if (state.Phase == GamePhase.Spectating) {
                return;
            }

            mapName = mapName.ToLowerInvariant().Trim();
            if (string.IsNullOrEmpty(mapName) || mapName == "<empty>") {
                return;
            }

            state.MapName = mapName;

            if (HideoutMaps.Contains(mapName)) {
                state.EnterHideout();
                state.MapName = mapName;
                OpenHeroWindow();
                hideoutLoaded = false;
                return;
            }

            if (KnownMatchMaps.Contains(mapName)) {
                state.Phase = GamePhase.InMatch;
                PrepareMatchHeroTracking();
                hideoutLoaded = false;
            }
        }

        // Clear hero and reopen the window so the first in-match hero signal is
        // accepted (hero selection screen changes it, Street Brawl assigns randomly).
        private void PrepareMatchHeroTracking() {
            state.HeroKey = null;
            state.IsTransformed = false;
            heroWindowOpen = true;
        }

        private void OpenHeroWindow() {
            heroWindowOpen = true;
        }

        private void CloseHeroWindow() {
            heroWindowOpen = false;
        }

        // NOTE: unlike the reference project, this doesn't track match_mode, so it
        // can't detect Sandbox/Hero Labs to allow free hero re-swapping there like
        // upstream does. Once a hero locks in during MatchIntro/InMatch here, it
        // stays locked until the next match. Fine for "was the player playing hero X"
        // in a normal/ranked/bot match; if you record Sandbox sessions and want hero
        // swaps to update live, this is the spot to add that exception back in.
        private void ApplyHeroSignal(string heroKey) {
            string heroNorm = heroKey.ToLowerInvariant();
            if (heroNorm.StartsWith("hero_")) {
                heroNorm = heroNorm.Substring(5);
            }

            if (state.Phase == GamePhase.Spectating) {
                return;
            }

            if (state.Phase == GamePhase.MatchIntro || state.Phase == GamePhase.InMatch) {
                if (state.HeroKey != null && heroNorm != state.HeroKey) {
                    return;
                }
                if (state.HeroKey == null && !heroWindowOpen) {
                    return;
                }
            }
            else if (state.Phase == GamePhase.MainMenu || state.Phase == GamePhase.PostMatch) {
                return;
            }

            state.SetHero(heroNorm);

            if (state.Phase == GamePhase.MatchIntro || state.Phase == GamePhase.InMatch) {
                CloseHeroWindow();
            }
        }

        // Kill/death bookmarks from local-server death notices. Assist bookmarks are not
        // possible: the death notice only carries a count ("Number of Assisters: 1"), never
        // who assisted, and no other console.log line attributes assists to a player.
        private void HandleDeathNotice(Match m, string line) {
            // Only bookmark real gameplay. In the hideout the NPC heroes spar with each
            // other and generate death notices we don't care about; while spectating,
            // HeroKey is null so nothing would match anyway.
            if (state.Phase != GamePhase.InMatch && state.Phase != GamePhase.MatchIntro) {
                return;
            }
            if (state.HeroKey == null || !RecordingService.IsRecording) {
                return;
            }

            string killer = NormalizeHeroKey(m.Groups[1].Value);
            string dying = NormalizeHeroKey(m.Groups[2].Value);
            DateTime? timestamp = ParseLineTimestamp(line);

            if (dying == state.HeroKey) {
                Logger.WriteLine($"Deadlock death: killed by {killer}");
                deathCount++;
                BookmarkService.AddBookmark(new Bookmark { type = Bookmark.BookmarkType.Death }, timestamp);
            }
            else if (killer == state.HeroKey) {
                Logger.WriteLine($"Deadlock kill: killed {dying}");
                killCount++;
                BookmarkService.AddBookmark(new Bookmark { type = Bookmark.BookmarkType.Kill }, timestamp);
            }
        }

        private static string NormalizeHeroKey(string heroKey) {
            string norm = heroKey.ToLowerInvariant().TrimEnd(',');
            return norm.StartsWith("hero_") ? norm.Substring(5) : norm;
        }

        // Log lines carry "MM/dd HH:mm:ss" (no year). More accurate than DateTime.Now when
        // the 1-second poll delivers a burst of lines at once.
        private static DateTime? ParseLineTimestamp(string line) {
            Match m = LineTimestampPattern.Match(line);
            if (!m.Success) {
                return null;
            }

            try {
                var now = DateTime.Now;
                var parsed = new DateTime(now.Year,
                    int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value),
                    int.Parse(m.Groups[3].Value), int.Parse(m.Groups[4].Value), int.Parse(m.Groups[5].Value));
                // Dec 31 -> Jan 1 rollover: a "12/31" line read just after midnight
                // would otherwise be dated a year in the future.
                if (parsed > now.AddDays(1)) {
                    parsed = parsed.AddYears(-1);
                }
                return parsed;
            }
            catch {
                return null;
            }
        }

        // IMPORTANT: must return null when the pattern does not match. Regex.Match never
        // returns null in .NET - it returns a Match with Success == false - so returning it
        // directly makes every `if ((m = MatchPattern(...)) != null)` in ProcessLine's
        // else-if chain true, and the first branch swallows every line.
        private Match MatchPattern(string patternName, string line) {
            if (!Patterns.TryGetValue(patternName, out var pattern)) {
                return null;
            }

            Match match = pattern.Match(line);
            if (!match.Success) {
                return null;
            }

            lastHandledPattern = patternName;
            return match;
        }

        private void OnStateChanged() {
            Logger.WriteLine($"Deadlock state: {state.Phase} | Hero: {state.HeroKey ?? "-"} | Map: {state.MapName ?? "-"} | InGame: {state.IsInGame}");

            // Split the session video when a match ends, so each match gets its own file.
            // Guarded to the PostMatch transition specifically: on game exit (NotRunning)
            // DetectionService stops the recording itself, and restarting there would
            // create a new session file for a dying process. The split is delayed by
            // MatchEndRestartDelayMs so the post-game scoreboard stays in the match video.
            bool isInGame = state.IsInGame;
            if (wasInGame && !isInGame && state.Phase == GamePhase.PostMatch && RecordingService.IsRecording) {
                ScheduleDelayedRestart();
                StartMetadataBackfill();
            }
            else if (!wasInGame && isInGame && restartDelayCts != null) {
                // A new match is starting before the post-match buffer elapsed. Split
                // right now so the cut still lands between the two matches instead of
                // two minutes into this one.
                CancelDelayedRestart();
                if (RecordingService.IsRecording) {
                    Logger.WriteLine("Deadlock new match starting with a split pending, restarting recording now");
                    RecordingService.RestartRecording();
                }
            }
            wasInGame = isInGame;
        }

        private void ScheduleDelayedRestart() {
            CancelDelayedRestart();
            var cts = new CancellationTokenSource();
            restartDelayCts = cts;
            Logger.WriteLine($"Deadlock match ended, splitting the recording in {MatchEndRestartDelayMs / 1000}s");

            Task.Run(async () => {
                try {
                    await Task.Delay(MatchEndRestartDelayMs, cts.Token);
                }
                catch (TaskCanceledException) {
                    return;
                }

                if (restartDelayCts == cts) {
                    restartDelayCts = null;
                }
                // Recording may have stopped during the buffer (game closed, manual stop);
                // RestartRecording would refuse anyway, but don't even try.
                if (RecordingService.IsRecording) {
                    Logger.WriteLine("Deadlock post-match buffer elapsed, restarting recording to split the video");
                    RecordingService.RestartRecording();
                }
            });
        }

        private void CancelDelayedRestart() {
            restartDelayCts?.Cancel();
            restartDelayCts = null;
        }

        // Kicks off KDA recovery for the match that just ended. The Deadlock client only
        // downloads a match's metadata into the Steam http cache when its details page
        // is opened from the in-game match history - the post-game screen's data arrives
        // over the GC connection and is never cached - so this both polls briefly (in
        // case the user opens the details right away, landing stats before the recording
        // splits) and records a persistent pending entry that SweepPendingStats uses to
        // patch the saved video whenever the metadata eventually shows up.
        private void StartMetadataBackfill() {
            long matchId = currentMatchId;
            if (matchId == 0) {
                Logger.WriteLine("Deadlock match ended but no match id was captured from console.log; skipping stats backfill");
                return;
            }

            string videoPath = RecordingService.GetCurrentSession()?.VideoSavePath;
            DateTime? anchorStart = matchClockStartWall;
            DateTime? anchorEnd = matchEndWall;
            // Steam may be on another account by the time the stats arrive
            uint? accountId = DeadlockMatchMetadata.GetLocalAccountId();
            // Record which match this video holds even before any stats arrive, so
            // the association survives restarts and a lost pending entry.
            awaitingStats = true;
            if (videoPath != null) {
                Functions.UpdateMetadata(videoPath, m => {
                    m.gameHistory.matchId = matchId;
                    m.gameHistory.stats = "pending";
                });
            }
            AddPendingStat(new DeadlockPendingStat {
                MatchId = matchId,
                VideoPath = videoPath,
                AnchorStart = anchorStart,
                AnchorEnd = anchorEnd,
                AccountId = accountId,
                CreatedAt = DateTime.Now
            });

            metadataCts?.Cancel();
            var cts = new CancellationTokenSource();
            metadataCts = cts;

            // Only entries written after the match ended are considered, so an old
            // cached copy of some other match (or a stale poll of this one from a
            // previous session) can't be picked up. Small back-margin for clock skew.
            DateTime modifiedAfter = DateTime.Now.AddMinutes(-1);

            const int pollDelayMs = 5 * 1000;
            int attempts = Math.Max(1, (MatchEndRestartDelayMs - 10 * 1000) / pollDelayMs);

            Task.Run(async () => {
                Logger.WriteLine($"Deadlock: watching the Steam http cache for match {matchId} metadata");
                for (int attempt = 0; attempt < attempts && !cts.IsCancellationRequested; attempt++) {
                    try {
                        // Only the free cache path here. The salts api rarely knows a
                        // match this soon and its misses are rate limited, so those
                        // lookups are left to the sweeper, from three minutes on.
                        var info = DeadlockMatchMetadata.TryLoadFromSteamCache(matchId, modifiedAfter);
                        // the recording moved on meanwhile; the sweeper has this match
                        if (cts.IsCancellationRequested) return;
                        if (info != null) {
                            ApplyMatchMetadata(info, anchorStart, anchorEnd, accountId);
                            RemovePendingStat(matchId);
                            return;
                        }
                    }
                    catch (Exception ex) {
                        Logger.WriteLine($"Deadlock metadata backfill error: {ex.Message}");
                    }

                    try {
                        await Task.Delay(pollDelayMs, cts.Token);
                    }
                    catch (TaskCanceledException) {
                        return;
                    }
                }

                if (!cts.IsCancellationRequested) {
                    Logger.WriteLine($"Deadlock: metadata for match {matchId} is not in the Steam http cache yet. " +
                        "It appears when the match is opened in Deadlock's match history; stats will be backfilled then.");
                }
            });
        }

        // Applies stats/bookmarks to the still-running recording (the live path).
        private void ApplyMatchMetadata(DeadlockMatchInfo info, DateTime? anchorStart, DateTime? anchorEnd, uint? accountId) {
            var player = FindLocalPlayer(info, accountId);
            if (player == null) return;

            awaitingStats = false;
            killCount = player.Kills;
            deathCount = player.Deaths;
            assistCount = player.Assists;
            if (player.Team != null && info.WinningTeam != null) {
                matchWin = player.Team == info.WinningTeam;
            }
            Logger.WriteLine($"Deadlock stats from match {info.MatchId} metadata: " +
                $"{killCount}/{deathCount}/{assistCount}, hero_id {player.HeroId}, win: {matchWin?.ToString() ?? "unknown"}");

            DateTime? anchor = ResolveClockAnchor(anchorStart, anchorEnd, info);
            if (anchor == null) {
                Logger.WriteLine("Deadlock: no game-clock anchor available, skipping kill/death bookmarks (stats still recorded)");
                return;
            }

            int added = 0;
            var kdaEvents = BuildKdaEvents(info, player);
            foreach (var (gameTimeS, type) in kdaEvents) {
                DateTime timestamp = anchor.Value.AddSeconds(info.GameTimeToWallSeconds(gameTimeS));
                // Attached mid-match: events from before this recording started have
                // no place in the video
                if (!RecordingService.IsRecording || RecordingService.GetTotalRecordingTimeInSecondsWithDecimals(timestamp) < 0) {
                    continue;
                }
                BookmarkService.AddBookmark(new Bookmark { type = type }, timestamp);
                added++;
            }
            Logger.WriteLine($"Deadlock: added {added} kill/death bookmarks from match metadata ({kdaEvents.Count - added} were outside this recording)");
        }

        // The account saved when the match ended comes first; the accounts Steam knows
        // now cover entries queued without one.
        private static DeadlockMatchPlayer FindLocalPlayer(DeadlockMatchInfo info, uint? playedAs) {
            var accountIds = DeadlockMatchMetadata.GetLocalAccountIds();
            if (playedAs != null) accountIds.Insert(0, playedAs.Value);
            if (accountIds.Count == 0) {
                Logger.WriteLine("Deadlock: could not determine the local Steam account id; cannot identify the player in the match metadata");
                return null;
            }

            foreach (uint accountId in accountIds) {
                var player = info.Players.Find(p => p.AccountId == accountId);
                if (player != null) return player;
            }
            Logger.WriteLine($"Deadlock: none of this machine's {accountIds.Count} Steam accounts is among the {info.Players.Count} players of match {info.MatchId}");
            return null;
        }

        // game_time_s counts from the in-game clock's zero, so anchor that to the wall
        // clock: preferably the GameInProgress log line (verified to match duration_s
        // exactly), otherwise reconstructed backwards from match end. The game clock
        // freezes during match pauses, so the wall match length is duration_s plus all
        // pauses. When both anchors exist, log their disagreement as a sanity check.
        private static DateTime? ResolveClockAnchor(DateTime? anchorStart, DateTime? anchorEnd, DeadlockMatchInfo info) {
            int wallLengthS = info.DurationS + info.TotalPauseSeconds;
            if (info.Pauses.Count > 0) {
                Logger.WriteLine($"Deadlock: match had {info.Pauses.Count} pause(s) totalling {info.TotalPauseSeconds}s");
            }
            if (anchorStart != null && anchorEnd != null && info.DurationS > 0) {
                double drift = (anchorEnd.Value - anchorStart.Value).TotalSeconds - wallLengthS;
                Logger.WriteLine($"Deadlock metadata clock anchor drift: {drift:F1}s (wall match length vs duration_s + pauses)");
            }
            if (anchorStart != null) return anchorStart;
            if (anchorEnd != null && info.DurationS > 0) return anchorEnd.Value.AddSeconds(-wallLengthS);
            // No console.log anchors (e.g. RePlays wasn't running when the match was
            // played): the metadata's own start_time is the server match start, with
            // the game clock's zero ~48s of pregame later - accurate to a few seconds.
            if (info.StartTimeUnix > 0) {
                Logger.WriteLine("Deadlock: anchoring bookmarks to the metadata start_time (+48s pregame, ±2s)");
                return DateTimeOffset.FromUnixTimeSeconds(info.StartTimeUnix).ToLocalTime().DateTime.AddSeconds(48);
            }
            return null;
        }

        // The local player's kill/death moments in game-clock seconds, sorted
        // chronologically: their own death_details are the deaths, and any other
        // player's death credited to their slot is a kill. Assists have no moments: a death
        // names only its killer, and the assist totals come in snapshots minutes apart.
        private static List<(int gameTimeS, Bookmark.BookmarkType type)> BuildKdaEvents(DeadlockMatchInfo info, DeadlockMatchPlayer player) {
            var events = new List<(int gameTimeS, Bookmark.BookmarkType type)>();
            foreach (var death in player.DeathEvents) {
                events.Add((death.GameTimeS, Bookmark.BookmarkType.Death));
            }
            foreach (var other in info.Players) {
                if (other == player) continue;
                foreach (var death in other.DeathEvents) {
                    if (death.KillerPlayerSlot >= 0 && death.KillerPlayerSlot == player.PlayerSlot) {
                        events.Add((death.GameTimeS, Bookmark.BookmarkType.Kill));
                    }
                }
            }
            events.Sort((a, b) => a.gameTimeS.CompareTo(b.gameTimeS));
            return events;
        }

        // The wall-clock moment of the video's first frame. The file name encodes when
        // RePlays *began starting* the recording, but game capture can take tens of
        // seconds to hook, so frames only exist from later than that. The most reliable
        // anchor is the file's last write (recording stop) minus the video's duration -
        // it survives file copies, unlike creation time, which is only the fallback.
        // Candidates outside a sanity window around the file name timestamp are treated
        // as clobbered by other tools and skipped.
        private static DateTime? ResolveVideoStart(string videoPath, double durationS) {
            string baseName = Path.GetFileNameWithoutExtension(videoPath);
            DateTime nameStart = default;
            bool haveName = baseName.Length >= 19 && DateTime.TryParseExact(baseName.Substring(0, 19),
                "yyyy_MM_dd_HH_mm_ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out nameStart);
            bool Plausible(DateTime t) => !haveName ||
                (t >= nameStart.AddSeconds(-5) && t < nameStart.AddMinutes(10));

            try {
                if (durationS > 0) {
                    DateTime endBased = File.GetLastWriteTime(videoPath).AddSeconds(-durationS);
                    if (Plausible(endBased)) {
                        Logger.WriteLine($"Deadlock: video start from last write minus duration" +
                            (haveName ? $" ({(endBased - nameStart).TotalSeconds:F0}s after the file name timestamp)" : ""));
                        return endBased;
                    }
                }
                DateTime creation = File.GetCreationTime(videoPath);
                if (Plausible(creation)) {
                    Logger.WriteLine($"Deadlock: video start from file creation time" +
                        (haveName ? $" ({(creation - nameStart).TotalSeconds:F0}s after the file name timestamp)" : ""));
                    return creation;
                }
            }
            catch (Exception ex) {
                Logger.WriteLine($"Deadlock: could not read file times: {ex.Message}");
            }
            return haveName ? nameStart : (DateTime?)null;
        }

        // Patches an already-saved video's .metadata and bookmarks (the late path, once
        // the user has opened the match in Deadlock's match history).
        private static void ApplyMatchMetadataToSavedVideo(DeadlockPendingStat entry, DeadlockMatchInfo info) {
            var player = FindLocalPlayer(info, entry.AccountId);
            if (player == null) {
                MarkStatsUnavailable(entry.VideoPath);
                return;
            }

            DateTime? anchor = ResolveClockAnchor(entry.AnchorStart, entry.AnchorEnd, info);
            if (anchor == null) {
                Logger.WriteLine("Deadlock: no usable clock anchor, backfilling stats without bookmarks");
            }

            int addedBookmarks = 0;
            var metadata = Functions.UpdateMetadata(entry.VideoPath, m => {
                m.gameHistory.matchId = info.MatchId;
                m.gameHistory.stats = null;
                m.gameHistory.kills = player.Kills;
                m.gameHistory.deaths = player.Deaths;
                m.gameHistory.assists = player.Assists;
                if (player.Team != null && info.WinningTeam != null) {
                    m.gameHistory.win = player.Team == info.WinningTeam;
                }
                if (anchor == null) return;
                DateTime? videoStart = ResolveVideoStart(entry.VideoPath, m.duration);
                if (videoStart == null) {
                    Logger.WriteLine("Deadlock: no usable video start time, skipping backfilled bookmarks");
                    return;
                }
                // append, don't replace - the video may already have manual bookmarks
                foreach (var (gameTimeS, type) in BuildKdaEvents(info, player)) {
                    double videoTime = (anchor.Value.AddSeconds(info.GameTimeToWallSeconds(gameTimeS)) - videoStart.Value).TotalSeconds;
                    if (videoTime < 0 || (m.duration > 0 && videoTime > m.duration)) continue;
                    m.bookmarks.Add(new Bookmark { type = type, time = videoTime });
                    addedBookmarks++;
                }
            });
            Logger.WriteLine($"Deadlock: backfilled '{Path.GetFileName(entry.VideoPath)}' with match {info.MatchId} stats: " +
                $"{player.Kills}/{player.Deaths}/{player.Assists}, win: {metadata.gameHistory.win?.ToString() ?? "unknown"}, " +
                $"{addedBookmarks} bookmarks");

            try {
                WebInterface.UpdateVideos();
            }
            catch (Exception ex) {
                Logger.WriteLine($"Deadlock: could not refresh the video list: {ex.Message}");
            }
        }

        // Deadlock has no first-party asset CDN; deadlock-api.com's assets endpoint serves the game's
        // hero data (codenames, names, icon urls) extracted from game files. The list is fetched in
        // the background and kept in cfg for a day, so asking for an icon never waits on the
        // network: until the list is there, a hero simply has none.
        private static readonly object heroIconsLock = new object();
        private static Dictionary<string, string> heroIcons;
        private static bool heroIconsLoaded;
        private static string HeroIconsPath => Path.Combine(Functions.GetCfgFolder(), "deadlockHeroIcons.json");

        /// <summary> The url of a hero's icon, by the codename a video's metadata holds (e.g. "atlas"). </summary>
        public static string GetHeroIcon(string heroKey) {
            if (string.IsNullOrEmpty(heroKey)) return null;
            lock (heroIconsLock) {
                // once per run: take what the last run kept, and ask again if that has aged
                if (!heroIconsLoaded) {
                    heroIconsLoaded = true;
                    var stale = true;
                    try {
                        if (File.Exists(HeroIconsPath)) {
                            heroIcons = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(HeroIconsPath));
                            stale = DateTime.UtcNow - File.GetLastWriteTimeUtc(HeroIconsPath) > TimeSpan.FromDays(1);
                        }
                    }
                    catch (Exception ex) {
                        Logger.WriteLine($"Could not read the Deadlock hero icons: {ex.Message}");
                    }
                    if (stale) Task.Run(FetchHeroIcons);
                }
                return heroIcons != null && heroIcons.TryGetValue(heroKey, out var icon) ? icon : null;
            }
        }

        private static async Task FetchHeroIcons() {
            try {
                using var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                using var heroes = JsonDocument.Parse(await client.GetStringAsync("https://api.deadlock-api.com/v1/assets/heroes"));
                var icons = new Dictionary<string, string>();
                // The game logs some heroes under a codename that differs from the API's class_name
                // (Pocket's class is hero_synth, but its log lines say "pocket"), so a hero is
                // indexed by its display name as well. The class names go first, as they win.
                foreach (var byName in new[] { false, true }) {
                    foreach (var hero in heroes.RootElement.EnumerateArray()) {
                        if (!hero.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Object ||
                            !images.TryGetProperty("icon_image_small", out var icon) || icon.ValueKind != JsonValueKind.String) continue;
                        var property = hero.TryGetProperty(byName ? "name" : "class_name", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : "";
                        var key = byName
                            ? Regex.Replace(Regex.Replace(property.ToLowerInvariant(), @"^the\s+", ""), "[^a-z0-9]", "")
                            : (property.StartsWith("hero_") ? property["hero_".Length..] : "");
                        if (key != "") icons.TryAdd(key, icon.GetString());
                    }
                }
                if (icons.Count == 0) return;

                bool first;
                lock (heroIconsLock) {
                    first = heroIcons == null;
                    heroIcons = icons;
                    File.WriteAllText(HeroIconsPath, JsonSerializer.Serialize(icons));
                }
                // the cards that are on screen were rendered without their icons
                if (first) WebInterface.UpdateVideos();
            }
            catch (Exception ex) {
                Logger.WriteLine($"Could not fetch the Deadlock hero icons: {ex.Message}");
            }
        }

        // The persistent queue of matches whose stats are still waiting for the user to
        // open them in Deadlock's match history. Survives restarts of both the
        // integration (one instance per recording split) and RePlays itself.
        private static readonly object pendingStatsLock = new object();

        private static string PendingStatsPath => Path.Combine(Functions.GetCfgFolder(), "deadlockPendingStats.json");

        private static List<DeadlockPendingStat> LoadPendingStats() {
            lock (pendingStatsLock) {
                try {
                    if (File.Exists(PendingStatsPath)) {
                        return JsonSerializer.Deserialize<List<DeadlockPendingStat>>(File.ReadAllText(PendingStatsPath)) ?? new List<DeadlockPendingStat>();
                    }
                }
                catch (Exception ex) {
                    Logger.WriteLine($"Deadlock: could not read pending stats file: {ex.Message}");
                }
                return new List<DeadlockPendingStat>();
            }
        }

        private static void SavePendingStats(List<DeadlockPendingStat> entries) {
            lock (pendingStatsLock) {
                try {
                    File.WriteAllText(PendingStatsPath, JsonSerializer.Serialize(entries));
                }
                catch (Exception ex) {
                    Logger.WriteLine($"Deadlock: could not write pending stats file: {ex.Message}");
                }
            }
        }

        // Every change re-reads the file under the lock, so a sweep that is busy with a
        // lookup cannot write back a list that misses a match queued in the meantime.
        private static void EditPendingStats(Action<List<DeadlockPendingStat>> edit) {
            lock (pendingStatsLock) {
                var entries = LoadPendingStats();
                edit(entries);
                SavePendingStats(entries);
            }
        }

        private static void AddPendingStat(DeadlockPendingStat entry) {
            var dropped = new List<DeadlockPendingStat>();
            EditPendingStats(entries => {
                entries.RemoveAll(e => e.MatchId == entry.MatchId);
                entries.Add(entry);
                // don't let the queue grow without bound if metadata never shows up
                while (entries.Count > 20) {
                    dropped.Add(entries[0]);
                    entries.RemoveAt(0);
                }
            });
            foreach (var old in dropped) {
                MarkStatsUnavailable(old.VideoPath);
            }
        }

        private static void RemovePendingStat(long matchId) {
            EditPendingStats(entries => entries.RemoveAll(e => e.MatchId == matchId));
        }

        // The score of this video is not coming anymore; its card stops waiting for it.
        private static void MarkStatsUnavailable(string videoPath) {
            if (videoPath == null || !File.Exists(videoPath)) return;
            Functions.UpdateMetadata(videoPath, m => m.gameHistory.stats = "unavailable");
            try {
                WebInterface.UpdateVideos();
            }
            catch (Exception ex) {
                Logger.WriteLine($"Deadlock: could not refresh the video list: {ex.Message}");
            }
        }

        // The salts api tends to learn of a match a few minutes after it ends, so it is
        // asked at these minutes after the match and every half hour from then on.
        private static readonly int[] ApiRetryMinutes = { 3, 6, 10 };

        // The api's rate limit is per IP, so the whole queue shares one wait: a sweep
        // makes a single lookup, and a 429 holds all of them off for 5 to 30 minutes.
        private static DateTime apiBlockedUntil;
        private static int apiRateLimitHits;

        private static bool ApiLookupDue(DeadlockPendingStat entry) {
            DateTime now = DateTime.Now;
            if (entry.ApiAttempts >= ApiRetryMinutes.Length) {
                return entry.ApiAttemptedAt == null || entry.ApiAttemptedAt < now.AddMinutes(-30);
            }
            // the gap keeps an old entry from spending its early attempts back to back
            return now >= entry.CreatedAt.AddMinutes(ApiRetryMinutes[entry.ApiAttempts]) &&
                (entry.ApiAttemptedAt == null || entry.ApiAttemptedAt < now.AddMinutes(-2));
        }

        // Runs once a minute for as long as RePlays does (see Program.Main), so stats
        // land whether or not the game is still open. Tries the free local cache
        // first, then the salts-api lookup when the entry's schedule says it is due.
        internal static void SweepPendingStats() {
            List<DeadlockPendingStat> entries = LoadPendingStats();
            if (entries.Count == 0) return;

            string currentVideo = RecordingService.IsRecording ? RecordingService.GetCurrentSession()?.VideoSavePath : null;
            bool apiAsked = false;

            foreach (var entry in entries) {
                if (entry.VideoPath == null || !File.Exists(entry.VideoPath)) {
                    RemovePendingStat(entry.MatchId);
                    continue;
                }
                if (entry.CreatedAt < DateTime.Now.AddDays(-14)) {
                    RemovePendingStat(entry.MatchId);
                    MarkStatsUnavailable(entry.VideoPath);
                    continue;
                }
                // the live post-match poll owns the video currently being recorded
                if (currentVideo != null && string.Equals(entry.VideoPath, currentVideo, StringComparison.OrdinalIgnoreCase)) {
                    continue;
                }

                try {
                    var info = DeadlockMatchMetadata.TryLoadFromSteamCache(entry.MatchId, entry.CreatedAt.AddMinutes(-5));
                    if (info == null && !apiAsked && DateTime.Now >= apiBlockedUntil && ApiLookupDue(entry)) {
                        apiAsked = true;
                        info = DeadlockMatchMetadata.TryLoadFromSaltsApi(entry.MatchId, out bool gone, out TimeSpan? retryAfter);
                        if (retryAfter != null) {
                            // a refused lookup is not one of the match's own attempts
                            double minutes = Math.Min(30, 5 * Math.Pow(2, apiRateLimitHits++));
                            apiBlockedUntil = DateTime.Now.AddMinutes(Math.Clamp(retryAfter.Value.TotalMinutes, minutes, 60));
                            Logger.WriteLine($"Deadlock: salts api is rate limiting, no lookups until {apiBlockedUntil:t}");
                            continue;
                        }
                        apiRateLimitHits = 0;
                        EditPendingStats(list => {
                            var stored = list.Find(e => e.MatchId == entry.MatchId);
                            if (stored == null) return;
                            stored.ApiAttemptedAt = DateTime.Now;
                            stored.ApiAttempts++;
                        });
                        // Valve has nothing for this match (it was never really played),
                        // unless the match is so fresh that the upload may still be coming
                        if (gone && entry.CreatedAt < DateTime.Now.AddHours(-1)) {
                            Logger.WriteLine($"Deadlock: giving up on stats for match {entry.MatchId}");
                            RemovePendingStat(entry.MatchId);
                            MarkStatsUnavailable(entry.VideoPath);
                            continue;
                        }
                    }
                    if (info == null) continue;
                    ApplyMatchMetadataToSavedVideo(entry, info);
                    RemovePendingStat(entry.MatchId);
                }
                catch (Exception ex) {
                    Logger.WriteLine($"Deadlock: pending stats sweep failed for match {entry.MatchId}: {ex.Message}");
                }
            }
        }

        // Called by LibObsRecorder.StopRecording (same hook as LeagueOfLegendsIntegration)
        // to stamp the finished video's .metadata with the hero played and the KDA -
        // from death notices in local-server modes, or from the post-match metadata
        // backfill in matchmade games. The "champion" field holds the Deadlock hero
        // codename (e.g. "atlas"); GetHeroIcon resolves it to an icon for the video's card.
        public void UpdateMetadataWithStats(string videoPath) {
            if (lastHeroKey == null) return;

            Functions.UpdateMetadata(videoPath, metadata => {
                metadata.gameHistory.champion = lastHeroKey;
                metadata.gameHistory.kills = killCount;
                metadata.gameHistory.deaths = deathCount;
                metadata.gameHistory.assists = assistCount;
                metadata.gameHistory.win = matchWin;
                metadata.gameHistory.stats = awaitingStats ? "pending" : null;
            });
        }

        public override Task Shutdown() {
            Logger.WriteLine("Shutting down Deadlock integration");
            try {
                CancelDelayedRestart();
                metadataCts?.Cancel();
                cts?.Cancel();
                watchTask?.Wait(2000);
            }
            catch (Exception ex) {
                Logger.WriteLine($"{ex.Message}");
            }
            finally {
                CloseLog();
            }

            return Task.CompletedTask;
        }
    }
}