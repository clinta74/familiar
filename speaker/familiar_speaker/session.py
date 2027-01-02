"""
What the speaker does with what it hears: asleep until the wake word, then listening, then the
reply. The microphone's frames and the server's events both come in here, on their own threads.
"""

import enum
import logging
import threading
import time
from collections import deque
from collections.abc import Callable
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass, field

from . import audio
from .api import ELSEWHERE, WOKEN_TIMEOUT, ApiError, Event, FamiliarApi
from .audio import Clip, Player
from .detect import Clearness, Heard, SpeechDetector, SpeechModel, WakeModel

log = logging.getLogger(__name__)

# After the wake word, how long to wait for them to start; after the familiar's question, a little less.
LISTEN_SECONDS = 8.0
FOLLOW_UP_SECONDS = 6.0

# With nothing at all from the server for this long after sending, it isn't coming.
ANSWER_SECONDS = 90.0

# What an announcement's reply answers, in place of a message's id.
ANNOUNCEMENT = "announcement"

# How many of its own messages and replies it keeps track of. It's only ever about the newest few.
REMEMBER = 32


class State(enum.Enum):
    ASLEEP = enum.auto()
    LISTENING = enum.auto()
    # Sent, and waiting for the reply or saying it.
    ANSWERING = enum.auto()


@dataclass
class Asked:
    """The wake word was heard, and the server has been asked whether this is the speaker to answer."""

    phrase: str
    until: float
    # None until it says.
    mine: bool | None = None
    # What's been said since, for if it is.
    frames: list[bytes] = field(default_factory=list)


