using RePlays.Classes.Services.Keybinds;
using RePlays.Utils;
using SharpHook;
using SharpHook.Data;
using SharpHook.Providers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace RePlays.Services {
    public static class KeybindService {
        private static readonly List<Keybind> keybinds = [];
        private static readonly HashSet<string> pressedKeys = [];
        // keys that were already down when editing began (i.e. the Enter that activated the
        // button in the interface): they are not part of the keybind the user is about to press
        private static readonly HashSet<string> heldBeforeEdit = [];
        static SimpleGlobalHook globalHook;

        private static string editId;
        public static string EditId {
            get { return editId; }
            internal set {
                lock (pressedKeys) {
                    heldBeforeEdit.Clear();
                    if (value != null) heldBeforeEdit.UnionWith(pressedKeys);
                    editId = value;
                }
            }
        }

        public static void Start() {
            Logger.WriteLine("Starting KeybindService...");

            //Create keybinds
            keybinds.Add(new BookmarkKeybind());
            keybinds.Add(new RecordingKeybind());
            keybinds.Add(new ScreenshotKeybind());

            //Create hook
            UioHookProvider.Instance.KeyTypedEnabled = false;
            globalHook = new SimpleGlobalHook(UioHookProvider.Instance);
            globalHook.KeyPressed += OnKeyPressed;
            globalHook.KeyReleased += OnKeyReleased;
            globalHook.MousePressed += OnMousePressed;
            globalHook.MouseReleased += OnMouseReleased;
            globalHook.RunAsync(GlobalHookType.All, true);

            // a pad's buttons are keys like any other, read apart from the hook
            GamepadService.Start(OnInputPressed, OnInputReleased);
        }

        private static void OnKeyPressed(object? sender, KeyboardHookEventArgs e) {
            OnInputPressed(GetKeyName(e.Data.KeyCode));
        }

        private static void OnKeyReleased(object? sender, KeyboardHookEventArgs e) {
            OnInputReleased(GetKeyName(e.Data.KeyCode));
        }

        private static void OnMousePressed(object? sender, MouseHookEventArgs e) {
            string name = GetMouseButtonName(e.Data.Button);
            if (name != null) OnInputPressed(name);
        }

        private static void OnMouseReleased(object? sender, MouseHookEventArgs e) {
            string name = GetMouseButtonName(e.Data.Button);
            if (name != null) OnInputReleased(name);
        }

        private static string GetKeyName(KeyCode keyCode) {
            // Strip the "Vc" prefix; this is the format stored in user settings.
            return keyCode.ToString()[2..];
        }

        private static string GetMouseButtonName(MouseButton button) {
            return button switch {
                MouseButton.Button2 => "MouseRight",
                MouseButton.Button3 => "MouseMiddle",
                MouseButton.Button4 => "Mouse4",
                MouseButton.Button5 => "Mouse5",
                _ => null,
            };
        }

        private static void OnInputPressed(string keyCode) {
            lock (pressedKeys) {
                // a key that is held down keeps reporting itself as pressed
                if (!pressedKeys.Add(keyCode)) return;
                if (EditId != null) {
                    Logger.WriteLine($"KeysDown: [{string.Join(",", pressedKeys)}]");
                    return;
                }
                // Print Screen takes a screenshot as well as the keybind for it: fixed, so not
                // one of the keybinds in the settings
                if (keyCode == "PrintScreen") Task.Run(() => ScreenshotService.Capture(inFront: true));
                foreach (Keybind h in keybinds) {
                    // Only a key of the keybind sets it off: any other key pressed while its
                    // keys are down (or are thought to be, after a missed release) does not.
                    if (!h.Keys.Contains(keyCode) || !pressedKeys.IsSupersetOf(h.Keys) ||
                        SettingsService.Settings.keybindSettings[h.Id].disabled) continue;
                    Logger.WriteLine($"Key: [{string.Join(",", h.Keys)}], Action: [{h.Id}]");
                    // Off the hook's thread: Windows holds every key and mouse event until the
                    // hook returns, and drops the events of a hook that takes too long.
                    Task.Run(() => {
                        try {
                            h.Action();
                        }
                        catch (Exception e) {
                            Logger.WriteLine($"Keybind action {h.Id} failed: {e}");
                        }
                    });
                }
            }
        }

        private static void OnInputReleased(string keyCode) {
            lock (pressedKeys) {
                if (EditId != null && !heldBeforeEdit.Remove(keyCode) && pressedKeys.Contains(keyCode)) {
                    int hkIndex = keybinds.FindIndex(h => h.Id == EditId);
                    if (hkIndex == -1) {
                        Logger.WriteLine($"Error, could not find keybind action: {EditId}");
                    }
                    else {
                        keybinds[hkIndex].SetKeybind(pressedKeys.Except(heldBeforeEdit).ToArray());
                    }
                    Logger.WriteLine($"Exiting keybind edit mode.");
                    EditId = null;
                }
                pressedKeys.Remove(keyCode);
            }
        }

        public static void Stop() {
            Logger.WriteLine("Stopping KeybindService...");

            GamepadService.Stop();
            keybinds.Clear();
            globalHook.KeyPressed -= OnKeyPressed;
            globalHook.KeyReleased -= OnKeyReleased;
            globalHook.MousePressed -= OnMousePressed;
            globalHook.MouseReleased -= OnMouseReleased;
            globalHook.Dispose();
        }
    }
}
