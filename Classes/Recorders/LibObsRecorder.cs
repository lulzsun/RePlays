using LibObs;
using RePlays.Services;
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using static LibObs.Obs;
using static RePlays.Utils.Functions;
using Rect = RePlays.Services.WindowService.Rect;

namespace RePlays.Recorders {
    public class LibObsRecorder : BaseRecorder {
        public bool Connected { get; private set; }
        public bool DisplayCapture;
        public bool isStopping;

        static IntPtr windowHandle = IntPtr.Zero;
        static IntPtr output = IntPtr.Zero;
        // one per audio track that is also written to a file of its own while recording
        readonly List<IntPtr> audioTrackOutputs = new();
        // the titles of the audio encoders, in their order
        readonly List<string> audioTrackTitles = new();
        static Rect windowSize;

        private static CaptureSettings captureSettings => SettingsService.Settings.captureSettings;
        // the game being recorded, which may have capture settings of its own
        private static string recordingExe;
        private static CaptureProfile profile => DetectionSettings.CaptureFor(recordingExe);
        Dictionary<string, IntPtr> audioSources = new(), videoSources = new();
        Dictionary<string, IntPtr> audioEncoders = new(), videoEncoders = new();

        private readonly Dictionary<string, string> videoEncoderIds = new() {
#if WINDOWS
            {"Software (x264)", "obs_x264"},
            {"Hardware (NVENC AV1)", "jim_av1_nvenc"},
            {"Hardware (NVENC HEVC)", "jim_hevc_nvenc"},
            {"Hardware (NVENC)", "jim_nvenc"},
            {"Hardware (QSV)", "obs_qsv11"},
            {"Hardware (AMF)", "amd_amf_h264"},
            {"Hardware (AMD AVC)", "h264_texture_amf"},
            {"Hardware (AMD HEVC)", "h265_texture_amf"},
            {"Hardware (AMD AV1)", "av1_texture_amf"}
#else
            {"Software (x264)", "obs_x264"},
            {"Hardware (VAAPI H.264)", "ffmpeg_vaapi_tex"},
            {"Hardware (VAAPI HEVC)", "hevc_ffmpeg_vaapi_tex"},
            {"Hardware (VAAPI AV1)", "av1_ffmpeg_vaapi_tex"},
            {"Hardware (NVENC)", "obs_nvenc_h264_tex"},
            {"Hardware (NVENC HEVC)", "obs_nvenc_hevc_tex"},
            {"Hardware (NVENC AV1)", "obs_nvenc_av1_tex"},
#endif
        };

        private readonly Dictionary<string, string> rate_controls = new() {
            {"VBR", "VBR"},
            {"VBR_LAT", "VBR_LAT"},
            {"QVBR", "QVBR"},
            {"HQVBR", "HQVBR"},
            {"HQCBR", "HQCBR"},
            {"CBR", "CBR"},
            {"CQP", "CQP"},
            {"Lossless", "Lossless"},
            {"ABR", "ABR"},
            {"CRF", "CRF"},
        };

        private Dictionary<string, List<string>> videoEncoderLink = new() {
            { "Software (x264)", new List<string> { "VBR", "CBR", "CRF" } },
            { "Hardware (NVENC)", new List<string> { "VBR", "CBR", "CQP", "Lossless" } },
            { "Hardware (QSV)", new List<string> { "VBR", "CBR" } },
            { "Hardware (AMF)", new List<string> { "VBR", "CBR", "ABR", "CRF" } },
            { "Hardware (AMD AVC)", new List<string> { "VBR", "VBR_LAT", "QVBR", "HQVBR", "HQCBR", "CBR", "CQP" } },
            { "Hardware (AMD HEVC)", new List<string> { "VBR", "VBR_LAT", "QVBR", "HQVBR", "HQCBR", "CBR", "CQP" } },
            { "Hardware (AMD AV1)", new List<string> { "VBR", "VBR_LAT", "QVBR", "HQVBR", "HQCBR", "CBR", "CQP" } },
            { "Hardware (VAAPI H.264)", new List<string> { "CBR", "VBR", "CQP" } },
            { "Hardware (VAAPI HEVC)", new List<string> { "CBR", "VBR", "CQP" } },
            { "Hardware (VAAPI AV1)", new List<string> { "CBR", "VBR", "CQP" } },
        };


        private readonly FileFormat file_format_default = new FileFormat("fragmented_mp4", "Fragmented MP4 (.mp4)", false);
        private List<FileFormat> file_formats = new() {
            new FileFormat("fragmented_mp4", "Fragmented MP4 (.mp4)", false),
            new FileFormat("fragmented_mov", "Fragmented MOV (.mov)", false),
            new FileFormat("flv", "Flash Video (.flv)", false),
            new FileFormat("mkv", "Matroska Video (.mkv)", true),
            new FileFormat("mpegts", "MPEG-TS (.ts)", false),
            new FileFormat("mp4", "MP4 (.mp4)", true),
            new FileFormat("mov", "QuickTime (.mov)", true)
        };

#if WINDOWS
        const string audioOutSourceId = "wasapi_output_capture";
        const string audioInSourceId = "wasapi_input_capture";
        const string audioProcessSourceId = "wasapi_process_output_capture";
        const string audioEncoderId = "ffmpeg_aac";
        const string videoSourceId = "game_capture";
#else
        const string audioOutSourceId = "pulse_output_capture";
        const string audioInSourceId = "pulse_input_capture";
        const string audioEncoderId = "ffmpeg_aac";
        // the picture comes from PipeWire wherever there is a compositor to ask: gamescope
        // publishes its own stream, a Wayland desktop hands one out through its screencast
        // portal. only a plain X11 session is captured by window
        const string gamescopeSourceId = "gamescope-capture-source";
        const string portalSourceId = "pipewire-screen-capture-source";
        const string videoSourceId = "xcomposite_input";

        [DllImport("libwayland-client.so.0")]
        static extern IntPtr wl_display_connect(IntPtr name);
#endif

        static bool signalOutputStop = false;
        static bool signalGCHookSuccess = false;
        static int signalGCHookAttempt = 0;

        static signal_callback_t outputStopCb;

