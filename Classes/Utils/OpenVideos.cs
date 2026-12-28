using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace RePlays.Utils {
    /// <summary>
    ///  Holds the videos that are being watched open. Some filesystems are slow to open a large
    ///  file (WinBtrfs reads all of its extents first, tens of seconds on a hard drive) and forget
    ///  it once nothing has it open, while the server opens it anew for every part a player asks for.
    /// </summary>
    public static class OpenVideos {
        const int limit = 4;
        static readonly Dictionary<string, (Task<FileStream> file, DateTime until)> open = new(StringComparer.OrdinalIgnoreCase);
        static Timer timer;

        /// <summary> Opens a video if it is not, and holds it for that long after its last use. </summary>
        public static void Keep(string path, int minutes = 10) {
            path = Path.GetFullPath(path);
            var until = DateTime.UtcNow.AddMinutes(minutes);
            lock (open) {
                if (open.TryGetValue(path, out var held)) {
                    open[path] = (held.file, held.until > until ? held.until : until);
                    return;
                }
                var file = Task.Run(() => {
                    try {
                        // shared in full, so that holding it is in nobody's way
                        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
                    }
                    catch (Exception) {
                        lock (open) open.Remove(path);
                        return null;
                    }
                });
                open[path] = (file, until);
                while (open.Count > limit) Close(open.MinBy(each => each.Value.until).Key);
                timer ??= new Timer(_ => {
                    lock (open) {
                        foreach (var each in open.Where(each => each.Value.until < DateTime.UtcNow).ToList()) Close(each.Key);
                    }
                }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
            }
        }

        /// <summary> Lets go of a video that is about to be deleted or replaced. </summary>
        public static void Release(string path) {
            Task closed;
            lock (open) closed = Close(Path.GetFullPath(path));
            try {
                closed.Wait();
            }
            catch (Exception) {
                // it was not open then
            }
        }

        static Task Close(string path) {
            if (!open.Remove(path, out var held)) return Task.CompletedTask;
            return held.file.ContinueWith(file => file.Result?.Dispose());
        }
    }
}
