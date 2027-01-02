"""
The microphone and the speaker, through ALSA's own programs (arecord, aplay) and mpg123: they come
with Raspberry Pi OS or its packages, so there's no audio library to build on a Pi.
"""

import array
import functools
import io
import logging
import math
import queue
import subprocess
import threading
import time
import wave
from collections.abc import Callable, Iterator
from dataclasses import dataclass
from typing import Protocol

from .detect import FRAME_BYTES, SAMPLE_RATE

log = logging.getLogger(__name__)

# What everything is played at: 48 kHz stereo, which every sound card takes.
PLAY_RATE = 48_000
PLAY_BYTES_PER_SECOND = PLAY_RATE * 2 * 2
CHUNK = PLAY_BYTES_PER_SECOND // 50

# How far what's been written is ahead of what's been heard: aplay's own buffer, and the pipe to it.
OUTPUT_BUFFER_MS = 150
PIPE_BYTES = 4096

FIRST_SOUND_SECONDS = 8.0


def wav(pcm: bytes) -> bytes:
    """16 kHz mono 16-bit samples as a WAV file."""
    out = io.BytesIO()
    with wave.open(out, "wb") as file:
        file.setnchannels(1)
        file.setsampwidth(2)
        file.setframerate(SAMPLE_RATE)
        file.writeframes(pcm)
    return out.getvalue()


def tone(notes: list[tuple[float, float]], level: float = 0.12) -> bytes:
    """Soft notes one after another - (hertz, seconds) each - ready to play."""
    samples = array.array("h")
    for hertz, seconds in notes:
        count = int(PLAY_RATE * seconds)
        for i in range(count):
            # In quickly and out slowly, so it doesn't click.
            shape = min(1.0, i / (PLAY_RATE * 0.01)) * (1 - i / count) ** 2
            value = int(32767 * level * shape * math.sin(2 * math.pi * hertz * i / PLAY_RATE))
            samples.extend((value, value))
    return samples.tobytes()


LISTENING = tone([(660, 0.07), (880, 0.12)])
DIDNT_CATCH = tone([(440, 0.09), (330, 0.16)])
CHIME = tone([(880, 0.25), (1318.5, 0.7)], level=0.25)


@functools.lru_cache(maxsize=8)
def quieter(pcm: bytes, volume: int) -> bytes:
    """A tone at this volume, 0-100. Kept: a chime takes a Pi 2B a quarter of a second."""
    if volume >= 100:
        return pcm
    samples = array.array("h", pcm)
    gain = _gain(volume)
    return array.array("h", (int(s * gain) for s in samples)).tobytes()


def _gain(volume: int) -> float:
    """Ears hear in ratios: squared, half way along the slider sounds about half as loud."""
    return (min(100, max(0, volume)) / 100) ** 2


def devices(program: str) -> list[dict]:
    """
    What `arecord` or `aplay` can use, to choose from. Only the "plughw" ones: they take any rate, and
    the rest are other ways to the same cards.
    """
    try:
        listed = subprocess.run([program, "-L"], stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=10).stdout
    except (OSError, subprocess.SubprocessError):
        return []
    return parse_devices(listed.decode("utf-8", "replace"))


def parse_devices(listed: str) -> list[dict]:
    found: list[dict] = []
    lines = listed.splitlines()
    for line, after in zip(lines, [*lines[1:], ""]):
        if line.startswith("plughw:"):
            # "bcm2835 Headphones, bcm2835 Headphones": the card, then the part of it.
            card = after.strip().split(", ")[0] if after.startswith(" ") else ""
            found.append({"id": line.strip(), "name": card or line.strip()})
    return found


def works(device: str) -> bool:
    """Plays the little tone through a loudspeaker, to try it."""
    command = ["aplay", "-q", "-D", device, "-t", "raw", "-f", "S16_LE", "-r", str(PLAY_RATE), "-c", "2"]
    try:
        return subprocess.run(command, input=LISTENING, timeout=10).returncode == 0
    except (OSError, subprocess.SubprocessError):
        return False


def microphone(device: str) -> Iterator[bytes]:
    """The microphone, a frame at a time, for as long as it's there."""
    command = ["arecord", "-q", "-D", device, "-t", "raw", "-f", "S16_LE", "-r", str(SAMPLE_RATE), "-c", "1"]
    process = subprocess.Popen(command, stdout=subprocess.PIPE)
    # One that opens and then says nothing at all would be waited on for ever.
    silent = threading.Timer(FIRST_SOUND_SECONDS, process.kill)
    silent.start()
    try:
        while len(frame := process.stdout.read(FRAME_BYTES)) == FRAME_BYTES:
            silent.cancel()
            yield frame
    finally:
        silent.cancel()
        process.kill()
        process.wait()


def decode(mp3: bytes, volume: int = 100) -> bytes:
    command = ["mpg123", "-q", "-s", "-f", str(max(1, int(32768 * _gain(volume)))), "-r", str(PLAY_RATE), "--stereo", "-e", "s16", "-"]
    return subprocess.run(command, input=mp3, stdout=subprocess.PIPE, check=True, timeout=30).stdout