        public override void Start() {
            if (Connected) return;

            // STARTUP
            if (obs_initialized()) {
                throw new Exception("error: obs already initialized");
            }

#if !WINDOWS
            // libobs renders through X (Xwayland on a Wayland desktop), which every source
            // works with, and through Wayland itself only where there is no X server
            IntPtr display = LinuxService.XOpenDisplay(null);
            if (display != IntPtr.Zero) {
                obs_set_nix_platform(obs_nix_platform_type.OBS_NIX_PLATFORM_X11_EGL);
            }
            else {
                display = wl_display_connect(IntPtr.Zero);
                if (display == IntPtr.Zero) throw new Exception("error: no X or Wayland display for libobs");
                obs_set_nix_platform(obs_nix_platform_type.OBS_NIX_PLATFORM_WAYLAND);
            }
            obs_set_nix_platform_display(display);
            // libobs keeps logging to stderr: a managed handler crashes on Linux, see
            // https://github.com/dotnet/runtime/issues/48796
            base_set_log_handler(null, IntPtr.Zero);
#else
            // Warning: if you try to access methods/vars/etc. that are not static within the log handler,
            // it will cause a System.ExecutionEngineException, something to do with illegal memory
            //
            // Warning: This also does crashes on linux at a certain point. See https://github.com/dotnet/runtime/issues/48796
            base_set_log_handler(new log_handler_t((lvl, msg, args, p) => {
                try {
                    string formattedMsg = MarshalUtils.GetLogMessage(msg, args);
                    Logger.WriteLine(((LogErrorLevel)lvl) + ": " + formattedMsg);

                    // a very crude way to see if game_capture source has successfully hooked/capture application....
                    // does game_capture source provide any signals that we can alternatively use?
                    if (formattedMsg == "[game-capture: 'gameplay'] Starting capture") {
                        if (signalGCHookSuccess && RecordingService.IsRecording) {
                            // everytime the "Starting capture" signal occurs, there could be a possibility that the game window has resized
                            // check to see if windowSize is different from currentSize, if so, restart recording with correct output resolution
                            Rect currentSize = WindowService.GetWindowSize(windowHandle);
                            if ((currentSize.GetWidth() > 1 && currentSize.GetHeight() > 1) && // fullscreen tabbing check
                                ((IsValidAspectRatio(currentSize.GetWidth(), currentSize.GetHeight())) ||
                                    DetectionService.UserWhitelisted) && // if it is (assumed) valid game aspect ratio or user whitelisted for recording
                                (currentSize.GetWidth() != windowSize.GetWidth() || currentSize.GetHeight() != windowSize.GetHeight())) {
                                RestartRecording();
                            }
                            else {
                                Logger.WriteLine("Fullscreen game coming into focus? Ignoring attempt to restart recording.");
                            }
                        }
                        Logger.WriteLine("Successful game capture hook!");
                        signalGCHookSuccess = true;
                    }
                    // handle resolution changes on D3D
                    else if (formattedMsg.StartsWith("[game-capture: 'gameplay'] DXGI_SWAP_CHAIN_DESC:")) {
                        string[] lines = formattedMsg.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        int width = 0, height = 0;
                        foreach (var line in lines) {
                            if (line.Trim().StartsWith("BufferDesc.Width:")) {
                                int.TryParse(line.Split(':')[1].Trim(), out width);
                            }
                            else if (line.Trim().StartsWith("BufferDesc.Height:")) {
                                int.TryParse(line.Split(':')[1].Trim(), out height);
                            }
                        }

                        if (width > 1 && height > 1) {
                            Rect currentSize = new Rect(0, 0, width, height);
                            if ((IsValidAspectRatio(currentSize.GetWidth(), currentSize.GetHeight())) ||
                                DetectionService.UserWhitelisted) { // if it is (assumed) valid game aspect ratio or user whitelisted for recording
                                if (currentSize.GetWidth() != windowSize.GetWidth() || currentSize.GetHeight() != windowSize.GetHeight()) {
                                    Logger.WriteLine($"Detected resolution change to {width}x{height}. Queueing recording restart...");
                                    RecordingService.RestartPending = true;
                                }
                                else RecordingService.RestartPending = false;
                            }
                        }
                    }
                    else if (formattedMsg == "[game-capture: 'gameplay'] capture stopped") {
                        signalGCHookSuccess = false;
                    }
                    else if (formattedMsg.StartsWith("[game-capture: 'gameplay'] attempting to hook")) {
                        Logger.WriteLine($"Waiting for successful graphics hook for... retry attempt #{signalGCHookAttempt}");
                        signalGCHookAttempt++;
                    }
                    else if (formattedMsg.Contains("No space left on device")) {
                        WebInterface.DisplayModal("No space left on " + SettingsService.Settings.storageSettings.videoSaveDir[..1] + ": drive. Please free up some space by deleting unnecessary files.", "Unable to save video", "warning");
                        RecordingService.StopRecording();
                    }
                }
                catch (Exception e) {
                    // something went wrong, most likely an issue with our sprintf implementation?
                    Logger.WriteLine(e.ToString());
                    Logger.WriteLine(e.StackTrace);
                }
            }), IntPtr.Zero);
#endif

            Logger.WriteLine("libobs version: " + obs_get_version_string());
            if (!obs_startup("en-US", null, IntPtr.Zero)) {
                throw new Exception("error on libobs startup");
            }
            // full paths: libobs resolves relative ones against the working directory, which is
            // only the app folder when RePlays is started through one of its shortcuts
            var appDir = AppContext.BaseDirectory.Replace(Path.DirectorySeparatorChar, '/').TrimEnd('/');
#if !WINDOWS
            // an installed libobs (the flatpak's) knows where its own data and modules are
            if (Directory.Exists(appDir + "/obs-plugins"))
#endif
            {
                obs_add_data_path(appDir + "/data/libobs/");
                obs_add_module_path(appDir + "/obs-plugins/64bit/", appDir + "/data/obs-plugins/%module%/");
            }

            ResetAudio();
            ResetVideo();

            // some of these modules can prevent program startup in different environments for some odd reason
            // because this modules have callbacks to the obs frontend which we are not using because we are headless
            // best case is we should make changes to the libobs build script to exclude these modules
            // but for now this is fine...
            var blockedModules = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
                "frontend-tools",
                "decklink-output-ui",
                "decklink-captions",
                "obs-websocket",
            };

            obs_find_modules((IntPtr param, ref obs_module_info info) => {
                string binPath = Marshal.PtrToStringAnsi(info.bin_path);
                string dataPath = Marshal.PtrToStringAnsi(info.data_path);
                string moduleName = Path.GetFileNameWithoutExtension(binPath);

                if (blockedModules.Contains(moduleName))
                    return;

                if (obs_open_module(out IntPtr module, binPath, dataPath) == 0)
                    obs_init_module(module);
            }, IntPtr.Zero);

