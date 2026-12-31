using RePlays.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RePlays.Utils {
    public class VideoList {
        public string game { get; set; }
        public List<string> games { get; set; }
        public string sortBy { get; set; }
        public List<Video> sessions { get; set; }
        public long sessionsSize { get; set; }
        public List<Video> clips { get; set; }
        public long clipsSize { get; set; }
        // screenshots: pictures, so without metadata, and their thumbnail may be the file itself
        public List<Video> photos { get; set; }
        public long photosSize { get; set; }
        public List<Video> corrupted { get; set; }
    }

    public class Video {
        public DateTime date { get; set; }
        public long size { get; set; }
        public string game { get; set; }
        public string fileName { get; set; }
        public string thumbnail { get; set; }
        public string folder { get; set; }
        public VideoMetadata metadata { get; set; }
    }

    public class GameHistory {
        public string version { get; set; }
        public int kills { get; set; }
        public int assists { get; set; }
        public int deaths { get; set; }
        public string champion { get; set; }
        public bool? win { get; set; }
        // the game's own id for the match this video holds (e.g. a Deadlock match id),
        // so stats can be (re)fetched for the video long after it was recorded
        public long? matchId { get; set; }
        // "pending" while the score is still being fetched, "unavailable" once that was
        // given up on; null when the score above is the real one
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string stats { get; set; }
    }

    public class VideoMetadata {
        // where this metadata was loaded from; set by GetMetadata/GetOrCreateMetadata,
        // not persisted into the file itself
        [JsonIgnore]
        public string filePath { get; set; }
        public double duration { get; set; }
        public double fps { get; set; }
        // size and write time of the video when ffprobe or ffmpeg last failed on it
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? failedSize { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTime? failedWrite { get; set; }
        // the user was told that it cannot be read, and asked not to be reminded of it
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? corruptedDismissed { get; set; }
        public GameHistory gameHistory { get; set; }
        // bookmark times are in seconds from the start of the video
        public List<Bookmark> bookmarks { get; set; }
        // the titles of the audio tracks, for the formats that do not keep them (mp4)
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string> audioTracks { get; set; }

        public VideoMetadata() {
            gameHistory = new GameHistory();
            bookmarks = [];
        }

        // metadata files written before gameHistory existed keep these stats at the top level
        [JsonPropertyName("kills"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? legacyKills { get => null; set { if (value != null) gameHistory.kills = value.Value; } }
        [JsonPropertyName("assists"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? legacyAssists { get => null; set { if (value != null) gameHistory.assists = value.Value; } }
        [JsonPropertyName("deaths"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? legacyDeaths { get => null; set { if (value != null) gameHistory.deaths = value.Value; } }
        [JsonPropertyName("champion"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string legacyChampion { get => null; set { if (value != null) gameHistory.champion = value; } }
        [JsonPropertyName("win"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? legacyWin { get => null; set { if (value != null) gameHistory.win = value; } }
        [JsonPropertyName("matchId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? legacyMatchId { get => null; set { if (value != null) gameHistory.matchId = value; } }
    }

    public class VideoSortSettings {
        public string game { get; set; }
        public string sortBy { get; set; }
    }

    public class ClipSegment {
        public float start { get; set; }
        public float duration { get; set; }
    }

    /// <summary> A stretch of one audio track of a video that a clip plays at another level. </summary>
    public class AudioSection {
        // which audio track of the video, counted from 0 (the mix of the others)
        public int track { get; set; }
        public float start { get; set; }
        public float duration { get; set; }
        // 0 is silent and 1 is as recorded
        public float level { get; set; }
    }

    // Settings Objects
    public class GeneralSettings {
        private bool _launchStartup = true;
        public bool launchStartup {
            get { return _launchStartup; }
            set {
                _launchStartup = value;
#if WINDOWS
                try {
                    // velopack creates and removes the desktop and start menu shortcuts itself, but
                    // launching at startup is a user setting so that shortcut is still managed here.
                    // it is refreshed on every launch (settings are loaded at startup), which also
                    // restores it after the migration from squirrel removed every shortcut of the app
                    if (Velopack.Locators.VelopackLocator.Current.CurrentlyInstalledVersion != null) {
#pragma warning disable CS0618 // only the automatic desktop and start menu shortcuts are deprecated
                        var shortcuts = new Velopack.Windows.Shortcuts();
                        if (_launchStartup == true)
                            shortcuts.CreateShortcut("RePlays.exe", Velopack.Windows.ShortcutLocation.Startup, false, null);
                        else
                            shortcuts.DeleteShortcuts("RePlays.exe", Velopack.Windows.ShortcutLocation.Startup);
#pragma warning restore CS0618
                    }
                }
                catch (Exception exception) {
                    Logger.WriteLine("Error: Issue editing program startup setting: " + exception.ToString());
                }
#endif
            }
        }
        private bool _startMinimized;
        public bool startMinimized { get { return _startMinimized; } set { _startMinimized = value; } }
        private bool _closeToTray = true;
        public bool closeToTray { get { return _closeToTray; } set { _closeToTray = value; } }
        public bool lanAccess { get; set; }
        // linux: the version of the Decky plugin that Decky Loader was last asked to install
        public string deckyOfferedVersion { get; set; } = "";
        private string _theme = "system";
        public string theme { get { return _theme.ToLower(); } set { _theme = value; } }
        private string _update = "automatic";
        public string update { get { return _update.ToLower(); } set { _update = value; } }
        private string _updateChannel = "stable";
        public string updateChannel { get { return _updateChannel.ToLower(); } set { _updateChannel = value; } }
        public string currentVersion { get { return Updater.currentVersion; } }
        public string latestVersion { get { return Updater.latestVersion; } }
        // the commit of the build whose changelog the user last saw (see Changelog)
        public string changelogSeen { get; set; } = "";
        private Device _device = new();
        public Device device { get { return _device; } set { _device = value; } }
        private string _language = "en";
        public string language { get { return _language; } set { _language = value; } }

    }

    public class Device {
        private string? _gpuManufacturer;
        public string gpuManufacturer { get { return _gpuManufacturer; } set { _gpuManufacturer = value; } }
    }

    public class AudioDevice {
        public AudioDevice() { }
        public AudioDevice(string deviceId, string deviceLabel, bool isInput, bool denoiser = false) {
            _deviceId = deviceId;
            _deviceLabel = deviceLabel;
            _isInput = isInput;
            _denoiser = denoiser;
        }
        private string _deviceId = "";
        public string deviceId { get { return _deviceId; } set { _deviceId = value; } }
        private string _deviceLabel = "";
        public string deviceLabel { get { return _deviceLabel; } set { _deviceLabel = value; } }
        private int _deviceVolume = 100;
        public int deviceVolume { get { return _deviceVolume; } set { _deviceVolume = value; } }
        private bool _isInput;
        public bool isInput { get { return _isInput; } set { _isInput = value; } }
        private bool _denoiser;
        public bool denoiser { get { return _denoiser; } set { _denoiser = value; } }
    }

    public class AudioApplication {
        public AudioApplication() { }
        public AudioApplication(string name, string recordWindow) {
            _name = name;
            _recordWindow = recordWindow;
        }

        private string _name;
        public string name { get { return _name; } set { _name = value; } }
        private string _recordWindow;
        public string windowClassNameId { get { return _recordWindow; } set { _recordWindow = value; } }
        private int _applicationVolume = 100;
        public int applicationVolume { get { return _applicationVolume; } set { _applicationVolume = value; } }
    }

    /// <summary>
    ///  The capture settings that a custom game can have for itself. One added here is saved for
    ///  both; CaptureProfileFields is where it gets its control, on the capture tab and for a game.
    /// </summary>
    public class CaptureProfile {
        public int resolution { get; set; } = 1080;
        public int frameRate { get; set; } = 60;

        private int _bitRate = 50;
        public int bitRate { get { return _bitRate; } set { _bitRate = Math.Max(1, value); } }
        private int _maxBitRate = 50;
        public int maxBitRate { get { return _maxBitRate; } set { _maxBitRate = Math.Max(1, value); } }
        private int _cqLevel = 20;
        public int cqLevel { get { return _cqLevel; } set { _cqLevel = Math.Clamp(value, 1, 51); } }

        public List<AudioDevice> inputDevices { get; set; } = new();
        public List<AudioDevice> outputDevices { get; set; } = new();
        public bool captureGameAudio { get; set; } = false;
        // game, desktop and each microphone on audio tracks of their own, next to the combined one
        public bool separateAudioTracks { get; set; } = true;
        // the files that the editor plays those tracks from: written while recording, or made once it has stopped
        public bool audioTrackFilesWhileRecording { get; set; } = false;

        public bool useRecordingStartSound { get; set; } = true;
        public bool useDisplayCapture { get; set; } = true;
        public bool captureHdr { get; set; } = false;
    }

    public class GameCaptureSettings : CaptureProfile {
        public bool enabled { get; set; }

        /// <summary>A game's own settings start out as a copy of the capture tab's.</summary>
        public static GameCaptureSettings CopyOf(CaptureProfile profile) =>
            JsonSerializer.Deserialize<GameCaptureSettings>(JsonSerializer.Serialize(profile, typeof(CaptureProfile)));
    }

    public class CaptureSettings : CaptureProfile {
        // linux: what the desktop's screencast portal hands out once the user picked what to
        // share, so that later recordings start without asking again
        public string portalRestoreToken { get; set; } = "";

        // What records a game: "libobs", or "steam" for Steam's own recorder where it can be driven
        public string recorder { get; set; } = "libobs";

        private string _recordingMode = "automatic";
        public string recordingMode { get { return _recordingMode; } set { _recordingMode = value; } }

        private List<string> _encodersCache = new();
        /// <summary>
        /// TODO: Remove cache in user settings, this is not good practice
        /// </summary>
        public List<string> encodersCache { get { return _encodersCache; } set { _encodersCache = value; } }

        private string _encoder = string.Empty;
        public string encoder { get { return _encoder; } set { _encoder = value; } }

        private string _rateControl = string.Empty;

        private List<string> _rateControlCache = new();
        /// <summary>
        /// TODO: Remove cache in user settings, this is not good practice
        /// </summary>
        public List<string> rateControlCache { get { return _rateControlCache; } set { _rateControlCache = value; } }

        public string rateControl { get { return _rateControl; } set { _rateControl = value; } }

        private int _maxScreenResolution = 1080;
        public int maxScreenResolution { get { return _maxScreenResolution; } set { _maxScreenResolution = value; } }

        private List<AudioDevice> _inputDevicesCache = new();
        /// <summary>
        /// TODO: Remove cache in user settings, this is not good practice
        /// </summary>
        public List<AudioDevice> inputDevicesCache { get { return _inputDevicesCache; } set { _inputDevicesCache = value; } }

        /// <summary>
        /// TODO: Remove cache in user settings, this is not good practice
        /// </summary>
        private List<AudioDevice> _outputDevicesCache = new();
        public List<AudioDevice> outputDevicesCache { get { return _outputDevicesCache; } set { _outputDevicesCache = value; } }

        private List<AudioApplication> _audioApplications = new();
        public List<AudioApplication> audioApplications { get { return _audioApplications; } set { _audioApplications = value; } }

        private bool _hasNvidiaAudioSDK;
        public bool hasNvidiaAudioSDK { get { return _hasNvidiaAudioSDK; } set { _hasNvidiaAudioSDK = value; } }

        private List<FileFormat> _fileFormatCache = new() { new FileFormat("mp4", "MPEG-4 (.mp4)", true) }; // Initially set to MP4, Updated inside LibOBSRecorder when loaded.
        /// <summary>
        /// TODO: Remove cache in user settings, this is not good practice
        /// </summary>
        public List<FileFormat> fileFormatsCache { get { return _fileFormatCache; } set { _fileFormatCache = value; } }

        private FileFormat _fileFormat = new FileFormat("fragmented_mp4", "Fragmented MP4 (.mp4)", true);
        public FileFormat fileFormat { get { return _fileFormat; } set { _fileFormat = value; } }

        private bool _useReplayBuffer = false;
        public bool useReplayBuffer { get { return _useReplayBuffer; } set { _useReplayBuffer = value; } }
        // In seconds

        private uint _replayBufferDuration = 30;
        public uint replayBufferDuration { get { return _replayBufferDuration; } set { _replayBufferDuration = Math.Max(10u, value); } }

        // In MB
        private uint _replayBufferSize = 500;
        public uint replayBufferSize { get { return _replayBufferSize; } set { _replayBufferSize = Math.Max(10u, value); } }
    }

    public class ClipSettings {
        private bool _reEncode = false;
        public bool reEncode { get { return _reEncode; } set { _reEncode = value; } }
        private string _renderHardware = "CPU";
        public string renderHardware { get { return _renderHardware; } set { _renderHardware = value; } }
        private uint _renderQuality = 23;
        public uint renderQuality { get { return _renderQuality; } set { _renderQuality = value; } }
        private string _renderCodec = "libx264";
        public string renderCodec { get { return _renderCodec; } set { _renderCodec = value; } }
        private uint? _renderCustomFps;
        public uint? renderCustomFps { get { return _renderCustomFps; } set { _renderCustomFps = value; } }
        // in Mbps; without one the quality level decides the bitrate
        public uint? renderBitrate { get; set; }
    }

    public class FileFormat {
        public string format { get; }
        public string title { get; }
        public bool isReplayBufferCompatible { get; }

        public FileFormat(string format, string title, bool isReplayBufferCompatible) {
            this.format = format;
            this.title = title;
            this.isReplayBufferCompatible = isReplayBufferCompatible;
        }

        public override string ToString() {
            return $"File Format {{Format: {format}, Title: {title}}}";
        }

        public string GetFileExtension() {
            return this.format.Replace("fragmented_", "");
        }
    }

    public class StorageSettings {
        private string _videoSaveDir = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Plays");
        public string videoSaveDir { get { return _videoSaveDir; } set { _videoSaveDir = value; } }
        private string _tempSaveDir = Path.Join(Path.GetTempPath(), "Plays");
        public string tempSaveDir { get { return _tempSaveDir; } set { _tempSaveDir = value; } }
        public List<string> _extraVideoSaveDir = new();
        public List<string> extraVideoSaveDir { get { return _extraVideoSaveDir; } set { _extraVideoSaveDir = value; } }

        public bool _autoManageSpace = true;
        public bool autoManageSpace { get { return _autoManageSpace; } set { _autoManageSpace = value; } }
        public int _manageSpaceLimit = -1;
        public int manageSpaceLimit { get { return _manageSpaceLimit; } set { _manageSpaceLimit = value; } }
        public int _manageTimeLimit = -1;
        public int manageTimeLimit { get { return _manageTimeLimit; } set { _manageTimeLimit = value; } }
        public bool deleteToRecycleBin { get; set; } = false;
        public bool cleanupToRecycleBin { get; set; } = false;
        // screenshots Steam takes are copied next to the game's videos
        public bool importSteamScreenshots { get; set; } = true;
    }

    public class UploadSettings {
        private List<string> _recentLinks = new();
        public List<string> recentLinks { get { return _recentLinks; } set { _recentLinks = value; } }
        private bool _openAfterUpload = true;
        public bool openAfterUpload { get { return _openAfterUpload; } set { _openAfterUpload = value; } }

        public class StreamableSettings {
            private string _email = "";
            public string email { get { return _email; } set { _email = value; } }
            private string _password = "";
            public string password { get { return _password; } set { _password = value; } }
        }

        private StreamableSettings _streamableSettings = new();
        public StreamableSettings streamableSettings { get { return _streamableSettings; } set { _streamableSettings = value; } }
        public class RePlaysSettings {
            private string _email = "";
            public string email { get { return _email; } set { _email = value; } }
            private string _password = "";
            public string password { get { return _password; } set { _password = value; } }
        }

        private RePlaysSettings _rePlaysSettings = new();
        public RePlaysSettings rePlaysSettings { get { return _rePlaysSettings; } set { _rePlaysSettings = value; } }

        public class LocalFolderSettings {
            private string _dir = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            public string dir { get { return _dir; } set { _dir = value; } }
        }

        private LocalFolderSettings _localFolderSettings = new();
        public LocalFolderSettings localFolderSettings { get { return _localFolderSettings; } set { _localFolderSettings = value; } }

        public class CustomUploaderSettings {

            private string _method = "POST";
            public string method { get { return _method; } set { _method = value; } }

            private string _url = "";
            public string url { get { return _url; } set { _url = value; } }

            private KeyValuePair<string, string>[] _headers = Array.Empty<KeyValuePair<string, string>>();
            public KeyValuePair<string, string>[] headers { get { return _headers; } set { _headers = value; } }

            private KeyValuePair<string, string>[] _urlparams = Array.Empty<KeyValuePair<string, string>>();
            public KeyValuePair<string, string>[] urlparams { get { return _urlparams; } set { _urlparams = value; } }

            private string _responseType = "TEXT";
            public string responseType { get { return _responseType; } set { _responseType = value; } }

            private string _responsePath = "";
            public string responsePath { get { return _responsePath; } set { _responsePath = value; } }


        }
        private CustomUploaderSettings _customUploaderSettings = new();
        public CustomUploaderSettings customUploaderSettings { get { return _customUploaderSettings; } set { _customUploaderSettings = value; } }


    }

    public class DetectionSettings {
        private List<CustomGame> _whitelist = new();
        public List<CustomGame> whitelist { get { return _whitelist; } set { _whitelist = value; } }
        private List<string> _blacklist = new();
        public List<string> blacklist { get { return _blacklist; } set { _blacklist = value; } }

        /// <summary>The capture settings a game is recorded with: its own if it has them switched on, else the capture tab's.</summary>
        public static CaptureProfile CaptureFor(string exe) {
            if (!string.IsNullOrEmpty(exe)) {
                foreach (var game in SettingsService.Settings.detectionSettings.whitelist) {
                    if (game.capture is { enabled: true } && string.Equals(game.gameExe, exe, StringComparison.OrdinalIgnoreCase))
                        return game.capture;
                }
            }
            return SettingsService.Settings.captureSettings;
        }
    }

    public class KeybindSettings : Dictionary<string, CustomKeybind> { }

    public struct CustomKeybind {
        public CustomKeybind(bool disabled, string[] keys) {
            this._disabled = disabled;
            this._keys = keys;
        }
        private bool _disabled;
        public bool disabled { get { return _disabled; } set { _disabled = value; } }
        private string[] _keys;
        public string[] keys { get { return _keys; } set { _keys = value; } }
    }

    public struct CustomGame {
        public CustomGame(string gameExe, string gameName) {
            this._gameExe = gameExe;
            this._gameName = gameName;
        }

        private string _gameExe;
        public string gameExe { get { return _gameExe; } set { _gameExe = value; } }
        private string _gameName;
        public string gameName { get { return _gameName; } set { _gameName = value; } }
        // null until the game is given capture settings of its own
        public GameCaptureSettings capture { get; set; }
    }
}