using RePlays.Services;
using RePlays.Utils;
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using static LibObs.Obs;

namespace RePlays.Recorders {
    /// <summary>
    /// Single frames out of libobs: of what it is recording, or, while it records nothing, of a
    /// window it is pointed at for just as long as the picture takes.
    /// </summary>
    public static class LibObsSnapshot {
        // held while libobs is busy with a picture of its own
        static readonly SemaphoreSlim gate = new(1, 1);

        /// <summary>Waits out a picture being taken. For a recording, which needs libobs to itself.</summary>
        public static async Task Finish() {
            await gate.WaitAsync();
            gate.Release();
        }

        /// <summary>
        /// A frame as libobs composes it: NV12, its luma rows and then its chroma rows. With
        /// wantPicture, frames that are black are passed over for as long as the timeout allows:
        /// a source shows nothing until its first picture is in. Null when no frame came.
        /// </summary>
        public static async Task<(byte[] pixels, int width, int height)?> GrabFrame(bool wantPicture = false, int timeout = 2000) {
            IntPtr video = obs_get_video();
            // NV12 halves the chroma both ways, which takes even sizes
            int width = (int)video_output_get_width(video) & ~1, height = (int)video_output_get_height(video) & ~1;
            if (width <= 0 || height <= 0) return null;

            var pixels = new byte[width * height * 3 / 2];
            var grabbed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock = Stopwatch.StartNew();
            int done = 0, frames = 0;
            // called on libobs's video thread, for every frame until it is removed
            raw_video_callback_t callback = (param, frame) => {
                if (Volatile.Read(ref done) != 0) return;
                try {
                    // struct video_data: eight plane pointers, then their eight line sizes
                    int offset = 0;
                    for (int plane = 0; plane < 2; plane++) {
                        IntPtr data = Marshal.ReadIntPtr(frame, plane * IntPtr.Size);
                        int lineSize = Marshal.ReadInt32(frame, 8 * IntPtr.Size + plane * sizeof(uint));
                        for (int row = 0; row < (plane == 0 ? height : height / 2); row++, offset += width) {
                            Marshal.Copy(data + row * lineSize, pixels, offset, width);
                        }
                    }
                    frames++;
                    if (wantPicture && clock.ElapsedMilliseconds < timeout - 250 && IsBlack(pixels, width * height)) return;
                    Volatile.Write(ref done, 1);
                    grabbed.TrySetResult();
                }
                catch (Exception e) {
                    Volatile.Write(ref done, 1);
                    grabbed.TrySetException(e);
                }
            };
            // The format libobs composes in, so that it has nothing to convert: a conversion is
            // done for every frame, on the thread the recording's frames go through.
            var conversion = new video_scale_info { format = video_format.VIDEO_FORMAT_NV12 };
            obs_add_raw_video_callback(ref conversion, callback, IntPtr.Zero);
            try {
                if (await Task.WhenAny(grabbed.Task, Task.Delay(timeout)) == grabbed.Task) await grabbed.Task;
            }
            finally {
                Volatile.Write(ref done, 1);
                // waits for a call that is under way, after which the pixels are no longer written
                obs_remove_raw_video_callback(callback, IntPtr.Zero);
                GC.KeepAlive(callback);
            }
            return frames > 0 ? (pixels, width, height) : null;
        }

        // going by a sample of the luma, whose black is 16
        static bool IsBlack(byte[] pixels, int lumaSize) {
            for (int i = 0; i < lumaSize; i += 997) if (pixels[i] > 24) return false;
            return true;
        }

        /// <summary>
        /// A frame of a window while nothing is recorded. What shows the window is captured for
        /// just that long, with nothing put into the game, and at its own size. Null when libobs
        /// could not be given a picture of it.
        /// </summary>
        public static async Task<(byte[] pixels, int width, int height)?> Capture(nint window) {
            await gate.WaitAsync();
            try {
                // asked with the gate held: a recording says it starts before it waits for the gate
                if (!RecordingService.LibObsIdle) return null;
                var (id, settings) = Source(window);
                if (id == null) return null;
                IntPtr source = obs_source_create(id, "screenshot", settings, IntPtr.Zero);
                obs_data_release(settings);
                if (source == IntPtr.Zero) return null;
                try {
                    obs_set_output_source(0, source);
                    // a source knows its size once it has seen what it captures
                    uint width = 0, height = 0;
                    for (int attempt = 0; attempt < 60 && (width <= 1 || height <= 1); attempt++) {
                        await Task.Delay(25);
                        width = obs_source_get_width(source);
                        height = obs_source_get_height(source);
                    }
                    if (width <= 1 || height <= 1) {
                        Logger.WriteLine($"Screenshot: {id} has no picture");
                        return null;
                    }
                    if (!ResetVideo(width, height)) return null;
                    var frame = await GrabFrame(wantPicture: true, timeout: 1500);
#if WINDOWS
                    if (frame != null) frame = CropToWindow(frame.Value, window);
#endif
                    return frame;
                }
                finally {
                    obs_set_output_source(0, IntPtr.Zero);
                    obs_source_remove(source);
                    obs_source_release(source);
                }
            }
            finally {
                gate.Release();
            }
        }