            //obs_load_all_modules();
            obs_log_loaded_modules();
            obs_post_load_modules();

            // Warning: if you try to access methods/vars/etc. that are not static within the log handler,
            // it will cause a System.ExecutionEngineException, something to do with illegal memory
            outputStopCb = new signal_callback_t((data, cd) => {
                signalOutputStop = true;
            });

            Connected = true;
            Logger.WriteLine("Successfully started LibObs!");

            // post libobs initialization
            GetAvailableEncoders();
            GetAvailableRateControls();
            HasNvidiaAudioSDK();
            GetAvailableFileFormats();

        }

        const int RetryInterval = 2000; // 2 seconds
        const int MaxRetryAttempts = 20; // 20 retries
        public override async Task<bool> StartRecording() {
            if (output != IntPtr.Zero) return false;

            signalOutputStop = false;
            var session = RecordingService.GetCurrentSession();
            recordingExe = session.Exe;
            if (profile is GameCaptureSettings)
                Logger.WriteLine($"Using the capture settings of {session.GameTitle}: {profile.resolution}p, {profile.frameRate} fps, {profile.bitRate} Mbps");

            windowHandle = session.WindowHandle;
#if WINDOWS
            var recordWindow = WindowService.GetWindowTitle(windowHandle) + ":" + WindowService.GetClassName(windowHandle) + ":" + Path.GetFileName(session.Exe);
#else
            var recordWindow = windowHandle + "\r\n" + WindowService.GetWindowTitle(windowHandle) + "\r\n" + WindowService.GetClassName(windowHandle);
#endif
#if WINDOWS
            await GetValidWindowSize();
#endif

            Logger.WriteLine($"Preparing to create libobs output [{bnum_allocs()}]...");

            audioEncoders.TryAdd("combined", obs_audio_encoder_create(audioEncoderId, "combined", IntPtr.Zero, 0, IntPtr.Zero));
            audioTrackTitles.Add("combined");
            obs_encoder_set_audio(audioEncoders["combined"], obs_get_audio());
#if WINDOWS
            var game = new AudioApplication(session.GameTitle, recordWindow);
            if (profile.captureGameAudio) CreateAudioApplicationSource(game, "game");
            else if (profile.separateAudioTracks && CanCaptureProcessAudio) {
                // the game, everything else that plays, and each microphone get a track of their own
                CreateAudioApplicationSource(game, "game");
                CreateAudioApplicationSource(game, "desktop", exclude: true,
                    volume: profile.outputDevices.FirstOrDefault()?.deviceVolume ?? 100);
                foreach (var inputDevice in profile.inputDevices) {
                    CreateAudioDeviceSource(inputDevice);
                }
            }
            else SetupAudioSources();
#else
            SetupAudioSources();
#endif
            if (!await SetupVideoSources(recordWindow, session.Pid, session.ForceDisplayCapture)) return false;
            SetupOutput(session.VideoSavePath);

            if (!await CheckIfReady()) return false;

            // preparations complete, launch the rocket
            Logger.WriteLine($"LibObs output is starting [{bnum_allocs()}]...");
            bool outputStartSuccess = obs_output_start(output);
            if (outputStartSuccess != true) {
                string error = obs_output_get_last_error(output).Trim();
                Logger.WriteLine("LibObs output recording error: '" + error + "'");
                if (error.Length <= 0) {
                    WebInterface.DisplayModal("An unexpected error occured. Detailed information written in logs.", "Recording Error", "warning");
                }
                else {
                    WebInterface.DisplayModal(error, "Recording Error", "warning");
                }
                ReleaseAll();
                return false;
            }

            foreach (var trackOutput in audioTrackOutputs) {
                if (!obs_output_start(trackOutput))
                    Logger.WriteLine($"[Warning] An audio track's file could not be started: '{obs_output_get_last_error(trackOutput)}'");
            }

            // noted beside the video, as mp4 does not keep the titles of its tracks
            if (audioTrackTitles.Count > 1 && !captureSettings.useReplayBuffer) {
                var titles = audioTrackTitles.ToList();
                try {
                    Functions.UpdateMetadata(session.VideoSavePath, metadata => metadata.audioTracks = titles);
                }
                catch (Exception ex) {
                    Logger.WriteLine($"Failed to note the audio track titles, details: {ex.Message}");
                }
            }

            Logger.WriteLine($"LibObs started recording [{session.Pid}] [{session.GameTitle}] [{recordWindow}]");

            IntegrationService.Start(session.GameTitle);
            return true;
        }

        private async Task<bool> CheckIfReady() {
            int retryAttempt = 0;
            bool canStartCapture = obs_output_can_begin_data_capture(output, 0);
            if (!canStartCapture) {
                while (!obs_output_initialize_encoders(output, 0) && retryAttempt < MaxRetryAttempts) {
                    Logger.WriteLine($"Waiting for encoders to finish initializing... retry attempt #{retryAttempt}");
                    await Task.Delay(RetryInterval);
                    retryAttempt++;
                }
                if (retryAttempt >= MaxRetryAttempts) {
                    Logger.WriteLine("Unable to get encoders to initialize");
                    ReleaseAll();
                    return false;
                }
            }
            retryAttempt = 0;

            // another null check just incase
            if (output == IntPtr.Zero) {
                Logger.WriteLine("LibObs output returned null, something really went wrong (this isn't suppose to happen)...");
                WebInterface.DisplayModal("An unexpected error occured. Detailed information written in logs.", "Recording Error", "warning");
                ReleaseAll();
                return false;
            }

            return true;
        }

