using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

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
                    RecordingService.ActiveRecorder.TrySaveReplayBufferAndBookmarks();
                }

            }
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
            Assist
        }
        public BookmarkType type { get; set; }
        public double time { get; set; }
    }
}