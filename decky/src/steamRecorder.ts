// Drives Steam's own game recorder for RePlays, which calls these through Decky Loader's
// "execute_in_tab" (see SteamRecorder.cs). The service behind it is Steam's internal one, found
// by its shape, so a Steam update can take it away: every call then answers with an error and
// RePlays records with libobs instead.

import { callable } from "@decky/api";

interface Reply {
  ok: boolean;
  error?: string;
  clipId?: string;
  folder?: string;
  durationMs?: number;
  progress?: number;
  done?: boolean;
}

// What RePlays records at, see its capture settings.
interface Quality {
  height: number;
  fps: number;
  mbps: number;
}

const MODE_SETTING = "gamerecording_background_mode";
const FOLDER_SETTING = "gamerecording_background_path";
const HEIGHT_SETTING = "gamerecording_video_maxheight";
const FPS_SETTING = "gamerecording_max_fps";
const BITRATE_SETTING = "gamerecording_video_bitrate";
// Steam's bitrates are these four, in kbps for a video up to 800, 1080, 1440 and 2160 lines.
const BITRATES: [string, number[]][] = [
  ["preset_low", [3750, 6000, 11000, 19000]],
  ["preset_medium", [5600, 9000, 16500, 28500]],
  ["preset_default", [7500, 12000, 22000, 38000]],
  ["preset_ultra", [12000, 24000, 32000, 50000]],
];
const MODE_OFF = 0;
const MODE_MANUAL = 2;
const OK = 1;

const sleep = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

let service: any;
function findService(): any {
  service ??= (window as any).DFL?.findVar?.(
    (value: any) =>
      value &&
      (typeof value === "object" || typeof value === "function") &&
      typeof value.StartRecording === "function" &&
      typeof value.RegisterForNotifyClipCreated === "function",
  );
  return service;
}

function setting(name: string): [any, (value: any) => void] | null {
  const found = (window as any).settingsStore?.GetClientSetting?.(name);
  return Array.isArray(found) && typeof found[1] === "function" ? (found as [any, (value: any) => void]) : null;
}

// Steam's settings as they were before RePlays changed them for a recording. Kept in storage
// too, for when Steam does not live to see the recording end.
const changed = new Map<string, any>();
const CHANGED = "replays.steamSettingsBefore";

function remember() {
  if (changed.size > 0) localStorage.setItem(CHANGED, JSON.stringify([...changed]));
  else localStorage.removeItem(CHANGED);
}

function change(name: string, value: any) {
  const found = setting(name);
  if (!found || found[0] === value) return;
  if (!changed.has(name)) changed.set(name, found[0]);
  remember();
  found[1](value);
}

function restore() {
  for (const [name, value] of changed) {
    const found = setting(name);
    if (!found) continue;
    found[1](value);
    changed.delete(name);
  }
  remember();
}

function bitrate(quality: Quality): string {
  const size = quality.height >= 2160 ? 3 : quality.height >= 1440 ? 2 : quality.height >= 1080 ? 1 : 0;
  const nearest = (preset: [string, number[]]) => Math.abs(preset[1][size] - quality.mbps * 1000);
  return BITRATES.reduce((best, preset) => (nearest(preset) < nearest(best) ? preset : best))[0];
}

// What is being recorded for RePlays, and what to undo once it has its video.
let session: { gameId: string; clip: any; listener: any } | null = null;
// Games with recordings of the user's own in Steam, and games with only RePlays's to clear out.
const keep = new Set<string>();
const leftovers = new Set<string>();
let lifetimeListener: any;
const exports = new Map<string, Reply>();
let exportListener: any;

function endSession() {
  session?.listener?.unregister?.();
  session = null;
}

// Ends a recording that RePlays will not come back for. Its clip stays in Steam's library.
async function abandon() {
  const gameId = session?.gameId;
  endSession();
  if (!gameId) return;
  try {
    await findService()?.StopRecording({ game_id: gameId });
  } catch {}
}

const getRecording = callable<[], { recording: boolean }>("recording");
const getStatus = callable<[], { running: boolean }>("status");
let watchTimer: any;
let misses = 0;

// RePlays ends what it starts here. Should it die first, Steam would record on with RePlays's
// settings, so a recording it no longer knows of is ended for it.
async function watch() {
  if (!session && changed.size === 0) return void (misses = 0);
  let alive: boolean;
  try {
    alive = session ? (await getRecording()).recording : (await getStatus()).running;
  } catch {
    return;
  }
  misses = alive ? 0 : misses + 1;
  if (misses < 3) return;
  misses = 0;
  await abandon();
  restore();
}

// Settings left changed by a recording that Steam itself did not live to end.
async function recover() {
  try {
    for (const [name, value] of JSON.parse(localStorage.getItem(CHANGED) ?? "[]")) changed.set(name, value);
  } catch {}
  // Steam's settings are not there yet when it has only just started
  for (let attempt = 0; attempt < 60 && changed.size > 0 && !session; attempt++) {
    if (setting(MODE_SETTING)?.[0] !== undefined) return restore();
    await sleep(1000);
  }
}