        private void SetupOutput(string outputPath) {

            // SETUP NEW OUTPUT
            if (captureSettings.useReplayBuffer) {
                IntPtr bufferOutputSettings = obs_data_create();
                obs_data_set_string(bufferOutputSettings, "directory", Path.GetDirectoryName(outputPath));
                obs_data_set_string(bufferOutputSettings, "format", "%CCYY-%MM-%DD %hh-%mm-%ss-ses");

                // Some users still have 'fragmented_mp4' as their format even if Replay Buffer is enabled. 
                // Verify if the selected format is compatible with the replay buffer. 
                // If not compatible, default to 'mp4' to ensure proper functionality.
                obs_data_set_string(bufferOutputSettings, "extension", captureSettings.fileFormat.isReplayBufferCompatible ? captureSettings.fileFormat.format : "mp4");
                obs_data_set_int(bufferOutputSettings, "max_time_sec", captureSettings.replayBufferDuration);
                obs_data_set_int(bufferOutputSettings, "max_size_mb", captureSettings.replayBufferSize);
                output = obs_output_create("replay_buffer", "replay_buffer_output", bufferOutputSettings, IntPtr.Zero);

                obs_data_release(bufferOutputSettings);
            }
            else {
                output = obs_output_create("ffmpeg_muxer", "simple_ffmpeg_output", IntPtr.Zero, IntPtr.Zero);


                // SETUP OUTPUT SETTINGS
                IntPtr outputSettings = obs_data_create();
                obs_data_set_string(outputSettings, "path", outputPath);
                // The muxer reads its flags from the output. Written in fragments, a recording
                // that is cut off can still be read up to its last one.
                // See https://github.com/obsproject/obs-studio/blob/9d2715fe72849bb8c1793bb964ba3d9dc2f189fe/UI/window-basic-main-outputs.cpp#L1310C1-L1310C1
                bool isFragmented = captureSettings.fileFormat.format.StartsWith("fragmented", StringComparison.OrdinalIgnoreCase);
                if (isFragmented && captureSettings.rateControl != "Lossless") {
                    string muxFrag = "movflags=frag_keyframe+empty_moov+delay_moov";
                    obs_data_set_string(outputSettings, "muxer_settings", muxFrag);
                    Logger.WriteLine("Muxer flags: " + muxFrag);
                }
                obs_output_update(output, outputSettings);
                obs_data_release(outputSettings);
            }
            signal_handler_connect(obs_output_get_signal_handler(output), "stop", outputStopCb, IntPtr.Zero);

            obs_output_set_video_encoder(output, videoEncoders[captureSettings.encoder]);
            nuint idx = 0;
            foreach (var audioEncoder in audioEncoders) {
                obs_output_set_audio_encoder(output, audioEncoder.Value, idx);
                idx++;
            }
            if (profile.audioTrackFilesWhileRecording && !captureSettings.useReplayBuffer) SetupAudioTrackOutputs(outputPath);
        }

        /// <summary>
        ///  Has the tracks beside the combined one written to files of their own too, which is what the
        ///  editor plays them from. Needs the ffmpeg_audio_muxer of the obs-ffmpeg patch in packaging/libobs.
        /// </summary>
        private void SetupAudioTrackOutputs(string outputPath) {
            int track = 0;
            foreach (var audioEncoder in audioEncoders) {
                if (track++ == 0) continue;
                string path = Functions.GetAudioTrackPath(outputPath, track - 1);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                IntPtr settings = obs_data_create();
                obs_data_set_string(settings, "path", path);
                IntPtr trackOutput = obs_output_create("ffmpeg_audio_muxer", "audio_track_output_" + (track - 1), settings, IntPtr.Zero);
                obs_data_release(settings);
                if (trackOutput == IntPtr.Zero) {
                    Logger.WriteLine("[Warning] This libobs cannot write audio tracks to files of their own");
                    return;
                }
                obs_output_set_audio_encoder(trackOutput, audioEncoder.Value, 0);
                audioTrackOutputs.Add(trackOutput);
            }
        }

#if !WINDOWS
        private async Task<bool> SetupVideoSources(string recordWindow, int pid, bool forceDisplayCapture) {
            string encoder = captureSettings.encoder;
            string sourceId = LinuxService.IsGamescope ? gamescopeSourceId : LinuxService.IsWayland ? portalSourceId : videoSourceId;
            bool portal = sourceId == portalSourceId;

            IntPtr videoSourceSettings = obs_data_create();
            if (portal) {
                // the desktop asks the user what to share the first time, the token it then
                // hands out lets later recordings start without asking
                obs_data_set_string(videoSourceSettings, "RestoreToken", captureSettings.portalRestoreToken ?? "");
                obs_data_set_bool(videoSourceSettings, "ShowCursor", true);
            }
            else if (sourceId == videoSourceId) {
                obs_data_set_string(videoSourceSettings, "capture_window", recordWindow);
            }
            Logger.WriteLine($"Capturing through {sourceId}");
            videoSources.TryAdd("gameplay", obs_source_create(sourceId, "gameplay", videoSourceSettings, IntPtr.Zero));
            obs_data_release(videoSourceSettings);
            if (videoSources["gameplay"] == IntPtr.Zero) {
                Logger.WriteLine($"libobs has no {sourceId} source, cannot capture this session");
                WebInterface.DisplayModal("This desktop offers no way to capture the screen. Detailed information written in logs.", "Recording Error", "warning");
                videoSources.Remove("gameplay");
                ReleaseAll();
                return false;
            }
            obs_set_output_source(0, videoSources["gameplay"]);

            // the picture's size is only known once the stream runs. a portal may first be
            // waiting for the user's answer, which gets more time
            int attempts = portal ? 240 : 40;
            uint width = 0, height = 0;
            for (int attempt = 0; attempt < attempts; attempt++) {
                width = obs_source_get_width(videoSources["gameplay"]);
                height = obs_source_get_height(videoSources["gameplay"]);
                if (width > 1 && height > 1) break;
                await Task.Delay(250);
            }
            if (width <= 1 || height <= 1) {
                Logger.WriteLine($"No picture from {sourceId} after {attempts / 4} seconds");
                if (portal) {
                    // a token the desktop no longer honours would fail the same way every time
                    captureSettings.portalRestoreToken = "";
                    SettingsService.SaveSettings();
                }
                ReleaseAll();
                return false;
            }
            if (portal) {
                obs_source_save(videoSources["gameplay"]);
                IntPtr saved = obs_source_get_settings(videoSources["gameplay"]);
                string token = Marshal.PtrToStringUTF8(obs_data_get_string(saved, "RestoreToken")) ?? "";
                obs_data_release(saved);
                if (token != "" && token != captureSettings.portalRestoreToken) {
                    captureSettings.portalRestoreToken = token;
                    SettingsService.SaveSettings();
                }
            }
            Logger.WriteLine($"Capture size: {width}x{height}");
            windowSize = new Rect(0, 0, (int)width, (int)height);
            ResetVideo(windowHandle, (int)width, (int)height);

            videoEncoders.TryAdd(encoder, GetVideoEncoder(encoder, captureSettings.rateControl, captureSettings.fileFormat.format));
            obs_encoder_set_video(videoEncoders[encoder], obs_get_video());
            return true;
        }
#else
        private async Task<bool> SetupVideoSources(string recordWindow, int pid, bool forceDisplayCapture) {
            string encoder = captureSettings.encoder;
            string rateControl = captureSettings.rateControl;
            string fileFormat = captureSettings.fileFormat.format;

            int retryAttempt = 0;
            if (forceDisplayCapture == false) {
                // SETUP NEW VIDEO SOURCE
                // - Create a source for the game_capture in channel 0
                IntPtr videoSourceSettings = obs_data_create();
                obs_data_set_string(videoSourceSettings, "capture_mode", WindowService.IsFullscreen(windowHandle) ? "any_fullscreen" : "window");
                obs_data_set_string(videoSourceSettings, "capture_window", recordWindow);
                obs_data_set_string(videoSourceSettings, "window", recordWindow);
                obs_data_set_string(videoSourceSettings, "rgb10a2_space", "srgb");
                if (profile.captureHdr) {
                    if (WindowService.IsHdrEnabled(windowHandle)) {
                        Logger.WriteLine("HDR is enabled, setting HDR colorspace for game_capture source");
                        obs_data_set_string(videoSourceSettings, "rgb10a2_space", "2100pq");
                    }
                }
                videoSources.TryAdd("gameplay", obs_source_create(videoSourceId, "gameplay", videoSourceSettings, IntPtr.Zero));
                obs_data_release(videoSourceSettings);

                // SETUP VIDEO ENCODER
                videoEncoders.TryAdd(encoder, GetVideoEncoder(encoder, rateControl, fileFormat));
                obs_encoder_set_video(videoEncoders[encoder], obs_get_video());
                obs_set_output_source(0, videoSources["gameplay"]);

                // attempt to wait for game_capture source to hook first
                if (videoSourceId == "game_capture") {
                    retryAttempt = 0;
                    Logger.WriteLine($"Waiting for successful graphics hook for [{recordWindow}]...");

                    // SETUP HOOK SIGNAL HANDLERS
                    signal_handler_connect(obs_output_get_signal_handler(videoSources["gameplay"]), "hooked", (data, cd) => {
                        Logger.WriteLine("hooked");
                    }, IntPtr.Zero);
                    signal_handler_connect(obs_output_get_signal_handler(videoSources["gameplay"]), "unhooked", (data, cd) => {
                        Logger.WriteLine("unhooked");
                    }, IntPtr.Zero);

                    while (signalGCHookSuccess == false && retryAttempt < Math.Min(MaxRetryAttempts + signalGCHookAttempt, 30)) {
                        await Task.Delay(RetryInterval);
                        retryAttempt++;
                    }
                }
            }
            else {
                videoEncoders.TryAdd(encoder, GetVideoEncoder(encoder, rateControl, fileFormat));
                obs_encoder_set_video(videoEncoders[encoder], obs_get_video());
            }
            signalGCHookAttempt = 0;

            if (videoSourceId == "game_capture" && signalGCHookSuccess == false) {
                if (forceDisplayCapture == false) {
                    Logger.WriteLine($"Unable to get graphics hook for [{recordWindow}] after {retryAttempt} attempts");
                }
                Process process;

                try {
                    process = Process.GetProcessById(pid);
                }
                catch {
                    ReleaseAll();
                    return false;
                }

                //This is due to a bug in System.Diagnostics.Process (process.HasExited) Class https://www.giorgi.dev/net/access-denied-process-bugs/
                bool processHasExited = false;
                try {
                    processHasExited = process.HasExited;
                }
                catch (Exception ex) {
                    Logger.WriteLine("Could not get process exit status: " + ex.ToString());
                }

                if (profile.useDisplayCapture && !processHasExited) {
                    Logger.WriteLine("Attempting to use display capture instead");
                    StartDisplayCapture();
                }
                else {
                    ReleaseAll();
                    return false;
                }
            }

            return true;
        }
#endif

