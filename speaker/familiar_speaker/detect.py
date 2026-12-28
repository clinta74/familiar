"""Hearing the wake word, and when someone has finished talking. Both run on the Pi."""

import enum
from collections import deque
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
    def heard(self, frame: bytes) -> bool: ...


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


class MicroWakeWord:
    """microWakeWord, as on the Voice PE: small enough to listen all day on a Pi."""

    # It takes 10 ms of audio at a time.
    _CHUNK = SAMPLE_RATE // 100 * 2

    def __init__(self, name: str):
        from pymicro_wakeword import MicroWakeWord as Detector
        from pymicro_wakeword import MicroWakeWordFeatures, Model

        if name.endswith(".json"):
            self._detector = Detector.from_config(Path(name))
        else:
            try:
                self._detector = Detector.from_builtin(Model(name))
            except ValueError:
                raise SystemExit(f"No wake word called {name}. There's: {', '.join(m.value for m in Model)}.") from None
        self._features = MicroWakeWordFeatures()
        self._left = b""

    def heard(self, frame: bytes) -> bool:
        audio = self._left + frame
        end = len(audio) - len(audio) % self._CHUNK
        self._left = audio[end:]
        found = False
        for at in range(0, end, self._CHUNK):
            for features in self._features.process_streaming(audio[at:at + self._CHUNK]):
                found |= bool(self._detector.process_streaming(features))
        return found
