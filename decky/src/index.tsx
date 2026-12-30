import {
  ButtonItem,
  Field,
  GamepadButton,
  Navigation,
  PanelSection,
  PanelSectionRow,
  findModuleChild,
  staticClasses,
} from "@decky/ui";
import { addEventListener, callable, definePlugin, executeInTab, fetchNoCors, removeEventListener, routerHook, toaster, useQuickAccessVisible } from "@decky/api";
import { useEffect, useState } from "react";
import { FaCamera, FaVideo } from "react-icons/fa";
import { installSteamRecorder, removeSteamRecorder } from "./steamRecorder";

// Mirrors Plugin.status() in main.py.
interface Status {
  installed: boolean;
  running: boolean;
  url: string;
}

// Mirrors RePlays's recording/status route.
interface Recording {
  recording: boolean;
  saving?: boolean;
  game: string | null;
  seconds: number;
}

const getStatus = callable<[], Status>("status");
const startApp = callable<[], boolean>("start");
const getRecording = callable<[], Recording>("recording");
const setRecording = callable<[on: boolean], Recording>("set_recording");

const ROUTE = "/replays";
const DEFAULT_URL = "http://127.0.0.1:3001/";
// The title RePlays gives the page it is asked for with "?decky=id", which is how it is found again.
const tabTitle = (id: string) => `RePlays (Decky ${id})`;

// Steam's buttons as their indexes on a standard pad, which is what RePlays's interface knows.
const BUTTONS: Record<number, number> = {
  [GamepadButton.OK]: 0,
  [GamepadButton.CANCEL]: 1,
  [GamepadButton.SECONDARY]: 2,
  [GamepadButton.OPTIONS]: 3,
  [GamepadButton.BUMPER_LEFT]: 4,
  [GamepadButton.BUMPER_RIGHT]: 5,
  [GamepadButton.TRIGGER_LEFT]: 6,
  [GamepadButton.TRIGGER_RIGHT]: 7,
  [GamepadButton.SELECT]: 8,
  [GamepadButton.START]: 9,
  [GamepadButton.DIR_UP]: 12,
  [GamepadButton.DIR_DOWN]: 13,
  [GamepadButton.DIR_LEFT]: 14,
  [GamepadButton.DIR_RIGHT]: 15,
};

let pageUrl = DEFAULT_URL;

// Steam's own component for a browser view, the one its store and web pages are shown in.
let browserContainer: any;
function findBrowserContainer() {
  const isIt = (value: any) => {
    if (typeof value !== "function") return false;
    const source = Function.prototype.toString.call(value);
    return source.includes("displayURLBar") && source.includes("BExternalTriggeredLoad()");
  };
  // newer Steam builds keep it inside a module, where only the loader's newer search reaches
  browserContainer ??=
    (window as any).DFL?.findVar?.(isIt) ??
    findModuleChild((mod: any) => {
      if (typeof mod !== "object") return undefined;
      for (const prop in mod) if (isIt(mod[prop])) return mod[prop];
      return undefined;
    });
  return browserContainer;
}

function windowInstance(): any {
  return (window as any).SteamUIStore?.WindowStore?.GamepadUIMainWindowInstance;
}

// Steam shows a web page no gamepad. It does pass the buttons on to its own pages that ask for
// them, over a channel no other page can reach. So the view is marked as such a page here, and
// the buttons Steam then hands over are given to RePlays's page by running script in it.
function createBrowser(url: string): any {
  // of its own, so that no other view of RePlays, in Steam's browser or left behind, is taken for it
  const id = Math.random().toString(36).slice(2, 10);
  const browser = windowInstance().CreateBrowserView("RePlays");
  const bridge = browser.m_gamepadBridge;
  const setLevel = bridge.SetGameInputSupportLevel.bind(bridge);
  // 4 is "full" support. Every load resets the level, so whatever is asked for, it stays.
  bridge.SetGameInputSupportLevel = () => setLevel(4, "RePlays");

  browser.ForwardGamepadEventDetail = (type: string, detail: { button: number; is_repeat?: boolean }) => {
    const index = BUTTONS[detail.button];
    if (index === undefined) return;
    const pressed = type === "vgp_onbuttondown";
    const repeat = detail.is_repeat === true;
    // lets a press start a video, as a click would
    browser.GetBrowser()?.NotifyUserActivation?.();
    const press = executeInTab(tabTitle(id), false, `window.Gamepad ? Gamepad.remote(${index}, ${pressed}, ${repeat}) : false`);
    // B leaves the page once there is nothing in it left to go back from, or nothing answers
    if (index === 1 && pressed && !repeat) {
      press.then(
        (reply) => reply?.success && reply.result === true || Navigation.NavigateBack(),
        () => Navigation.NavigateBack(),
      );
    }
  };

  const address = new URL(url);
  address.searchParams.set("decky", id);
  browser.LoadURL(address.toString());
  return browser;
}

function Page() {
  const Browser = findBrowserContainer();
  // made once the page is up, so that one that fails to render leaves no view behind
  const [browser, setBrowser] = useState<any>(null);
  useEffect(() => {
    const view = createBrowser(pageUrl);
    setBrowser(view);
    return () => view.Destroy();
  }, []);

  // Steam places the view once, while the page is still sliding in at a smaller scale, and
  // again only when the space for it changes. So it is changed by a pixel and back, a few times
  // over, as how long the slide takes is Steam's to decide.
  const [nudges, setNudges] = useState(0);
  useEffect(() => {
    const timers = [500, 1000, 2000, 3000, 5000, 6000].map((ms) => setTimeout(() => setNudges((n) => n + 1), ms));
    return () => timers.forEach(clearTimeout);
  }, []);

  // below Steam's header, and over its footer: the page has one of its own for the buttons
  const bounds = { position: "absolute", top: 40, bottom: nudges % 2, left: 0, right: 0, display: "flex", flexDirection: "column" } as const;
  if (browser === null) return null;
  return (
    <div style={bounds}>
      <Browser browser={browser} visible={true} autoFocus={true} hideForModals={true} />
    </div>
  );
}

