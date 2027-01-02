"""Hearing the wake word, and when someone has finished talking. Both run on the Pi."""

import array
import enum
import math
from collections import deque
from collections.abc import Sequence
from dataclasses import dataclass
from pathlib import Path
from typing import Protocol

SAMPLE_RATE = 16_000

# What Silero takes at 16 kHz: 512 samples, 32 ms, 16-bit.
FRAME_BYTES = 1024
FRAME_MS = 32


class SpeechModel(Protocol):
    def probability(self, frame: bytes) -> float: ...
    def reset(self) -> None: ...


class WakeModel(Protocol):
    def heard(self, frame: bytes) -> str | None: ...


class Heard(enum.Enum):
    STARTED = enum.auto()
    ENDED = enum.auto()
    MISFIRE = enum.auto()


@dataclass(frozen=True)
class Settings:
    """The app's (SpeechDetector.kt) and the website's, so all three cut speech the same way."""

    positive: float = 0.6
    negative: float = 0.45
    redemption_ms: int = 700
    min_speech_ms: int = 300
    pad_ms: int = 300
    max_speech_ms: int = 30_000


class SpeechDetector:
    """
    When speech starts and stops, from the model's probability for each frame: the app's
    SpeechDetector.kt, ported. After ENDED, `utterance` is what was said, with a little before it so
    the first syllable isn't clipped.
    """

    def __init__(self, settings: Settings = Settings()):
        self._settings = settings
        self.utterance = b""
        self.reset()

    @property
    def speaking(self) -> bool:
        return self._speaking

    def reset(self) -> None:
        self._frames: deque[tuple[bytes, bool]] = deque()
        self._speaking = False
        self._started = False
        self._speech = 0
        self._redemption = 0

    def process(self, frame: bytes, probability: float) -> Heard | None:
        s = self._settings
        speech = probability >= s.positive
        self._frames.append((frame, speech))
        event = None

        if speech:
            self._speech += 1
            self._redemption = 0
            self._speaking = True
        if self._speaking and not self._started and self._speech >= s.min_speech_ms // FRAME_MS:
            self._started = True
            event = Heard.STARTED

        if not self._speaking:
            while len(self._frames) > s.pad_ms // FRAME_MS:
                self._frames.popleft()
            return None

        if probability < s.negative:
            self._redemption += 1
        if self._redemption >= s.redemption_ms // FRAME_MS or len(self._frames) >= s.max_speech_ms // FRAME_MS:
            return self._finish()
        return event

    def _finish(self) -> Heard:
        heard = sum(1 for _, speech in self._frames if speech)
        utterance = b"".join(frame for frame, _ in self._frames)
        self.reset()
        if heard < self._settings.min_speech_ms // FRAME_MS:
            return Heard.MISFIRE
        self.utterance = utterance
        return Heard.ENDED


class Silero:
    """Silero VAD, the model the app and the website use."""

    def __init__(self):
        from pysilero_vad import SileroVoiceActivityDetector

        self._model = SileroVoiceActivityDetector()
        if self._model.chunk_bytes() != FRAME_BYTES:
            raise RuntimeError(f"This pysilero-vad wants {self._model.chunk_bytes()}-byte frames, not {FRAME_BYTES}.")

    def probability(self, frame: bytes) -> float:
        return self._model(frame)

    def reset(self) -> None:
        self._model.reset()


class Once:
    """
    A wake word said once is heard for a third of a second or so, in frame after frame. This gives it
    the first time only, until there's been a second without it.
    """

    _QUIET_FRAMES = 1000 // FRAME_MS

    def __init__(self):
        self._frame = 0
        self._last: dict[str, int] = {}

    def new(self, phrases: set[str]) -> str | None:
        """What was heard in this frame, if it's newly said. Called for every frame."""
        self._frame += 1
        new = [p for p in sorted(phrases) if self._frame - self._last.get(p, -self._QUIET_FRAMES) > self._QUIET_FRAMES]
        self._last.update(dict.fromkeys(phrases, self._frame))
        return new[0] if new else None


class Clearness:
    """
    How far the wake word stood out from the room, in dB. That tells which of two speakers is nearer,
    as how loud it was doesn't: a sensitive microphone across the room can beat a dull one close by.

    Measured on the sharper part of the sound, each sample against the two beside it. A voice's reaches
    you straight, while what fills a room evenly is duller: its echo, a fan. In made-up rooms, one
    speaker 1.5 to 3 times as far as the other, this picked the nearer 97% of the time; the whole of
    the sound 92%; loudness about 70% (training/near.py).
    """

    # The wake word and what it takes to notice it; and before that, the room.
    _WORD_FRAMES = 1200 // FRAME_MS
    _ROOM_FRAMES = 10_000 // FRAME_MS

    def __init__(self):
        self._levels: deque[float] = deque(maxlen=self._WORD_FRAMES + self._ROOM_FRAMES)

    def heard(self, frame: bytes) -> None:
        """Called for every frame, so it has to be quick: one sample in four."""
        samples = array.array("h", frame)
        sharp = [2 * here - before - after for before, here, after in zip(samples[::4], samples[1::4], samples[2::4])]
        self._levels.append(10 * math.log10(max(sum(s * s for s in sharp) / len(sharp), 1.0)))

    def now(self) -> float:
        """For a wake word noticed in the last frame."""
        levels = list(self._levels)
        word = sorted(levels[-self._WORD_FRAMES:])
        # Its loudest quarter: the rest is softer sounds, gaps, and what came before it.
        loud = word[-max(1, len(word) // 4):]
        # Quiet is what the room comes back to, whatever's been said in it: a fifth of the time it's no more than this.
        room = sorted(levels[:-self._WORD_FRAMES]) or word
        return sum(loud) / len(loud) - room[len(room) // 5]


class MicroWakeWord:
    """
    microWakeWord, as on the Voice PE: small enough to listen all day on a Pi. Each phrase is a model
    of its own, and they share the work of turning sound into what the models take.
    """

    # It takes 10 ms of audio at a time.
    _CHUNK = SAMPLE_RATE // 100 * 2

    def __init__(self, names: Sequence[str], folder: Path | None = None):
        from pymicro_wakeword import MicroWakeWord as Detector
        from pymicro_wakeword import MicroWakeWordFeatures

        self._detectors = [Detector.from_config(wake_word_file(name, folder)) for name in names]
        self._features = MicroWakeWordFeatures()
        self._left = b""
        self._once = Once()

    def heard(self, frame: bytes) -> str | None:
        """The phrase, once each time it's said."""
        audio = self._left + frame
        end = len(audio) - len(audio) % self._CHUNK
        self._left = audio[end:]
        found: set[str] = set()
        for at in range(0, end, self._CHUNK):
            for features in self._features.process_streaming(audio[at:at + self._CHUNK]):
                found |= {d.wake_word for d in self._detectors if d.process_streaming(features)}
        return self._once.new(found)


def wake_word_file(name: str, folder: Path | None = None) -> Path:
    """A wake word's .json: one of ours, one of pymicro-wakeword's, one in `folder`, or a path to any other."""
    if name.endswith(".json"):
        return Path(name).expanduser()
    import pymicro_wakeword

    folders = (Path(__file__).parent / "wake_words", Path(pymicro_wakeword.__file__).parent / "models", *([folder] if folder else []))
    for folder in folders:
        if (file := folder / f"{name}.json").exists():
            return file
    known = sorted({file.stem for folder in folders for file in folder.glob("*.json")})
    raise ValueError(f"No wake word called {name}. There's: {', '.join(known)}.")
