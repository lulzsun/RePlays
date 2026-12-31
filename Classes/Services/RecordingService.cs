using RePlays.Recorders;
using RePlays.Utils;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Timers;
using static RePlays.Services.RecordingService;
using static RePlays.Utils.Functions;
using Timer = System.Timers.Timer;


namespace RePlays.Services {
    public static class RecordingService {
        public static BaseRecorder ActiveRecorder;
        // What records the current session: Steam's recorder when it is chosen and can record the
        // game, else the active one.
        static BaseRecorder sessionRecorder;
        public static BaseRecorder SessionRecorder => sessionRecorder ?? ActiveRecorder;

        /// <summary>Whether libobs is there and records nothing, nor is about to: free for a screenshot.</summary>
        public static bool LibObsIdle => ActiveRecorder is LibObsRecorder { Connected: true }
            && !IsPreRecording && !IsRestarting && (!IsRecording || sessionRecorder != ActiveRecorder);

        /// <summary>Whether the settings have Steam's recorder to offer.</summary>
        public static bool SteamRecorderOffered =>
#if WINDOWS
            false;
#else
            SteamRecorder.Offered;
#endif

        private static Timer recordingTimer = new Timer(100);
        public static DateTime startTime;
        public static double lastVideoDuration = 0;
        private static Session currentSession = new(0, 0, "Game Unknown");
        public static bool IsStopping { get; internal set; }
        public static bool IsRecording { get; internal set; }
        public static bool IsPaused { get; internal set; }
        private static bool IsPreRecording { get; set; }
        private static bool IsRestarting { get; set; }
        public static bool GameInFocus { get; set; }

        public static bool RestartPending { get; set; } = false;

        const int retryInterval = 2000; // 2 second
        const int maxRetryAttempts = 20; // 30 retries

        public class Session(int pid, nint windowHandle, string gameTitle, string exe = null, bool forceDisplayCapture = false, uint steamAppId = 0) {
            public uint SteamAppId { get; } = steamAppId;
            public int Pid { get; internal set; } = pid;
            public nint WindowHandle { get; internal set; } = windowHandle;
            public string GameTitle { get; internal set; } = gameTitle;
            public string Exe { get; internal set; } = exe;
            public bool ForceDisplayCapture { get; internal set; } = forceDisplayCapture;
            private string _videoSavePath = "";
            public string VideoSavePath {
                get => Path.GetFullPath(_videoSavePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                internal set => _videoSavePath = value;
            }
        }

        public static async void Start(Type type) {
            Logger.WriteLine("RecordingService starting...");
            DetectionService.Start();
            if (type == typeof(PlaysLTCRecorder)) {
                ActiveRecorder = new PlaysLTCRecorder();
                ActiveRecorder.Start();
                return;
            }

            ActiveRecorder = new LibObsRecorder();
            Logger.WriteLine("Creating a new ActiveRecorder");
            await Task.Run(() => ActiveRecorder.Start());
            WebInterface.UpdateSettings();
            await Task.Run(() => DetectionService.CheckTopLevelWindows());
        }

        // The game whose recording the user ended. It is not recorded on its own again until it
        // is launched anew; by hand it still can be.
        static int stoppedPid;
        static DateTime stoppedProcessStart;
        public static nint StoppedWindow { get; private set; }

        static void RememberStopped() {
            stoppedPid = currentSession.Pid;
            StoppedWindow = currentSession.WindowHandle;
            stoppedProcessStart = default;
            try {
                using var process = Process.GetProcessById(stoppedPid);
                stoppedProcessStart = process.StartTime;
            }
            catch (Exception) {
                // not one this may ask about, or on Linux not a process at all
            }
        }

        public static void ForgetStopped() {
            stoppedPid = 0;
            StoppedWindow = 0;
        }

        /// <summary>Whether this is still the run of the game whose recording the user ended.</summary>
        public static bool StoppedByUser(int pid, nint windowHandle) {
            if (stoppedPid == 0) return false;
#if WINDOWS
            if (pid != stoppedPid) return false;
            try {
                using var process = Process.GetProcessById(pid);
                // a process id is used again once its process has gone
                try {
                    if (process.StartTime == stoppedProcessStart) return true;
                }
                catch (Exception) {
                    if (stoppedProcessStart == default) return true;
                }
            }
            catch (Exception) {
                // it has quit
            }
            ForgetStopped();
            return false;
#else
            // what watches the windows forgets it once the game has quit, see LinuxService
            return windowHandle == StoppedWindow;
#endif
        }

