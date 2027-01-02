"""
How the speaker is set, which is decided on the website (docs/SPEAKERS.md §4). It says how it is, and is
told how it should be, each time it connects and whenever that changes. What it's told is checked and
tried, and anything that doesn't work is put back: a wrong choice mustn't need a trip to the Pi.
"""

import hashlib
import json
import logging
import re
import subprocess
import sys
import threading
from collections.abc import Callable, Iterator
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass, field, replace
from pathlib import Path

from . import audio, config
from .api import ApiError, Event, FamiliarApi
from .config import Config
from .detect import WakeModel

log = logging.getLogger(__name__)

# What a wake word is called becomes a file's name, so it's one of these and nothing else.
BUILT_IN = re.compile(r"[a-z0-9_]{1,40}")
UPLOADED = re.compile(r"custom-[0-9a-f]{32}")

MAX_MODEL = 300 * 1024

# A request that fails is tried again this many times, then not until it next connects.
TRIES = 5
TRY_AGAIN_SECONDS = 5.0

MICROPHONE_GONE = "Nothing's coming from its microphone. Is it plugged in?"


@dataclass
class Change:
    """New settings, with their wake words loaded and ready: what's left is to try the sound card."""

    revision: int
    settings: Config
    wake: WakeModel | None
    problems: list[str] = field(default_factory=list)