        private void SetupAudioSources() {
            // SETUP NEW AUDIO SOURCES & ENCODERS
            // - Create sources for output and input devices
            // TODO: isolate game audio and discord app audio
            // TODO: have user adjustable audio tracks, especially if the user is trying to use more than 6 tracks (6 is the limit)
            //       as of now, if the audio sources exceed 6 tracks, then those tracks will be defaulted to track 6 (index = 5)
            foreach (var outputDevice in profile.outputDevices) {
                CreateAudioDeviceSource(outputDevice);
            }
            foreach (var inputDevice in profile.inputDevices) {
                CreateAudioDeviceSource(inputDevice);
            }

            // TODO: Implement frontend for selecting applications
#if WINDOWS
            foreach (var audioApplication in captureSettings.audioApplications) {
                CreateAudioApplicationSource(audioApplication);
            }
#endif
        }

#if WINDOWS
        // per process audio capture came with Windows 10 2004
        static bool CanCaptureProcessAudio => Environment.OSVersion.Version.Build >= 19041;

        /// <summary> Captures what an application plays, or with exclude, everything but that application. </summary>
        private void CreateAudioApplicationSource(AudioApplication application, string id = null, bool exclude = false, int? volume = null) {
            id ??= "(application) " + application.name;
            IntPtr settings = obs_data_create();
            obs_data_set_string(settings, "window", application.windowClassNameId);
            // needs the win-wasapi patch in packaging/libobs
            obs_data_set_bool(settings, "exclude", exclude);
            AddAudioSource(id, id, obs_audio_source_create(audioProcessSourceId, id, settings: settings, mono: false),
                volume ?? application.applicationVolume);
        }

#endif

        /// <summary> Puts a source in the combined track, and in a track of its own if those are wanted. </summary>
        private void AddAudioSource(string id, string label, IntPtr source, int volume) {
            audioSources.TryAdd(id, source);
            obs_set_output_source((uint)audioSources.Count, source);
            obs_source_set_volume(source, volume / (float)100);
            if (!profile.separateAudioTracks) {
                obs_source_set_audio_mixers(source, 1);
                return;
            }
            obs_source_set_audio_mixers(source, 1 | (uint)(1 << Math.Min(audioSources.Count, 5)));
            if (audioSources.Count <= 5) {
                if (audioEncoders.TryAdd(id, obs_audio_encoder_create(audioEncoderId, label, IntPtr.Zero, (UIntPtr)(audioSources.Count), IntPtr.Zero)))
                    audioTrackTitles.Add(label);
                obs_encoder_set_audio(audioEncoders[id], obs_get_audio());
            }
            else
                Logger.WriteLine($"[Warning] More than 5 audio sources ({audioSources.Count}), this one shares the last track");
        }