function duration(seconds: number) {
  const pad = (n: number) => n.toString().padStart(2, "0");
  const hours = Math.floor(seconds / 3600);
  return (hours > 0 ? hours + ":" : "") + pad(Math.floor(seconds / 60) % 60) + ":" + pad(seconds % 60);
}

function Content() {
  const visible = useQuickAccessVisible();
  const [status, setStatus] = useState<Status | null>(null);
  const [recording, setRecordingState] = useState<Recording | null>(null);
  const [starting, setStarting] = useState(false);
  const [switching, setSwitching] = useState(false);
  const [shooting, setShooting] = useState(false);

  useEffect(() => {
    if (!visible) return;
    let alive = true;
    const refresh = () => {
      getStatus().then((s) => alive && setStatus(s), () => {});
      getRecording().then((r) => alive && setRecordingState(r), () => {});
    };
    refresh();
    const timer = setInterval(refresh, 1000);
    return () => {
      alive = false;
      clearInterval(timer);
    };
  }, [visible]);

  const ensureRunning = async () => {
    if (status?.running) return true;
    setStarting(true);
    const running = await startApp().catch(() => false);
    setStarting(false);
    if (!running) toaster.toast({ title: "RePlays", body: "RePlays could not be started." });
    return running;
  };

  const open = async () => {
    if (!(await ensureRunning())) return;
    pageUrl = status?.url ?? DEFAULT_URL;
    Navigation.CloseSideMenus();
    // without Steam's pieces for it, its plain browser still shows the page, for touch and pointer
    if (windowInstance()?.CreateBrowserView && findBrowserContainer()) Navigation.Navigate(ROUTE);
    else Navigation.NavigateToExternalWeb(pageUrl);
  };

  const toggle = async () => {
    setSwitching(true);
    if (await ensureRunning()) await setRecording(!recording?.recording).then(setRecordingState, () => {});
    setSwitching(false);
  };

  const screenshot = async () => {
    setShooting(true);
    if (await ensureRunning()) {
      // this menu is on screen too, and takes a moment to slide away
      Navigation.CloseSideMenus();
      await new Promise((resolve) => setTimeout(resolve, 700));
      // the header is what RePlays tells its own interface's requests by
      const request = { method: "POST", headers: { "HX-Request": "true" }, body: "" };
      const saved = await fetchNoCors((status?.url ?? DEFAULT_URL) + "screenshot", request).then((r) => r.ok, () => false);
      toaster.toast({
        title: saved ? "Screenshot saved" : "No screenshot taken",
        body: saved ? "RePlays" : "There is no game on screen.",
        icon: <FaCamera />,
        duration: 3000,
      });
    }
    setShooting(false);
  };

  const state =
    status === null ? "…" : !status.installed ? "Not installed" : status.running ? "Running" : starting ? "Starting…" : "Stopped";

  if (status?.installed === false) {
    return (
      <PanelSection>
        <PanelSectionRow>
          <Field label="RePlays" focusable={false}>
            {state}
          </Field>
        </PanelSectionRow>
        <PanelSectionRow>
          <Field focusable={false} description="Install the RePlays flatpak from Desktop Mode, then come back here." />
        </PanelSectionRow>
      </PanelSection>
    );
  }

  return (
    <PanelSection>
      <PanelSectionRow>
        <Field label="RePlays" focusable={false}>
          {state}
        </Field>
      </PanelSectionRow>
      <PanelSectionRow>
        <Field label="Recording" description={recording?.recording ? recording.game : undefined} focusable={false}>
          {recording?.saving ? "Saving…" : recording?.recording ? duration(recording.seconds) : "Not recording"}
        </Field>
      </PanelSectionRow>
      <PanelSectionRow>
        <ButtonItem layout="below" disabled={status === null || starting || switching || recording?.saving} onClick={toggle}>
          {recording?.recording ? "Stop recording" : "Start recording"}
        </ButtonItem>
      </PanelSectionRow>
      <PanelSectionRow>
        <ButtonItem layout="below" disabled={status === null || starting || shooting} onClick={screenshot}>
          Take screenshot
        </ButtonItem>
      </PanelSectionRow>
      <PanelSectionRow>
        <ButtonItem layout="below" disabled={status === null || starting} onClick={open}>
          Open RePlays
        </ButtonItem>
      </PanelSectionRow>
    </PanelSection>
  );
}

export default definePlugin(() => {
  routerHook.addRoute(ROUTE, Page, { exact: true });
  installSteamRecorder();

  // sent by Plugin._watch() in main.py
  const onRecordingChanged = addEventListener<[recording: boolean, game: string | null]>("recording_changed", (recording, game) => {
    toaster.toast({
      title: recording ? "Recording started" : "Recording saved",
      body: game ?? "RePlays",
      icon: <FaVideo />,
      duration: 3000,
    });
  });

  return {
    name: "RePlays",
    titleView: <div className={staticClasses.Title}>RePlays</div>,
    content: <Content />,
    icon: <FaVideo />,
    onDismount() {
      routerHook.removeRoute(ROUTE);
      removeSteamRecorder();
      removeEventListener("recording_changed", onRecordingChanged);
    },
  };
});