class Output(Protocol):
    def write(self, pcm: bytes) -> None: ...
    def finish(self) -> None: ...
    def cut(self) -> None: ...


class Aplay:
    """One stretch of sound. `write` waits for room, `finish` until it's all been heard; `cut` is silence now."""

    def __init__(self, device: str):
        command = ["aplay", "-q", "-D", device, "-t", "raw", "-f", "S16_LE", "-r", str(PLAY_RATE), "-c", "2",
                   f"--buffer-time={OUTPUT_BUFFER_MS * 1000}"]
        self._process = subprocess.Popen(command, stdin=subprocess.PIPE, bufsize=0)
        try:
            import fcntl

            # A pipe holds a third of a second by default, which would blur what has been heard.
            fcntl.fcntl(self._process.stdin, fcntl.F_SETPIPE_SZ, PIPE_BYTES)
        except (ImportError, AttributeError, OSError):
            pass

    def write(self, pcm: bytes) -> None:
        view = memoryview(pcm)
        while view:
            view = view[self._process.stdin.write(view):]

    def finish(self) -> None:
        self._process.stdin.close()
        self._process.wait(timeout=10)

    def cut(self) -> None:
        self._process.kill()
        self._process.wait()


@dataclass
class Clip:
    """A sentence of a reply, or (with no reply) a tone."""

    pcm: Callable[[], bytes]
    reply_id: str | None = None
    text: str = ""


class Player:
    """
    Plays clips in order, and knows how much of a reply has been heard: that's what the stored reply
    is cut down to when someone talks over it (PLAN.md §3.2).
    """

    def __init__(self, open_output: Callable[[], Output], on_idle: Callable[[], None] = lambda: None):
        self._open = open_output
        self.on_idle = on_idle
        self._queue: queue.Queue[tuple[int, Clip]] = queue.Queue()
        self._lock = threading.Lock()
        self._generation = 0
        self._waiting = 0
        self._output: Output | None = None
        self._reply: str | None = None
        self._finished: list[str] = []
        self._current: tuple[Clip, float, float] | None = None
        threading.Thread(target=self._run, name="player", daemon=True).start()

    @property
    def busy(self) -> bool:
        with self._lock:
            return self._waiting > 0

    def play(self, clip: Clip) -> None:
        with self._lock:
            self._waiting += 1
            self._queue.put((self._generation, clip))

    def stop(self) -> tuple[str, str] | None:
        """Silence, now. Returns the last reply played and what of it has been heard, if there was one."""
        with self._lock:
            heard = self._heard()
            self._generation += 1
            self._reply, self._finished, self._current = None, [], None
            if self._output:
                self._output.cut()
                self._output = None
        return heard

    def _heard(self) -> tuple[str, str] | None:
        if self._reply is None:
            return None
        parts = list(self._finished)
        if self._current:
            clip, started, seconds = self._current
            share = (time.monotonic() - started - OUTPUT_BUFFER_MS / 1000) / max(seconds, 0.01)
            cut = clip.text.rfind(" ", 0, int(len(clip.text) * min(1.0, max(0.0, share))) + 1)
            if cut > 0:
                parts.append(clip.text[:cut])
        return self._reply, " ".join(parts)

    def _run(self) -> None:
        while True:
            generation, clip = self._queue.get()
            try:
                pcm = clip.pcm() if generation == self._generation else b""
                self._play(generation, clip, pcm)
            except Exception:
                # A clip that expired, a speaker unplugged: the next one may be fine.
                log.exception("Couldn't play a clip")
                with self._lock:
                    self._output = None

            with self._lock:
                last = self._waiting == 1
            if last:
                self._drain()
            with self._lock:
                self._waiting -= 1
                idle = self._waiting == 0
            if idle:
                self.on_idle()

    def _play(self, generation: int, clip: Clip, pcm: bytes) -> None:
        with self._lock:
            if generation != self._generation or not pcm:
                return
            if self._output is None:
                self._output = self._open()
            output = self._output
            if clip.reply_id and clip.reply_id != self._reply:
                self._reply, self._finished = clip.reply_id, []
            if clip.reply_id:
                self._current = (clip, time.monotonic(), len(pcm) / PLAY_BYTES_PER_SECOND)

        for at in range(0, len(pcm), CHUNK):
            if generation != self._generation:
                return
            try:
                output.write(pcm[at:at + CHUNK])
            except (OSError, ValueError):
                if generation != self._generation:
                    # Cut off by stop().
                    return
                raise

        with self._lock:
            if generation == self._generation and clip.reply_id:
                self._finished.append(clip.text)
                self._current = None

    def _drain(self) -> None:
        """Nothing more is waiting: hear the last of it out. It can still be cut off."""
        with self._lock:
            output = self._output
        if output is None:
            return
        try:
            output.finish()
        except (OSError, ValueError, subprocess.SubprocessError):
            log.warning("The speaker stopped before the end")
        with self._lock:
            if self._output is output:
                self._output = None