        private void CreateAudioDeviceSource(AudioDevice device) {
            string deviceType = device.isInput ? "(input) " : "(output) ";
            string id = deviceType + device.deviceId;
            string label = deviceType + device.deviceLabel;
            AddAudioSource(id, label, obs_audio_source_create(device.isInput ? audioInSourceId : audioOutSourceId, label, deviceId: device.deviceId, mono: device.isInput),
                device.deviceVolume);

            if (device.denoiser) {
                nint settings = obs_data_create();
                obs_data_set_string(settings, "method", "denoiser");
                obs_data_set_string(settings, "versioned_id", "noise_suppress_filter_v2");
                nint noiseSuppressFilter = obs_source_create("noise_suppress_filter", "Noise Suppression", settings, IntPtr.Zero);
                obs_source_filter_add(audioSources[id], noiseSuppressFilter);
                obs_data_release(settings);
            }
        }

        private async Task GetValidWindowSize() {
            int retryAttempt = 0;
            windowSize = WindowService.GetWindowSize(windowHandle);
            // sometimes, the inital window size might be in a middle of a transition, and gives us a weird dimension
            // this is a quick a dirty check: if there aren't more than 1120 pixels, we can assume it needs a retry
            while (windowSize.GetWidth() + windowSize.GetHeight() < 1120 && retryAttempt < MaxRetryAttempts) {
                Logger.WriteLine($"Waiting to retrieve correct window size (currently {windowSize.GetWidth()}x{windowSize.GetHeight()})... retry attempt #{retryAttempt}");
                await Task.Delay(RetryInterval);
                retryAttempt++;
                windowSize = WindowService.GetWindowSize(windowHandle);
            }
            if (windowSize.GetWidth() + windowSize.GetHeight() < 1120 && retryAttempt >= MaxRetryAttempts) {
                Logger.WriteLine($"Possible issue in getting correct window size {windowSize.GetWidth()}x{windowSize.GetHeight()}");
                ResetVideo();
            }
            else {
                Logger.WriteLine($"Game capture window size: {windowSize.GetWidth()}x{windowSize.GetHeight()}");
                ResetVideo(windowHandle, windowSize.GetWidth(), windowSize.GetHeight());
            }
        }


        private void StartDisplayCapture() {
            ReleaseVideoSources();
            ResumeDisplayOutput();
            DisplayCapture = true;
        }

        private IntPtr GetVideoEncoder(string encoder, string rateControl, string format) {
            IntPtr videoEncoderSettings = obs_data_create();
            obs_data_set_bool(videoEncoderSettings, "use_bufsize", true);
            obs_data_set_string(videoEncoderSettings, "profile", "high");

            //Didn't really know how to handle the presets so it's just hacked for now.
            switch (encoder) {
                case "Hardware (NVENC HEVC)":
                case "Hardware (NVENC)":
                    obs_data_set_string(videoEncoderSettings, "preset", "Quality");
                    break;
                case "Software (x264)":
                    obs_data_set_string(videoEncoderSettings, "preset", "veryfast");
                    break;
                case "Hardware (VAAPI H.264)":
                    // obs picks the render device itself. its profiles are numbers here
                    obs_data_set_int(videoEncoderSettings, "profile", 100);
                    break;
                case "Hardware (VAAPI HEVC)":
                case "Hardware (VAAPI AV1)":
                    obs_data_erase(videoEncoderSettings, "profile");
                    break;
            }

            obs_data_set_string(videoEncoderSettings, "rate_control", rate_controls[rateControl]);
            obs_data_set_int(videoEncoderSettings, "bitrate", (uint)profile.bitRate * 1000);

            switch (rateControl) {
                case "VBR":
                    obs_data_set_int(videoEncoderSettings, "max_bitrate", (uint)profile.maxBitRate * 1000);
                    break;
                case "CQP":
                    obs_data_set_int(videoEncoderSettings, "cqp", (uint)profile.cqLevel);
                    obs_data_set_int(videoEncoderSettings, "qp", (uint)profile.cqLevel); // vaapi's name for it
                    break;
                case "CRF":
                    obs_data_set_int(videoEncoderSettings, "crf", (uint)profile.cqLevel);
                    break;
            }

            IntPtr encoderPtr = obs_video_encoder_create(videoEncoderIds[encoder], "Replays Recorder", videoEncoderSettings, IntPtr.Zero);
            obs_data_release(videoEncoderSettings);
            return encoderPtr;
        }

        public override bool? TrySaveReplayBufferAndBookmarks() {
            if (IsUsingReplayBuffer()) {
                Logger.WriteLine("Trying to save replay buffer");
                calldata_t cd = new();
                var ph = obs_output_get_proc_handler(output);
                var res = proc_handler_call(ph, "save", cd);
                if (!res) {
                    Logger.WriteLine("Failed to save replay buffer");
                    return false;
                }

                calldata_t pathcd = new();
                var success = proc_handler_call(ph, "get_last_replay", pathcd);
                if (!success) {
                    Logger.WriteLine("Could not get replay save location");
                    return false;
                }

                if (!calldata_get_string(pathcd, "path", out string path)) {
                    Logger.WriteLine($"Could not get path of callback data (replay buffer): {path}");
                    return false;
                }

                var fileName = Path.GetFileName(path);

                Logger.WriteLine($"Successfully saved replay buffer to {path}");
                RecordingService.lastVideoDuration = GetVideoDuration(path);

                BookmarkService.SaveBookmarks(path);
                StorageService.ManageStorage();
                WebInterface.UpdateVideos();
                return true;
            }

            return null;
        }

        public override void LostFocus() {
            //if (DisplayCapture) PauseDisplayOutput();
        }

        public override void GainedFocus() {
            //if (DisplayCapture) ResumeDisplayOutput();
        }

        public void PauseDisplayOutput() {
            ReleaseVideoSources();
        }

        public void ResumeDisplayOutput() {
            var monitor_id = "";
#if WINDOWS
            var screen = windowHandle == 0 ? System.Windows.Forms.Screen.PrimaryScreen : System.Windows.Forms.Screen.FromHandle(windowHandle);
            monitor_id = WindowService.GetMonitorId(screen.DeviceName);
#endif
            IntPtr videoSourceSettings = obs_data_create();
            // obs_data_set_int(videoSourceSettings, "method", 0); // automatic
            if (monitor_id != "") {
                obs_data_set_string(videoSourceSettings, "monitor_id", monitor_id);
            }
            videoSources.TryAdd("display", obs_source_create("monitor_capture", "display", videoSourceSettings, IntPtr.Zero));
            obs_data_release(videoSourceSettings);
            obs_set_output_source(0, videoSources["display"]);
        }

