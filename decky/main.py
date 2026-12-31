"""Backend of the RePlays plugin for Decky Loader.

RePlays is a desktop app (a flatpak). A Game Mode session starts no desktop apps, so this
starts it there, without a window, and stops it again when the plugin is unloaded. The
plugin's panel then opens RePlays's web interface in Steam's browser.
"""
from __future__ import annotations

import asyncio
import json
import os
import shutil
import subprocess
import time
import urllib.request

import decky

APP_ID = "io.github.lulzsun.RePlays"
URL = "http://127.0.0.1:3001/"
SETTINGS = os.path.join(decky.DECKY_USER_HOME, ".var", "app", APP_ID, "config", "RePlays", "userSettings.json")


def _env() -> dict:
    """The user's session environment, which Decky runs its plugins without."""
    env = dict(os.environ)
    # Decky's own bundled libraries, which would break the programs started from here
    original = env.pop("LD_LIBRARY_PATH_ORIG", None)
    env.pop("LD_LIBRARY_PATH", None)
    if original:
        env["LD_LIBRARY_PATH"] = original
    runtime_dir = env.setdefault("XDG_RUNTIME_DIR", "/run/user/%d" % os.getuid())
    env.setdefault("DBUS_SESSION_BUS_ADDRESS", "unix:path=%s/bus" % runtime_dir)
    # Steam's own X display in a gamescope session
    env.setdefault("DISPLAY", ":0")
    env.setdefault("XDG_CURRENT_DESKTOP", "gamescope")
    return env


def _flatpak() -> str | None:
    return shutil.which("flatpak") or ("/usr/bin/flatpak" if os.path.exists("/usr/bin/flatpak") else None)


def _is_running() -> bool:
    try:
        with urllib.request.urlopen(URL, timeout=2) as response:
            return response.status == 200
    except Exception:
        return False


def _recording(action: str | None = None) -> dict:
    """Starts or stops the recording when asked to, then says what is being recorded."""
    try:
        if action:
            # the header is what RePlays tells its own interface's requests by
            request = urllib.request.Request(URL + "recording/" + action, data=b"", headers={"HX-Request": "true"})
            urllib.request.urlopen(request, timeout=30).close()
        # the recording starts and ends a moment after it is asked to
        for _ in range(20 if action else 1):
            with urllib.request.urlopen(URL + "recording/status", timeout=2) as response:
                status = json.load(response)
            if not action or status["recording"] == (action == "start"):
                break
            time.sleep(0.5)
        return status
    except Exception:
        return {"recording": False, "game": None, "seconds": 0}


def _starts_with_system() -> bool:
    """RePlays's own setting for it, which is on until it is turned off."""
    try:
        with open(SETTINGS, encoding="utf-8") as file:
            return json.load(file)["generalSettings"]["launchStartup"] is not False
    except Exception:
        return True


def _is_installed() -> bool:
    flatpak = _flatpak()
    if not flatpak:
        return False
    result = subprocess.run([flatpak, "info", APP_ID], env=_env(), stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    return result.returncode == 0


class Plugin:
    process: subprocess.Popen | None = None

    watcher: asyncio.Task | None = None
    starter: asyncio.Task | None = None

    async def _main(self):
        loop = asyncio.get_running_loop()
        self.watcher = loop.create_task(self._watch())
        if _starts_with_system():
            self.starter = loop.create_task(self._start_with_system())

    async def _unload(self):
        for task in (self.watcher, self.starter):
            if task:
                task.cancel()
        await self.stop()

    async def _start_with_system(self):
        """Starts RePlays as the system comes up. Decky loads its plugins while the session is
        still starting, when RePlays may not start in it yet, so it is tried again for a while."""
        for _ in range(18):
            if await self.start():
                return
            await asyncio.sleep(10)

    async def _watch(self):
        """Tells the frontend when a recording starts or ends, for it to show a notification."""
        loop = asyncio.get_running_loop()
        last = None
        while True:
            status = await loop.run_in_executor(None, _recording)
            if last is not None and status["recording"] != last["recording"]:
                # one that ended no longer says which game it was of
                await decky.emit("recording_changed", status["recording"], (status if status["recording"] else last)["game"])
            last = status
            await asyncio.sleep(1)

    async def status(self) -> dict:
        loop = asyncio.get_running_loop()
        running = await loop.run_in_executor(None, _is_running)
        installed = running or await loop.run_in_executor(None, _is_installed)
        return {"installed": installed, "running": running, "url": URL}

    async def recording(self) -> dict:
        return await asyncio.get_running_loop().run_in_executor(None, _recording)

    async def set_recording(self, on: bool) -> dict:
        return await asyncio.get_running_loop().run_in_executor(None, _recording, "start" if on else "stop")

    async def start(self) -> bool:
        """Starts RePlays unless it already runs, and waits for its interface."""
        loop = asyncio.get_running_loop()
        if await loop.run_in_executor(None, _is_running):
            return True
        flatpak = _flatpak()
        if not flatpak or not await loop.run_in_executor(None, _is_installed):
            decky.logger.warning("RePlays (%s) is not installed", APP_ID)
            return False
        if self.process is None or self.process.poll() is not None:
            # lets RePlays update itself: it asks flatpak to, and nothing in a gamescope
            # session can put flatpak's question about that to the user
            subprocess.run([flatpak, "permission-set", "flatpak", "updates", APP_ID, "yes"], env=_env(),
                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            log = open(os.path.join(decky.DECKY_PLUGIN_LOG_DIR, "replays.log"), "w")
            self.process = subprocess.Popen(
                [flatpak, "run", APP_ID, "--headless"], env=_env(), stdout=log, stderr=subprocess.STDOUT
            )
            decky.logger.info("Started RePlays, pid %d", self.process.pid)
        for _ in range(30):
            await asyncio.sleep(1)
            if await loop.run_in_executor(None, _is_running):
                return True
            if self.process.poll() is not None:
                decky.logger.error("RePlays exited with code %s: %s", self.process.returncode, self._last_output())
                return False
        return False

    @staticmethod
    def _last_output() -> str:
        try:
            with open(os.path.join(decky.DECKY_PLUGIN_LOG_DIR, "replays.log"), encoding="utf-8", errors="replace") as log:
                return " | ".join(log.read().strip().splitlines()[-5:])
        except Exception:
            return ""

    async def stop(self) -> bool:
        """Stops RePlays if this plugin started it."""
        if self.process is None:
            return False
        flatpak = _flatpak()
        if flatpak:
            # ends everything in the sandbox, which ending "flatpak run" alone may not. RePlays
            # may also have restarted itself since, and no longer be the process started here
            subprocess.run([flatpak, "kill", APP_ID], env=_env(), stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            if self.process.poll() is None:
                try:
                    self.process.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    self.process.kill()
        self.process = None
        decky.logger.info("Stopped RePlays")
        return True