async function start(gameId: string, quality?: Quality): Promise<Reply> {
  const recorder = findService();
  const mode = setting(MODE_SETTING);
  if (!recorder || !mode) return { ok: false, error: "Steam's recorder was not found" };
  await abandon();

  // Steam records on request only in its manual mode; in background mode it already records
  if (mode[0] !== MODE_OFF && mode[0] !== MODE_MANUAL) return { ok: false, error: "Steam is set to record in the background" };
  change(MODE_SETTING, MODE_MANUAL);
  if (quality) {
    change(HEIGHT_SETTING, quality.height);
    change(FPS_SETTING, quality.fps);
    change(BITRATE_SETTING, bitrate(quality));
  }

  if (!leftovers.has(gameId)) {
    const recorded = (await recorder.GetAppsWithBackgroundVideo({})).Body().toObject().apps ?? [];
    if (recorded.some((app: any) => app.game_id === gameId)) keep.add(gameId);
  }

  session = { gameId, clip: null, listener: null };
  // a game that quits ends its recording itself, and the clip is then only announced
  session.listener = recorder.RegisterForNotifyClipCreated((message: any) => {
    const summary = message.Body().toObject().summary;
    if (session && summary?.game_id === session.gameId) session.clip = summary;
    return OK;
  });

  // a mode that was just changed takes a moment to count
  let result = 0;
  for (let attempt = 0; attempt < 10; attempt++) {
    result = (await recorder.StartRecording({ game_id: gameId })).GetEResult();
    if (result === OK) return { ok: true };
    await sleep(300);
  }
  endSession();
  restore();
  return { ok: false, error: "Steam answered " + result };
}

// A clip as RePlays takes it over, which ends the session that waited for it.
function taken(clip: any): Reply {
  endSession();
  const folder = setting(FOLDER_SETTING)?.[0];
  return {
    ok: true,
    done: true,
    clipId: clip.clip_id,
    folder: folder ? folder + "/clips/" + clip.clip_id : undefined,
    durationMs: Number(clip.duration_ms),
  };
}

async function stop(gameId: string): Promise<Reply> {
  const recorder = findService();
  if (!recorder) return { ok: false, done: true, error: "Steam's recorder was not found" };
  const reply = await recorder.StopRecording({ game_id: gameId });
  const clip = reply.GetEResult() === OK ? reply.Body().toObject().summary : null;
  if (clip?.clip_id) return taken(clip);
  const error = "Steam answered " + reply.GetEResult();
  // a game that quit ended its recording itself. Steam announces that clip once it has put it
  // together, however long that takes: clip() hands it over then
  if (session?.gameId === gameId) {
    const folder = setting(FOLDER_SETTING)?.[0];
    return { ok: false, done: false, folder: folder ? folder + "/clips" : undefined, error };
  }
  restore();
  return { ok: false, done: true, error };
}

// The clip Steam has announced since stop(), if it has. With "giveUp" it is no longer waited for.
function clip(gameId: string, giveUp?: boolean): Reply {
  const waiting = session?.gameId === gameId;
  if (waiting && session!.clip?.clip_id) return taken(session!.clip);
  if (waiting && !giveUp) return { ok: false, done: false };
  if (waiting) endSession();
  restore();
  return { ok: false, done: true, error: "Steam announced no clip" };
}

// Starts writing the clip as an MP4, which takes a while: exportState() says how far it is.
function exportClip(clipId: string, path: string): Reply {
  const recorder = findService();
  if (!recorder) return { ok: false, error: "Steam's recorder was not found" };
  exportListener ??= recorder.RegisterForNotifyExportProgress((message: any) => {
    const { clip_id, progress } = message.Body().toObject();
    const state = exports.get(clip_id);
    if (state && !state.done) state.progress = progress;
    return OK;
  });
  const state: Reply = { ok: true, done: false, progress: 0 };
  exports.set(clipId, state);
  recorder.ExportClip({ clip_id: clipId, export_mp4_path: path, use_unique_filename: false }).then(
    (reply: any) => {
      state.done = true;
      state.ok = reply.GetEResult() === OK && reply.Body().toObject().result === OK;
      if (!state.ok) state.error = "Steam answered " + reply.GetEResult() + "/" + reply.Body().toObject().result;
    },
    (error: any) => {
      state.done = true;
      state.ok = false;
      state.error = String(error);
    },
  );
  return state;
}

function exportState(clipId: string): Reply {
  return exports.get(clipId) ?? { ok: false, done: true, error: "No such export" };
}

// Removes Steam's copy of a clip RePlays has taken, and puts Steam's setting back.
async function finish(clipId: string, remove: boolean): Promise<Reply> {
  exports.delete(clipId);
  let ok = true;
  if (remove) {
    ok = (await findService()?.DeleteClip({ clip_id: clipId }))?.GetEResult() === OK;
    const gameId = clipId.split("_")[1];
    if (gameId && !keep.has(gameId)) leftovers.add(gameId);
    clearLeftovers();
  }
  restore();
  return { ok };
}

function isRunning(gameId: string): boolean {
  const apps = (window as any).SteamUIStore?.RunningApps ?? [];
  return apps.some((app: any) => String(app.appid) === gameId);
}

// Besides the clip, Steam keeps what it recorded of a game until it is told to drop it all.
// That takes the game's timeline with it, so it waits until the game has quit.
function clearLeftovers() {
  for (const gameId of leftovers) {
    if (session?.gameId === gameId || isRunning(gameId)) continue;
    leftovers.delete(gameId);
    findService()?.ManuallyDeleteRecordingsForApps({ game_ids: [gameId] });
  }
}

export function installSteamRecorder() {
  (window as any).RePlaysSteam = { start, stop, clip, exportClip, exportState, finish };
  recover();
  watchTimer = setInterval(watch, 5000);
  // a while after a game quits, for RePlays to have taken what it wants of it first
  lifetimeListener = (window as any).SteamClient?.GameSessions?.RegisterForAppLifetimeNotifications?.((app: any) => {
    if (!app.bRunning) setTimeout(clearLeftovers, 15000);
  });
}

export function removeSteamRecorder() {
  clearInterval(watchTimer);
  abandon();
  restore();
  exportListener?.unregister?.();
  exportListener = undefined;
  lifetimeListener?.unregister?.();
  lifetimeListener = undefined;
  delete (window as any).RePlaysSteam;
}