class Session:
    """
    The event stream is this speaker's own; servers before 0.3.44 sent the whole account's (every
    phone's and browser's). So a reply is played here only if it answers something said here, or is
    an announcement - a timer, a reminder, a hook.
    """

    def __init__(self, api: FamiliarApi, wake: WakeModel, speech: SpeechModel, player: Player,
                 decode: Callable[[bytes, int], bytes] = audio.decode, sounds: bool = True, follow_up: bool = True,
                 volume: int = 100, clock: Callable[[], float] = time.monotonic):
        self._api = api
        self._wake = wake
        self._speech = speech
        self._player = player
        self._decode = decode
        self._sounds = sounds
        self._follow_up = follow_up
        self._volume = volume
        self._clock = clock
        self._detector = SpeechDetector()
        self._lock = threading.RLock()
        self._workers = ThreadPoolExecutor(4, thread_name_prefix="speaker")

        self.state = State.ASLEEP
        self._deadline = 0.0

        # Whether the home has other speakers, which may hear the same wake word. The server says, if it knows to.
        self._others = False
        self._asked: Asked | None = None
        self._clearness = Clearness()

        # Said here: the message ids the server gave back.
        self._mine: deque[str] = deque(maxlen=REMEMBER)
        # A recording is on its way and its id isn't known yet: clips wait here until it is.
        self._sending = 0
        self._held: list[dict] = []
        # The message being answered on the stream now, whoever said it, and the last one that's over.
        self._turn: str | None = None
        self._over: str | None = None
        # What the next replies on the stream answer, in order: a message's id, or an announcement.
        # A reply with nothing here is the familiar speaking first (a greeting, on some phone).
        self._next: list[str] = []
        self._answers: dict[str, str | None] = {}
        # Its reply, and whether every clip of it has been announced.
        self._reply: str | None = None
        self._complete = True
        # Replies that ended in a question.
        self._questions: deque[str] = deque(maxlen=REMEMBER)
        # Talked over: anything more of these isn't played.
        self._cut: deque[str] = deque(maxlen=REMEMBER)

    # Its settings (remote.py), from the microphone's thread

    @property
    def idle(self) -> bool:
        """Nobody's talking to it, and it isn't saying anything."""
        return self.state is State.ASLEEP and self._asked is None and not self._player.busy

    def change(self, wake: WakeModel | None, sounds: bool, follow_up: bool, volume: int) -> None:
        with self._lock:
            self._wake = wake or self._wake
            self._sounds, self._follow_up, self._volume = sounds, follow_up, volume

    def chime(self) -> None:
        """Which one it is: someone pressed the button for it. However it's set, that's to be heard."""
        self._player.play(Clip(lambda: audio.CHIME))

    # The microphone's thread

    def on_frame(self, frame: bytes) -> None:
        self._clearness.heard(frame)
        phrase = self._wake.heard(frame)
        if self._asked:
            self._asked.frames.append(frame)
            self._answered()
            return
        if phrase:
            if self._others:
                self._ask(phrase)
            else:
                self.woken(phrase)
            return
        self._listen_to(frame)

    def _ask(self, phrase: str) -> None:
        """Until it's known who answers, it makes no sound, and goes on with what it was doing."""
        heard_at, clear = self._clock(), self._clearness.now()
        self._asked = asked = Asked(phrase, heard_at + WOKEN_TIMEOUT)

        def ask() -> None:
            try:
                asked.mine = self._api.woken(clear, int((self._clock() - heard_at) * 1000))
                log.info("%s, %.0f dB clear of the room: %s", phrase, clear, "answering" if asked.mine else "another speaker heard it better")
            except (ApiError, OSError, ValueError, KeyError) as error:
                log.warning("Couldn't ask which speaker is to answer: %s", error)
                asked.mine = True

        self._workers.submit(ask)

    def _answered(self) -> None:
        """Whether it is, once that's known or has taken too long."""
        asked = self._asked
        if asked.mine is None and self._clock() <= asked.until:
            return
        self._asked = None
        if asked.mine is not False:
            self.woken(asked.phrase)
            for frame in asked.frames:
                self._listen_to(frame)
            return
        with self._lock:
            if self.state is State.LISTENING:
                self._sleep()

    def _listen_to(self, frame: bytes) -> None:
        with self._lock:
            if self.state is State.ANSWERING and self._clock() > self._deadline and not self._player.busy:
                log.warning("No answer came")
                self._give_up()
            if self.state is not State.LISTENING:
                return
            heard = self._detector.process(frame, self._speech.probability(frame))
            if heard is Heard.ENDED:
                self.state = State.ANSWERING
                self._sending += 1
                self._complete = False
                self._deadline = self._clock() + ANSWER_SECONDS
                self._workers.submit(self._send, audio.wav(self._detector.utterance))
            elif not self._detector.speaking and self._clock() > self._deadline:
                log.info("Nothing said")
                self._sleep()

    def woken(self, phrase: str) -> None:
        """The wake word: whatever it was doing, it stops and listens."""
        with self._lock:
            heard = self._player.stop()
            log.info("Woken by %s", phrase)
            if heard:
                self._cut.append(heard[0])
            if self.state is State.ANSWERING:
                reply = self._reply
                if reply:
                    self._cut.append(reply)
                # What was heard only counts for the reply being given now, not the one before it.
                said = heard[1] if heard and heard[0] == reply else None
                self._workers.submit(self._quietly, self._api.interrupt, reply, said if reply else None)
            self._listen(LISTEN_SECONDS)
            self._tone(audio.LISTENING)

    def _listen(self, seconds: float) -> None:
        self._detector.reset()
        self._speech.reset()
        self._reply, self._complete = None, True
        self._deadline = self._clock() + seconds
        self.state = State.LISTENING

    def _sleep(self) -> None:
        self.state = State.ASLEEP
        self._reply, self._complete = None, True

    def _give_up(self) -> None:
        self._tone(audio.DIDNT_CATCH)
        self._sleep()

    def _send(self, recording: bytes) -> None:
        message: str | None = None
        try:
            message = self._api.send_spoken(recording, over_reply=False)
            if message is None:
                log.info("No words in it")
        except (ApiError, OSError) as error:
            log.warning("Couldn't send it: %s", error)
        with self._lock:
            self._sending -= 1
            held, self._held = self._held, []
            if message == ELSEWHERE:
                log.info("Another speaker is answering that")
                if self.state is State.ANSWERING and self._sending == 0:
                    self._sleep()
            elif message:
                self._mine.append(message)
            elif self.state is State.ANSWERING and self._sending == 0:
                self._give_up()
            for data in held:
                self._on_audio(data)
            if message and message == self._over:
                self._turn_over()

    # The event stream's thread

    def on_event(self, event: Event) -> None:
        with self._lock:
            match event.type:
                case "speaker":
                    if event.data["action"] in ("others", "alone"):
                        self._others = event.data["action"] == "others"
                case "message":
                    self._turn = event.data["id"]
                    self._next = [self._turn, *(n for n in self._next if n == ANNOUNCEMENT)]
                case "notify":
                    self._next.append(ANNOUNCEMENT)
                case "reply.start":
                    self._answers[event.data["id"]] = self._next.pop(0) if self._next else None
                    while len(self._answers) > REMEMBER:
                        del self._answers[next(iter(self._answers))]
                case "audio":
                    self._on_audio(event.data)
                case "reply.end":
                    if event.data["text"].rstrip().endswith("?"):
                        self._questions.append(event.data["id"])
                case "audio.end":
                    if event.data["replyId"] == self._reply:
                        self._complete = True
                        self._finished()
                case "tool.confirm":
                    self._on_confirm(event.data)
                case "turn.error":
                    log.warning("The familiar couldn't answer: %s", event.data["message"])
                case "state":
                    if event.data["state"] in ("idle", "resting"):
                        self._next = [n for n in self._next if n == ANNOUNCEMENT]
                        self._over, self._turn = self._turn, None
                        self._turn_over()

    def _on_audio(self, data: dict) -> None:
        reply = data["replyId"]
        answers = self._answers.get(reply)
        if reply in self._cut:
            return
        if answers == ANNOUNCEMENT:
            if self.state is State.LISTENING:
                # They're in the middle of saying something; their phone has it too.
                return
            if data["seq"] == 0:
                self._tone(audio.CHIME)
        elif answers not in self._mine:
            if self._sending:
                self._held.append(data)
            return
        elif self.state is not State.ANSWERING:
            return
        else:
            self._reply = reply
            self._deadline = self._clock() + ANSWER_SECONDS

        # Fetched as soon as it's announced, so the next sentence is ready before this one ends.
        pcm = self._workers.submit(lambda: self._decode(self._api.clip(data["url"]), self._volume))
        self._player.play(Clip(pcm.result, reply, data["text"]))

    def _on_confirm(self, data: dict) -> None:
        """
        It's asking first: letting someone in, or changing something right after a look-up. Anyone in
        the room could say yes, so from a speaker the answer is no.
        """
        if self._answers.get(data["replyId"], self._turn) in self._mine:
            log.info("Not allowed from a speaker: %s", data["description"])
            self._workers.submit(self._quietly, self._api.confirm, data["callId"], False)

    def _turn_over(self) -> None:
        """
        The server has finished a turn. If it was the one asked for here, nothing more is coming:
        what there is gets heard out, and if there's nothing - it failed, or has no voice - it says so.
        """
        if self.state is not State.ANSWERING or self._over is None or self._over not in self._mine:
            return
        if self._reply is None:
            self._give_up()
        else:
            self._complete = True
            self._finished()

    # The player's thread

    def on_player_idle(self) -> None:
        with self._lock:
            self._finished()

    def _finished(self) -> None:
        """The whole reply has been heard: a question gets listened to, anything else ends it."""
        if self.state is not State.ANSWERING or self._reply is None or not self._complete or self._player.busy:
            return
        if self._reply in self._questions and self._follow_up:
            self._listen(FOLLOW_UP_SECONDS)
            self._tone(audio.LISTENING)
        else:
            self._sleep()

    def _tone(self, pcm: bytes) -> None:
        # A timer's chime isn't one of the little tones: that's the timer.
        if self._sounds or pcm is audio.CHIME:
            volume = self._volume
            self._player.play(Clip(lambda: audio.quieter(pcm, volume)))

    @staticmethod
    def _quietly(call: Callable, *arguments) -> None:
        try:
            call(*arguments)
        except (ApiError, OSError) as error:
            log.warning("The server didn't take that: %s", error)
