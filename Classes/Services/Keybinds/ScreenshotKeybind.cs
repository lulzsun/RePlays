using RePlays.Services;

namespace RePlays.Classes.Services.Keybinds {
    public class ScreenshotKeybind : Keybind {
        public ScreenshotKeybind() {
            Id = "TakeScreenshot";
            DefaultKeys = ["F10"];
            SetKeybind();
        }
        public override void Action() {
            _ = ScreenshotService.Capture(inFront: true);
        }
    }
}