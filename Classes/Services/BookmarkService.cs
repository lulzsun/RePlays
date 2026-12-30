using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RePlays.Services {
    internal static class BookmarkService {
        static List<Bookmark> bookmarks = new();
        static int latestBookmarkKeyPress;

        public static void AddBookmark(Bookmark bookmark, DateTime? dateTime = null) {
            if (dateTime == null) {
                dateTime = DateTime.Now;
            }
            int secondsSinceEpoch = (int)(dateTime.Value - new DateTime(1970, 1, 1)).TotalSeconds;

            if ((secondsSinceEpoch - latestBookmarkKeyPress >= 2) || !bookmark.type.Equals(Bookmark.BookmarkType.Manual)) {
                latestBookmarkKeyPress = secondsSinceEpoch;
                double bookmarkTimestamp = RecordingService.GetTotalRecordingTimeInSecondsWithDecimals(dateTime);
                Logger.WriteLine($"Adding bookmark @ {bookmarkTimestamp}, type: {bookmark.type}");
                bookmark.time = bookmarkTimestamp;
                bookmarks.Add(bookmark);

                if (bookmark.type.Equals(Bookmark.BookmarkType.Manual)) {
                    Functions.PlaySound(Functions.GetResourcesFolder() + "bookmark.wav");
                    RecordingService.SessionRecorder.TrySaveReplayBufferAndBookmarks();
                }

            }
        }

        /// <summary>Adds one that already says when in the recording it is.</summary>
        public static void AddTimed(Bookmark bookmark) {
            Logger.WriteLine($"Adding bookmark @ {bookmark.time}, type: {bookmark.type}");
            bookmarks.Add(bookmark);
        }

        /// <summary>Moves the bookmarks to where they are in a video that left parts of the recording out.</summary>
        public static void Retime(Func<double, double> map) {
            foreach (var bookmark in bookmarks) bookmark.time = map(bookmark.time);
        }

        public static void SaveBookmarks(string videoPath) {
            if (bookmarks.Count == 0) return;
            Logger.WriteLine($"Saving {bookmarks.Count} bookmarks to metadata file");

            try {
                Functions.UpdateMetadata(videoPath, metadata => {
                    metadata.bookmarks.AddRange(bookmarks);
                });
                bookmarks.Clear();
            }
            catch (Exception e) {
                Logger.WriteLine($"Bookmark status: Failed with exception {e.Message}");
            }
        }
    }

    public class Bookmark {
        public enum BookmarkType {
            Manual,
            Kill,
            Death,
            Assist,
            Event
        }
        public BookmarkType type { get; set; }
        public double time { get; set; }
        // what an Event is, in the words of the game that marked it
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string title { get; set; }
    }
}