        public static void SetCurrentSession(int pid, nint windowHandle, string gameTitle, string exeFile, bool forceDisplayCapture = false, uint steamAppId = 0) {
            if ((IsRecording || IsPreRecording) && !IsRestarting) {
                Logger.WriteLine($"Cannot set current session, active recording session in progress [{currentSession.Pid}][{currentSession.GameTitle}]");
                return;
            }
            currentSession = new Session(pid, windowHandle, gameTitle, exeFile, forceDisplayCapture, steamAppId);
        }

        public static Session GetCurrentSession() {
            return currentSession;
        }

        private static async Task<bool> GetGoodWindowHandle() {
            int retryAttempt = 0;
            while ((DetectionService.HasBadWordInClassName(currentSession.WindowHandle) || currentSession.WindowHandle == IntPtr.Zero) && retryAttempt < maxRetryAttempts) {
                Logger.WriteLine($"Waiting to retrieve process handle... retry attempt #{retryAttempt}");
                await Task.Delay(retryInterval);
                retryAttempt++;
                // alternate on retry attempts, one or the other might get us a better handle
                currentSession.WindowHandle = WindowService.GetWindowHandleByProcessId(currentSession.Pid, retryAttempt % 2 == 1);
            }
            if (retryAttempt >= maxRetryAttempts) {
                return false;
            }
            return true;
        }

        private static bool HandleManualRecord() {
#if !WINDOWS
            return DetectionService.LinuxManualRecord();
#else
            if (WindowService.GetForegroundWindow(out int processId, out nint hwid)) {
                if (processId != 0 || hwid != 0) {
                    WindowService.GetExecutablePathFromProcessId(processId, out string executablePath);
                    DetectionService.AutoDetectGame(processId, executablePath, hwid, autoRecord: false);
                    return true;
                }
                return false;
            }
            return false;
#endif
        }

        private static bool SetSessionDetails() {
            string dir = Path.Join(GetPlaysFolder(), "/" + MakeValidFolderNameSimple(currentSession.GameTitle) + "/");
            try {
                Directory.CreateDirectory(dir);
            }
            catch (Exception e) {
                WebInterface.DisplayModal(string.Format("Unable to create folder {0}. Do you have permission to create it?", dir), "Recording Error", "warning");
                Logger.WriteLine(e.ToString());
                return false;
            }
            string videoNameTimeStamp = DateTime.Now.ToString("yyyy_MM_dd_HH_mm_ss");

            FileFormat currentFileFormat = SettingsService.Settings.captureSettings.fileFormat ?? (new FileFormat("mp4", "MP4 (.mp4)", true));
            Logger.WriteLine($"Output file format: " + currentFileFormat.ToString());
            currentSession.VideoSavePath = Path.Join(dir, videoNameTimeStamp + "-ses." + currentFileFormat.GetFileExtension());
            return true;
        }

        static async Task<bool> StartRecorder() {
            sessionRecorder = ActiveRecorder;
#if !WINDOWS
            if (SteamRecorder.CanRecord(currentSession)) {
                if (await SteamRecorder.Instance.StartRecording()) {
                    sessionRecorder = SteamRecorder.Instance;
                    return true;
                }
                Logger.WriteLine("Steam did not start recording, recording with libobs instead");
            }
#endif
            // a screenshot may have libobs for a moment
            await LibObsSnapshot.Finish();
            return await ActiveRecorder.StartRecording();
        }

        //[STAThread]
        public static async void StartRecording(bool manual) {
            if (IsRecording || IsPreRecording) {
                Logger.WriteLine($"Cannot start recording, already recording [{currentSession.Pid}][{currentSession.GameTitle}]");
                return;
            }

            bool result = true;

            // before the session counts as starting: one that is cannot be replaced
            if (manual) result = HandleManualRecord();
            IsPreRecording = true;
            if (result) result = await GetGoodWindowHandle();
            if (result) result = SetSessionDetails();
            if (result) result = await StartRecorder();
            Logger.WriteLine("Start Success: " + result);
            Logger.WriteLine("Still allowed to record: " + (!IsRecording && result));
            if (!IsRecording && result) {
                Logger.WriteLine("Current Session PID: " + currentSession.Pid);

                startTime = DateTime.Now;
                recordingTimer.Elapsed += OnTimedEvent;
                recordingTimer.Start();

                Logger.WriteLine($"Start Recording: {currentSession.Pid}, {currentSession.GameTitle}");
                IsRecording = true;
                IsPreRecording = false;
                GameInFocus = true;

                if (DetectionSettings.CaptureFor(currentSession.Exe).useRecordingStartSound) {
                    Functions.PlaySound(Functions.GetResourcesFolder() + "start_recording.wav");
                }
                if (RestartPending) {
                    RestartPending = false;
                    RestartRecording();
                }
            }
            if (!result) {
                // recorder failed to start properly so lets restart the currentSession Pid
                currentSession.Pid = 0;
            }
            IsPreRecording = false;
        }