        public void GetAvailableEncoders() {
            UIntPtr idx = UIntPtr.Zero;
            string id = "";
            List<string> availableEncoders = new();
            while (obs_enum_encoder_types(idx, ref id)) {
                idx = UIntPtr.Add(idx, 1);
                if (id == string.Empty)
                    continue;
                switch (id) {
                    case "jim_av1_nvenc":
                        availableEncoders.Add("Hardware (NVENC AV1)");
                        break;
                    case "jim_nvenc":
                        availableEncoders.Add("Hardware (NVENC)");
                        break;
                    case "jim_hevc_nvenc":
                        availableEncoders.Add("Hardware (NVENC HEVC)");
                        break;
                    case "amd_amf_h264":
                        availableEncoders.Add("Hardware (AMF)");
                        break;
                    case "h264_texture_amf":
                        availableEncoders.Add("Hardware (AMD AVC)");
                        break;
                    case "h265_texture_amf":
                        availableEncoders.Add("Hardware (AMD HEVC)");
                        break;
                    case "av1_texture_amf":
                        availableEncoders.Add("Hardware (AMD AV1)");
                        break;
                    case "obs_qsv11":
                        availableEncoders.Add("Hardware (QSV)");
                        break;
#if !WINDOWS
                    case "ffmpeg_vaapi_tex":
                        availableEncoders.Add("Hardware (VAAPI H.264)");
                        break;
                    case "hevc_ffmpeg_vaapi_tex":
                        availableEncoders.Add("Hardware (VAAPI HEVC)");
                        break;
                    case "av1_ffmpeg_vaapi_tex":
                        availableEncoders.Add("Hardware (VAAPI AV1)");
                        break;
                    case "obs_nvenc_h264_tex":
                        availableEncoders.Add("Hardware (NVENC)");
                        break;
                    case "obs_nvenc_hevc_tex":
                        availableEncoders.Add("Hardware (NVENC HEVC)");
                        break;
                    case "obs_nvenc_av1_tex":
                        availableEncoders.Add("Hardware (NVENC AV1)");
                        break;
#endif
                }
            }
            //As x264 is a software encoder, it must be supported on all platforms
            availableEncoders.Add("Software (x264)");
            Logger.WriteLine("Encoder options: " + string.Join(", ", availableEncoders));
            availableEncoders = availableEncoders.Distinct().ToList();
            captureSettings.encodersCache = availableEncoders;
            if (!availableEncoders.Contains(captureSettings.encoder)) {
                if (!string.IsNullOrWhiteSpace(captureSettings.encoder))
                    WebInterface.DisplayModal($"The previously selected encoder is no longer available. The encoder has been reset to the default option: {availableEncoders[0]}.", "Encoder warning", "warning");

                captureSettings.encoder = availableEncoders[0];
            }
            SettingsService.SaveSettings();
        }

        public bool HasNvidiaAudioSDK() {
            bool exists = Path.Exists("C:\\Program Files\\NVIDIA Corporation\\NVIDIA Audio Effects SDK");
            if (captureSettings.hasNvidiaAudioSDK != exists) {
                captureSettings.hasNvidiaAudioSDK = exists;
                SettingsService.SaveSettings();
            }
            return exists;
        }

        public void GetAvailableRateControls() {
            Logger.WriteLine("Selected encoder: " + captureSettings.encoder);
            if (videoEncoderLink.TryGetValue(captureSettings.encoder, out List<string> availableRateControls)) {
                Logger.WriteLine("Rate Control options: " + string.Join(", ", availableRateControls));
                captureSettings.rateControlCache = availableRateControls;
                if (!availableRateControls.Contains(captureSettings.rateControl))
                    captureSettings.rateControl = availableRateControls[0];
                SettingsService.SaveSettings();
            }
        }

        public void GetAvailableFileFormats() {
            Logger.WriteLine("File format: " + captureSettings.fileFormat);

            var selectedFormat = captureSettings.fileFormat;

            // Check if we have an invalid file format selected
            if (selectedFormat == null
                || file_formats.Where(x => x.format == selectedFormat.format).Any() == false) {
                // Invalid file format, default to file_format_default.
                selectedFormat = file_format_default;
                captureSettings.fileFormat = selectedFormat;
            }

            captureSettings.fileFormatsCache = file_formats;
            SettingsService.SaveSettings();
        }

        public override async Task<bool> StopRecording() {
            if (output == IntPtr.Zero || isStopping) return false;
            isStopping = true;
            signalGCHookSuccess = false;
            var session = RecordingService.GetCurrentSession();

            // Stop output
            foreach (var trackOutput in audioTrackOutputs) obs_output_stop(trackOutput);
            obs_output_stop(output);
            // attempt to check if output signalled stop
            int retryAttempt = 0;
            while (signalOutputStop == false && retryAttempt < MaxRetryAttempts / 2) {
                Logger.WriteLine($"Waiting for obs_output to stop... retry attempt #{retryAttempt}");
                await Task.Delay(RetryInterval);
                retryAttempt++;
            }
            isStopping = false;
            if (retryAttempt >= MaxRetryAttempts / 2) {
                Logger.WriteLine($"Failed to get obs_output_stop signal, forcing output to stop.");
                obs_output_force_stop(output);
            }

            bool isReplayBuffer = IsUsingReplayBuffer();

            // CLEANUP
            ReleaseAll();

            DisplayCapture = false;

            if (!isReplayBuffer) {
                Logger.WriteLine($"Session recording saved to {session.VideoSavePath}");
                RecordingService.lastVideoDuration = GetVideoDuration(session.VideoSavePath);
            }

            Logger.WriteLine($"LibObs stopped recording {session.Pid} {session.GameTitle} [{bnum_allocs()}]");
            return !signalOutputStop;
        }

        private static void RestartRecording() {
            if (output == IntPtr.Zero) return;
            RecordingService.RestartRecording();
        }

        private IntPtr obs_audio_source_create(string id, string name, IntPtr settings = new(), string deviceId = "default", bool mono = false) {
            if (settings == IntPtr.Zero) {
                settings = obs_data_create();
                obs_data_set_string(settings, "device_id", deviceId);
            }
            IntPtr source = obs_source_create(id, name, settings, IntPtr.Zero);

            // Down audio source mix to mono
            // TODO: make this a user configurable setting instead
            if (mono) {
                uint flags = obs_source_get_flags(source) | (1 << 1);
                obs_source_set_flags(source, flags);
            }
            obs_data_release(settings);
            return source;
        }