        // libobs composing at the size of the source, and no smaller: a recording sets its own
        static bool ResetVideo(uint width, uint height) {
            obs_video_info ovi = new() {
                adapter = 0,
#if WINDOWS
                graphics_module = "libobs-d3d11",
#else
                graphics_module = "libobs-opengl",
#endif
                fps_num = 60,
                fps_den = 1,
                base_width = width,
                base_height = height,
                output_width = Math.Max(2, width & ~1u),
                output_height = Math.Max(2, height & ~1u),
                output_format = video_format.VIDEO_FORMAT_NV12,
                gpu_conversion = true,
                colorspace = video_colorspace.VIDEO_CS_DEFAULT,
                range = video_range_type.VIDEO_RANGE_DEFAULT,
                scale_type = obs_scale_type.OBS_SCALE_BILINEAR,
            };
            int code = obs_reset_video(ref ovi);
            if (code != 0) Logger.WriteLine($"Screenshot: libobs did not take {width}x{height}: {code}");
            return code == 0;
        }

        // What shows the window. Nothing that hooks the game the way a recording's game capture
        // does: that takes seconds, and a game that is already running may not allow it.
        static (string id, IntPtr settings) Source(nint window) {
            IntPtr settings = obs_data_create();
#if WINDOWS
            // the screen the window is on: it shows any window, one that has the screen to itself too
            var monitor = WindowService.GetMonitorId(System.Windows.Forms.Screen.FromHandle(window).DeviceName);
            if (monitor != "") obs_data_set_string(settings, "monitor_id", monitor);
            obs_data_set_bool(settings, "capture_cursor", false);
            return ("monitor_capture", settings);
#else
            if (LinuxService.IsGamescope) return ("gamescope-capture-source", settings);
            if (!LinuxService.IsWayland) {
                obs_data_set_string(settings, "capture_window", window + "\r\n" + WindowService.GetWindowTitle(window) + "\r\n" + WindowService.GetClassName(window));
                obs_data_set_bool(settings, "show_cursor", false);
                return ("xcomposite_input", settings);
            }
            // a Wayland desktop only hands out pictures through its portal, which asks the user
            obs_data_release(settings);
            return (null, IntPtr.Zero);
#endif
        }

#if WINDOWS
        [DllImport("user32.dll")]
        static extern bool ClientToScreen(IntPtr window, ref System.Drawing.Point point);

        // Cuts a picture of a screen down to the inside of a window on it. Left whole for a
        // window that fills the screen, or one whose place on it cannot be told.
        static (byte[] pixels, int width, int height) CropToWindow((byte[] pixels, int width, int height) frame, nint window) {
            var screen = System.Windows.Forms.Screen.FromHandle(window).Bounds;
            var inside = WindowService.GetWindowSize(window);
            System.Drawing.Point corner = default;
            if (screen.Width <= 0 || inside.GetWidth() <= 0 || inside.GetHeight() <= 0 || !ClientToScreen(window, ref corner)) return frame;
            // the picture is in the screen's own pixels, which a scaled desktop does not count in
            double scale = (double)frame.width / screen.Width;
            int Edge(double position, int limit) => Math.Clamp((int)Math.Round(position * scale), 0, limit);
            // NV12 has one colour for every two pixels each way: even edges keep them whole
            int left = Edge(corner.X - screen.Left, frame.width) & ~1, top = Edge(corner.Y - screen.Top, frame.height) & ~1;
            int width = (Edge(corner.X - screen.Left + inside.GetWidth(), frame.width) - left) & ~1;
            int height = (Edge(corner.Y - screen.Top + inside.GetHeight(), frame.height) - top) & ~1;
            if (width < 16 || height < 16 || (width == frame.width && height == frame.height)) return frame;

            var pixels = new byte[width * height * 3 / 2];
            for (int row = 0; row < height; row++) {
                Buffer.BlockCopy(frame.pixels, (top + row) * frame.width + left, pixels, row * width, width);
            }
            int colours = frame.width * frame.height;
            for (int row = 0; row < height / 2; row++) {
                Buffer.BlockCopy(frame.pixels, colours + (top / 2 + row) * frame.width + left, pixels, width * height + row * width, width);
            }
            return (pixels, width, height);
        }
#endif
    }
}