class Remote:
    def __init__(self, api: FamiliarApi, folder: Path, settings: Config, load_wake: Callable[[list[str]], WakeModel],
                 version: str = "", microphone: Callable[[str], Iterator[bytes]] = audio.microphone,
                 devices: Callable[[str], list[dict]] = audio.devices, try_loudspeaker: Callable[[str], bool] = audio.works,
                 check: Callable[[Path], bool] | None = None):
        self.settings = settings
        self._api = api
        self._folder = folder
        self._load_wake = load_wake
        self._version = version
        self._microphone = microphone
        self._devices = devices
        self._try_loudspeaker = try_loudspeaker
        self._check = check or loads_safely
        self._id: str | None = None
        self._state = config.load_state(folder)
        self._trouble: str | None = None
        self._pending: Change | None = None
        self._session = None
        self._worker = ThreadPoolExecutor(1, thread_name_prefix="settings")
        self._stop = threading.Event()

    # The event stream's thread

    def on_event(self, event: Event) -> None:
        if event.type == "ready":
            self._worker.submit(self.sync)
        elif event.type == "speaker" and self._id in (None, event.data["speakerId"]):
            action = event.data["action"]
            if action == "chime" and self._session and self._id:
                self._session.chime()
            elif action not in ("others", "alone"):
                self._worker.submit(self.sync)

    # Its own thread

    def sync(self) -> None:
        """Says how it is, and gets ready whatever's changed."""
        try:
            for attempt in range(1, TRIES + 1):
                try:
                    self._prepare(self._api.report(self._report()))
                    return
                except ApiError as error:
                    if error.status in (404, 405):
                        # A server from before speakers had settings there. It's set by its own file, as it was.
                        log.info("The server doesn't look after settings yet")
                        return
                    log.warning("Couldn't get its settings: %s", error)
                    if error.status < 500:
                        return
                except OSError as error:
                    log.warning("Couldn't get its settings: %s", error)
                if self._stop.wait(TRY_AGAIN_SECONDS * attempt):
                    return
        except Exception:
            # Whatever's wrong with them, it goes on as it is.
            log.exception("Couldn't follow its settings")

    def _report(self) -> dict:
        s = self.settings
        return {
            "version": self._version,
            "revision": self._state["revision"],
            "problem": self._trouble or self._state["problem"],
            "microphones": self._devices("arecord"),
            "loudspeakers": self._devices("aplay"),
            # Where the server starts from, for a speaker it hasn't met.
            "settings": {"name": s.name, "wakeWords": s.wake_words, "sounds": s.sounds, "followUp": s.follow_up,
                         "microphone": s.microphone, "loudspeaker": s.speaker},
        }

    def _prepare(self, setup: dict) -> None:
        self._id = setup["id"]
        revision = int(setup["revision"])
        if revision == self._state["revision"] or (self._pending and self._pending.revision == revision):
            return

        problems: list[str] = []
        now = self.settings
        new = replace(
            now,
            name=str(setup["name"]),
            volume=min(100, max(0, int(setup["volume"]))),
            sounds=bool(setup["sounds"]),
            follow_up=bool(setup["followUp"]),
            microphone=self._device("arecord", setup["microphone"], now.microphone, "microphone", problems),
            speaker=self._device("aplay", setup["loudspeaker"], now.speaker, "loudspeaker", problems),
        )

        wake = None
        files = {f["key"]: f for f in setup["files"]}
        words = [str(w) for w in setup["wakeWords"]]
        if words and words != now.wake_words:
            try:
                for word in words:
                    self._fetch(word, files)
                wake = self._load_wake(words)
                new.wake_word = words
            except (ValueError, KeyError) as error:
                log.warning("Couldn't use those wake words: %s", error)
                problems.append("It couldn't use one of those wake words, so it's listening for what it was before.")
        self._pending = Change(revision, new, wake, problems)

    def _device(self, program: str, wanted: str, now: str, kind: str, problems: list[str]) -> str:
        """Only one that's there: it's put on a command line."""
        if wanted in (now, "default") or any(d["id"] == wanted for d in self._devices(program)):
            return wanted
        problems.append(f"That {kind} isn't plugged in, so it's using the one from before.")
        return now

    def _fetch(self, word: str, files: dict[str, dict]) -> None:
        """Has an uploaded wake word's model here, and sure that it loads."""
        if BUILT_IN.fullmatch(word):
            return
        if not UPLOADED.fullmatch(word):
            raise ValueError("that isn't a wake word's name")

        about = files[word]
        folder = config.wake_word_folder(self._folder)
        model, manifest = folder / f"{word}.tflite", folder / f"{word}.json"
        if manifest.exists() and model.exists() and _sha256(model.read_bytes()) == about["sha256"]:
            return

        data = self._api.wake_word(word.removeprefix("custom-"), MAX_MODEL)
        if _sha256(data) != about["sha256"]:
            raise ValueError("the model didn't arrive as it was sent")
        folder.mkdir(parents=True, exist_ok=True)
        manifest.unlink(missing_ok=True)
        model.write_bytes(data)
        # The .json last, and only once it has loaded: without it, the wake word isn't there.
        trial = folder / "trial.json"
        trial.write_text(json.dumps({
            "type": "micro", "wake_word": str(about["phrase"]), "model": model.name, "trained_languages": ["en"],
            "micro": {"probability_cutoff": float(about["cutoff"]), "sliding_window_size": int(about["window"])},
        }), encoding="utf-8")
        if not self._check(trial):
            trial.unlink()
            model.unlink()
            raise ValueError("the model doesn't load")
        trial.replace(manifest)

    # The microphone's thread

    def run(self, session) -> None:
        """Listens for as long as the program runs, and changes what it's listening with when it's told to."""
        self._session = session
        while not self._stop.is_set():
            frames = self._microphone(self.settings.microphone)
            heard = False
            for frame in frames:
                if not heard:
                    heard = True
                    self._trouble_is(None)
                session.on_frame(frame)
                if self._stop.is_set() or (self._pending and session.idle):
                    break
            frames.close()
            if self._stop.is_set():
                return
            if self._pending and (session.idle or not heard):
                self._apply(session)
            else:
                log.warning("The microphone stopped. Trying it again.")
                if not heard:
                    self._trouble_is(MICROPHONE_GONE)
                self._stop.wait(3)

    def stop(self) -> None:
        self._stop.set()

    def _trouble_is(self, trouble: str | None) -> None:
        if trouble != self._trouble:
            self._trouble = trouble
            self._worker.submit(self.sync)

    def _apply(self, session) -> None:
        change, self._pending = self._pending, None
        now, new, problems = self.settings, change.settings, change.problems
        if new.microphone != now.microphone and not self._hears(new.microphone):
            new.microphone = now.microphone
            problems.append("Nothing came from that microphone, so it's using the one from before.")
        if new.speaker != now.speaker and not self._try_loudspeaker(new.speaker):
            new.speaker = now.speaker
            problems.append("That loudspeaker didn't work, so it's using the one from before.")

        session.change(wake=change.wake, sounds=new.sounds, follow_up=new.follow_up, volume=new.volume)
        self.settings = new
        config.save(self._folder, new)
        self._state = {"revision": change.revision, "problem": " ".join(problems) or None}
        config.save_state(self._folder, self._state)
        log.info("Set from the website: %s%s", new.name, f" ({self._state['problem']})" if problems else "")
        self._worker.submit(self.sync)

    def _hears(self, device: str) -> bool:
        frames = self._microphone(device)
        try:
            return next(frames, None) is not None
        finally:
            frames.close()


def loads_safely(manifest: Path) -> bool:
    """
    Tries a wake word in a program of its own. TensorFlow doesn't check a model much, and a bad one can
    take the whole program down with it - which would then start again, load it again, and never stop.
    """
    command = [sys.executable, "-m", "familiar_speaker", "check-wake-word", str(manifest)]
    try:
        return subprocess.run(command, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=90).returncode == 0
    except subprocess.TimeoutExpired:
        return False


def _sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()