        /// <summary>
        /// The next frame of the recording, as it goes to the encoder: NV12, its luma rows and then
        /// its chroma rows. Null when none came, as when nothing is being recorded.
        /// </summary>
        public override async Task<(byte[] pixels, int width, int height)?> GrabFrame() {
            if (output == IntPtr.Zero) return null;
            return await LibObsSnapshot.GrabFrame();
        }

        public static void ResetAudio() {
            obs_audio_info avi = new() {
                samples_per_sec = 44100,
                speakers = speaker_layout.SPEAKERS_STEREO
            };
            bool resetAudioCode = obs_reset_audio(ref avi);
        }

        public static void ResetVideo(nint windowHandle = 0, int outputWidth = 1, int outputHeight = 1) {
            //Screen ratio to calculate output width.
            double screenRatio = (double)outputWidth / (double)outputHeight;

#if WINDOWS
            var screen = windowHandle == 0 ? System.Windows.Forms.Screen.PrimaryScreen : System.Windows.Forms.Screen.FromHandle(windowHandle);
            var screenWidth = screen.Bounds.Width;
            var screenHeight = screen.Bounds.Height;
#else
            var screenWidth = 1920;
            var screenHeight = 1080;
            // encoders take even sizes only
            int scaledHeight = Math.Min(profile.resolution, outputHeight) & ~1;
            int scaledWidth = Convert.ToInt32(scaledHeight * screenRatio) & ~1;
#endif

            obs_video_info ovi = new() {
                adapter = 0,
#if WINDOWS
                graphics_module = "libobs-d3d11",
#else
                graphics_module = "libobs-opengl",
#endif
                fps_num = (uint)profile.frameRate,
                fps_den = 1,
                base_width = (uint)(outputWidth > 1 ? outputWidth : screenWidth),
                base_height = (uint)(outputHeight > 1 ? outputHeight : screenHeight),
#if WINDOWS
                output_width = (uint)(outputWidth > 1 ? Convert.ToInt32(profile.resolution * screenRatio) : screenWidth),
                output_height = (uint)(outputHeight > 1 ? profile.resolution : screenHeight),
#else
                output_width = (uint)(outputWidth > 1 ? scaledWidth : screenWidth),
                output_height = (uint)(outputHeight > 1 ? scaledHeight : screenHeight),
#endif
                output_format = video_format.VIDEO_FORMAT_NV12,
                gpu_conversion = true,
                colorspace = video_colorspace.VIDEO_CS_DEFAULT,
                range = video_range_type.VIDEO_RANGE_DEFAULT,
                scale_type = obs_scale_type.OBS_SCALE_BILINEAR,
            };
            // AMD's AV1 encoder pads the picture to a 64x16 grid, which shows as a stripe on the right and bottom
            if (captureSettings.encoder == "Hardware (AMD AV1)") {
                ovi.output_width = Math.Max(64, (ovi.output_width + 32) / 64 * 64);
                ovi.output_height = Math.Max(16, (ovi.output_height + 8) / 16 * 16);
            }
            if (profile.captureHdr) {
                if (WindowService.IsHdrEnabled(windowHandle)) obs_set_video_levels(300, 1000);
            }
            int resetVideoCode = obs_reset_video(ref ovi);
            if (resetVideoCode != 0) {
                throw new Exception("error on libobs reset video: " + ((VideoResetError)resetVideoCode).ToString());
            }
        }

        private void ReleaseAll() {
            ReleaseOutput();
            ReleaseSources();
            ReleaseEncoders();
        }

        private void ReleaseSources() {
            ReleaseVideoSources();
            ReleaseAudioSources();
        }

        private void ReleaseVideoSources() {
            foreach (var videoSource in videoSources.Values) {
                obs_source_remove(videoSource);
                obs_source_release(videoSource);
            }
            videoSources.Clear();
            Logger.WriteLine("Released Video Sources.");
        }

        private void ReleaseAudioSources() {
            foreach (var audioSource in audioSources.Values) {
                obs_source_remove(audioSource);
                obs_source_release(audioSource);
            }
            audioSources.Clear();
            Logger.WriteLine("Released Audio Sources.");
        }

        public void ReleaseEncoders() {
            Logger.WriteLine("Releasing Video Encoders.");
            foreach (var encoder in videoEncoders) {
                var reference = obs_encoder_get_ref(encoder.Value);
                if (reference == IntPtr.Zero) {
                    Logger.WriteLine($"Could not release video encoder ({encoder.Key}), does not exist.");
                    continue;
                }
                obs_encoder_release(reference);
                obs_encoder_release(encoder.Value);
            }
            videoEncoders.Clear();
            Logger.WriteLine("Releasing Audio Encoders.");
            foreach (var encoder in audioEncoders) {
                var reference = obs_encoder_get_ref(encoder.Value);
                if (reference == IntPtr.Zero) {
                    Logger.WriteLine($"Could not release audio encoder ({encoder.Key}), does not exist.");
                    continue;
                }
                obs_encoder_release(reference);
                obs_encoder_release(encoder.Value);
            }
            audioEncoders.Clear();
            audioTrackTitles.Clear();
            Logger.WriteLine("Released Encoders.");
        }

        private void ReleaseOutput() {
            Logger.WriteLine("Releasing Output.");
            foreach (var trackOutput in audioTrackOutputs) {
                // their files are closed by then, or the editor would find them cut short
                for (int wait = 0; obs_output_active(trackOutput) && wait < 50; wait++) System.Threading.Thread.Sleep(100);
                obs_output_release(trackOutput);
            }
            audioTrackOutputs.Clear();
            var reference = obs_output_get_ref(output);
            if (reference == IntPtr.Zero) {
                output = IntPtr.Zero;
                Logger.WriteLine("Could not release output, does not exist.");
                return;
            }
            signal_handler_disconnect(obs_output_get_signal_handler(reference), "stop", outputStopCb, IntPtr.Zero);
            obs_output_release(reference);
            obs_output_release(output);
            output = IntPtr.Zero;
            Logger.WriteLine("Released Output.");
        }

        public bool IsUsingReplayBuffer() {
            var refOutput = obs_output_get_ref(output);
            if (refOutput == IntPtr.Zero) {
                Logger.WriteLine("Failed to get output reference");
                return false;
            }

            var id = obs_output_get_id(refOutput);
            return id == "replay_buffer";
        }
    }
}