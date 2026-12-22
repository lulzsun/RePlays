#if !WINDOWS
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Tmds.DBus.Protocol;

namespace RePlays.Utils {
    /// <summary>
    /// Flatpak's portal, which is how an app inside the sandbox has flatpak update it and
    /// start its new version. The first update asks the user for permission, on a desktop
    /// that can show the question; a gamescope session cannot, there the Decky plugin grants it.
    /// </summary>
    internal static class FlatpakPortal {
        const string service = "org.freedesktop.portal.Flatpak";
        const string path = "/org/freedesktop/portal/Flatpak";
        const string monitorInterface = "org.freedesktop.portal.Flatpak.UpdateMonitor";

        public static bool IsFlatpak => File.Exists("/.flatpak-info");

        // true when an update was installed, false when there was none. progress is in percent
        public static async Task<bool> Update(Action<int> progress) {
            using var connection = new DBusConnection(DBusAddress.Session);
            await connection.ConnectAsync();

            string monitor = await connection.CallMethodAsync(CreateMonitor(connection), (Message message, object _) => message.GetBodyReader().ReadObjectPathAsString(), null);
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var watch = await connection.WatchSignalAsync(service, monitor, monitorInterface, "Progress",
                (Message message, object _) => message.GetBodyReader().ReadDictionaryOfStringToVariantValue(),
                notification => {
                    if (!notification.HasValue) return;
                    var info = notification.Value;
                    // 0 is running, 1 nothing to update, 2 done, 3 failed
                    uint status = info.TryGetValue("status", out var value) ? value.GetUInt32() : 0;
                    if (status == 0) {
                        if (info.TryGetValue("progress", out var percent)) progress((int)percent.GetUInt32());
                    }
                    else if (status == 3) {
                        done.TrySetException(new Exception(info.TryGetValue("error_message", out var error) ? error.GetString() : "the update failed"));
                    }
                    else done.TrySetResult(status == 2);
                }, ObserverFlags.None, false, null);

            await connection.CallMethodAsync(MonitorCall(connection, monitor, "Update", true));
            try {
                return await done.Task.WaitAsync(TimeSpan.FromMinutes(15));
            }
            finally {
                try { await connection.CallMethodAsync(MonitorCall(connection, monitor, "Close", false)); } catch { }
            }
        }

        // starts the installed version, which after an update is not the one that is running
        public static async Task Spawn(string[] command) {
            using var connection = new DBusConnection(DBusAddress.Session);
            await connection.ConnectAsync();
            await connection.CallMethodAsync(SpawnCall(connection, command));
        }

        static MessageBuffer CreateMonitor(DBusConnection connection) {
            using var writer = connection.GetMessageWriter();
            writer.WriteMethodCallHeader(service, path, service, "CreateUpdateMonitor", "a{sv}");
            writer.WriteDictionaryEnd(writer.WriteDictionaryStart());
            return writer.CreateMessage();
        }

        static MessageBuffer MonitorCall(DBusConnection connection, string monitor, string member, bool hasArguments) {
            using var writer = connection.GetMessageWriter();
            writer.WriteMethodCallHeader(service, monitor, monitorInterface, member, hasArguments ? "sa{sv}" : null);
            if (hasArguments) {
                // no window to put a dialog over
                writer.WriteString("");
                writer.WriteDictionaryEnd(writer.WriteDictionaryStart());
            }
            return writer.CreateMessage();
        }

        static MessageBuffer SpawnCall(DBusConnection connection, string[] command) {
            using var writer = connection.GetMessageWriter();
            writer.WriteMethodCallHeader(service, path, service, "Spawn", "ayaaya{uh}a{ss}ua{sv}");
            writer.WriteArray(CString("/"));
            var arguments = writer.WriteArrayStart(DBusType.Array);
            foreach (var argument in command) writer.WriteArray(CString(argument));
            writer.WriteArrayEnd(arguments);
            writer.WriteDictionaryEnd(writer.WriteDictionaryStart());
            // what tells the new instance where its screen is, which the portal's own environment may not
            var environment = writer.WriteDictionaryStart();
            foreach (var name in new[] { "DISPLAY", "WAYLAND_DISPLAY", "XDG_CURRENT_DESKTOP", "XDG_SESSION_TYPE" }) {
                var value = Environment.GetEnvironmentVariable(name);
                if (string.IsNullOrEmpty(value)) continue;
                writer.WriteDictionaryEntryStart();
                writer.WriteString(name);
                writer.WriteString(value);
            }
            writer.WriteDictionaryEnd(environment);
            writer.WriteUInt32(2); // the latest installed version rather than the caller's
            writer.WriteDictionaryEnd(writer.WriteDictionaryStart());
            return writer.CreateMessage();
        }

        static byte[] CString(string text) => Encoding.UTF8.GetBytes(text + "\0");
    }
}
#endif