        private static void OnTimedEvent(object source, ElapsedEventArgs e) {
            if (!IsStopping) {
                WebInterface.DisplayToast("Recording", currentSession.GameTitle, "", "none", GetTotalRecordingTimeInSeconds());
            }
        }

        public static async void StopRecording(bool user = false) {
            RestartPending = false;
            if (!IsRecording) {
                Logger.WriteLine($"Cannot stop recording, no recording in progress");
                return;
            }
            // a recording can take minutes to save, and a second stop would cut that short
            if (IsStopping) {
                Logger.WriteLine("Already stopping the recording");
                return;
            }
            IsStopping = true;

#if !WINDOWS
            // before the recorder ends: Steam's own may clear the timeline away with its recording
            SteamTimelineService.AddBookmarks(currentSession.SteamAppId, startTime);
#endif
            bool error = await SessionRecorder.StopRecording();

            if (error) {
                Logger.WriteLine("Warning: ActiveRecorder did not successfully stopped recording!");
            }

            if (user) {
                Logger.WriteLine("User-initiated stop recording.");
                RememberStopped();
            }

            if (IsRecording || user || error) {
                recordingTimer.Elapsed -= OnTimedEvent;
                recordingTimer.Stop();
                Logger.WriteLine($"Stop Recording: {currentSession.Pid}, {currentSession.GameTitle}");
                currentSession.Pid = 0;
                WebInterface.DestroyToast("Recording");
                IsRecording = false;
                IsStopping = false;

                FinishVideo(currentSession.VideoSavePath);
                WebInterface.UpdateVideos();
                StorageService.ManageStorage();
            }
        }

        // What a finished video is owed, whether the recording stopped or was only split:
        // its integration's stats and the bookmarks gathered while it was recorded.
        static void FinishVideo(string videoPath) {
            if (IntegrationService.ActiveGameIntegration is Integrations.DeadlockIntegration deadlock) {
                deadlock.UpdateMetadataWithStats(videoPath);
            }
            IntegrationService.Shutdown();
            BookmarkService.SaveBookmarks(videoPath);
            // the video just recorded is the likeliest to be watched, and is cheap to hold while fresh
            OpenVideos.Keep(videoPath, 120);
            // read now, as the session may be another's by the time the task runs
            bool separateAudioTracks = DetectionSettings.CaptureFor(currentSession.Exe).separateAudioTracks;
            // made now, so that it is there by the time the video is watched
            _ = Task.Run(() => {
                // the files of its audio tracks first, where the recording did not write them itself,
                // as their waveforms are made from them
                if (separateAudioTracks) {
                    Functions.CreateAudioTrackFiles(videoPath);
                    int tracks = Functions.GetAudioTracks(videoPath).Count;
                    for (int track = 1; track < tracks; track++) Functions.GetOrCreateWaveform(videoPath, track);
                }
                Functions.GetOrCreateWaveform(videoPath);
            });
        }

        public static async void RestartRecording() {
            if (!IsRecording || IsRestarting) {
                Logger.WriteLine($"Cannot restart recording, no recording in progress or already restarting [{currentSession.Pid}][{currentSession.GameTitle}]");
                return;
            }
            IsRestarting = true;
            RestartPending = false;

            bool stopResultError = await SessionRecorder.StopRecording();
            // before the session moves on to the next file
            FinishVideo(currentSession.VideoSavePath);
            WebInterface.UpdateVideos();
            bool newSession = SetSessionDetails();
            bool startResult = false;
            if (newSession) startResult = await StartRecorder();

            if (!stopResultError && startResult) {
                // The restart writes to a new video file, so timestamps (bookmarks, toast
                // timer) must be measured from now - not from the original session start.
                startTime = DateTime.Now;
                Logger.WriteLine("Recording restart successful");
            }
            else {
                Logger.WriteLine($"Issue trying to restart recording. Could stop {!stopResultError}, could start {startResult}");
                StopRecording(); //Better to fully stop than end in a limbo state
            }
            IsRestarting = false;
        }

        public static void LostFocus() {
            GameInFocus = false;
            SessionRecorder.LostFocus();
        }

        public static void GainedFocus() {
            GameInFocus = true;
            SessionRecorder.GainedFocus();
        }

        public static int GetTotalRecordingTimeInSeconds() {
            return (int)(DateTime.Now - startTime).TotalSeconds;
        }
        public static double GetTotalRecordingTimeInSecondsWithDecimals(DateTime? dateTime = null) {
            if (dateTime == null) dateTime = DateTime.Now;

            return (dateTime.Value - startTime).TotalMilliseconds / 1000;
        }
    }
}