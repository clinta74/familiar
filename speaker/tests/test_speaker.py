"""Everything but the sound card and the two models, which stand in here: `python -m unittest` in speaker/."""

import array
import hashlib
import json
import random
import tempfile
import threading
import time
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

from familiar_speaker import audio, config
from familiar_speaker.api import ELSEWHERE, WOKEN_TIMEOUT, ApiError, Event, FamiliarApi, parse_events
from familiar_speaker.audio import PLAY_BYTES_PER_SECOND, Clip, Player
from familiar_speaker.detect import FRAME_BYTES, FRAME_MS, Clearness, Heard, Once, SpeechDetector
from familiar_speaker.remote import Remote
from familiar_speaker.session import ANSWER_SECONDS, LISTEN_SECONDS, Session, State

QUIET = bytes(FRAME_BYTES)
SPEECH = b"\x01" * FRAME_BYTES
WAKE = b"\x02" * FRAME_BYTES


def until(condition, seconds=3.0):
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        if condition():
            return
        time.sleep(0.005)
    raise AssertionError("It never happened")


class FakeModel:
    """Speech is the SPEECH frame; the wake word is the WAKE one."""

    def probability(self, frame):
        return 0.9 if frame == SPEECH else 0.05

    def heard(self, frame):
        return "Hey Test" if frame == WAKE else None

    def reset(self):
        pass


class FakeOutput:
    """A sound card that takes `speed` times real time to play what it's given."""

    def __init__(self, played, speed=1000.0):
        self._played, self._speed, self._cut = played, speed, threading.Event()

    def write(self, pcm):
        if self._cut.wait(len(pcm) / PLAY_BYTES_PER_SECOND / self._speed):
            raise OSError("cut")
        self._played.append(pcm)

    def finish(self):
        pass

    def cut(self):
        self._cut.set()


class FakeApi:
    def __init__(self):
        self.sent, self.interrupts, self.confirms = [], [], []
        self.answer = "m1"
        self.gate = threading.Event()
        self.gate.set()
        self.woken_for = []
        self.chosen = True
        self.choosing = threading.Event()
        self.choosing.set()

    def send_spoken(self, wav, over_reply):
        self.sent.append(wav)
        self.gate.wait(3)
        if isinstance(self.answer, Exception):
            raise self.answer
        return self.answer

    def woken(self, clear, ago_ms):
        self.woken_for.append((clear, ago_ms))
        self.choosing.wait(3)
        if isinstance(self.chosen, Exception):
            raise self.chosen
        return self.chosen

    def interrupt(self, reply_id, heard):
        self.interrupts.append((reply_id, heard))

    def confirm(self, call_id, approve):
        self.confirms.append((call_id, approve))

    def clip(self, path):
        return path.encode()


class SpeechDetectorTests(unittest.TestCase):
    def feed(self, detector, frame, ms):
        probability = FakeModel().probability(frame)
        return [e for _ in range(ms // FRAME_MS) if (e := detector.process(frame, probability))]

    def test_speech_then_quiet_is_an_utterance_with_a_little_before_it(self):
        detector = SpeechDetector()
        self.assertEqual([], self.feed(detector, QUIET, 2000))
        self.assertEqual([Heard.STARTED], self.feed(detector, SPEECH, 1000))
        self.assertEqual([Heard.ENDED], self.feed(detector, QUIET, 700))
        frames = len(detector.utterance) // FRAME_BYTES
        self.assertEqual(300 // FRAME_MS + 1000 // FRAME_MS + 700 // FRAME_MS - 1 + 1, frames)

    def test_a_cough_is_a_misfire(self):
        detector = SpeechDetector()
        self.feed(detector, SPEECH, 100)
        self.assertEqual([Heard.MISFIRE], self.feed(detector, QUIET, 700))
        self.assertFalse(detector.speaking)

    def test_a_pause_does_not_end_it(self):
        detector = SpeechDetector()
        self.feed(detector, SPEECH, 500)
        self.assertEqual([], self.feed(detector, QUIET, 500))
        self.assertEqual([], self.feed(detector, SPEECH, 500))
        self.assertEqual([Heard.ENDED], self.feed(detector, QUIET, 700))

    def test_someone_who_never_stops_is_cut_off_at_the_limit(self):
        self.assertIn(Heard.ENDED, self.feed(SpeechDetector(), SPEECH, 31_000))


class OnceTests(unittest.TestCase):
    def test_a_phrase_held_for_many_frames_is_one_wake_up(self):
        once = Once()
        quiet = [set()] * 40
        said = [{"Hey Jarvis"}] * 10
        flicker = [{"Hey Jarvis"}, set(), {"Hey Jarvis"}, set(), set(), {"Hey Jarvis"}]
        heard = [once.new(frame) for frame in [*quiet, *said, *quiet, *flicker, *quiet, *said]]
        self.assertEqual(3, sum(phrase is not None for phrase in heard))
        self.assertEqual("Hey Jarvis", heard[40])

    def test_it_counts_from_the_first_frame_and_each_phrase_by_itself(self):
        once = Once()
        self.assertEqual("Hey Jarvis", once.new({"Hey Jarvis"}))
        self.assertEqual("Okay Computer", once.new({"Hey Jarvis", "Okay Computer"}))
        self.assertIsNone(once.new({"Okay Computer"}))


class ClearnessTests(unittest.TestCase):
    @staticmethod
    def clearness(*parts):
        clearness, noise = Clearness(), random.Random(1)
        for loudness, ms in parts:
            for _ in range(ms // FRAME_MS):
                clearness.heard(array.array("h", [round(noise.gauss(0, loudness)) for _ in range(FRAME_BYTES // 2)]).tobytes())
        return clearness.now()

    def test_it_is_how_far_the_word_stands_out_and_not_how_loud_it_is(self):
        # A sensitive microphone over there, and a dull one here: ten times the sound, and half the difference.
        there = self.clearness((1000, 10_000), (3000, 700), (1000, 200))
        here = self.clearness((20, 10_000), (200, 700), (20, 200))
        self.assertAlmostEqual(9.5, there, delta=1.5)
        self.assertAlmostEqual(20, here, delta=1.5)

    def test_talk_before_it_is_not_the_rooms_quiet(self):
        self.assertAlmostEqual(20, self.clearness((20, 3000), (200, 6000), (20, 400), (200, 700), (20, 200)), delta=1.5)

    def test_just_started_or_in_silence_it_still_says_something(self):
        self.assertAlmostEqual(20, self.clearness((20, 500), (200, 700)), delta=1.5)
        self.assertEqual(0, self.clearness((0, 64)))


class PlayerTests(unittest.TestCase):
    def test_what_was_heard_is_the_finished_sentences_and_part_of_this_one(self):
        played, idle = [], threading.Event()
        player = Player(lambda: FakeOutput(played, speed=1.0), idle.set)
        player.play(Clip(lambda: bytes(PLAY_BYTES_PER_SECOND // 10), "r1", "First one."))
        player.play(Clip(lambda: bytes(PLAY_BYTES_PER_SECOND * 2), "r1", "one two three four five six seven eight"))
        time.sleep(0.9)
        reply, heard = player.stop()
        self.assertEqual("r1", reply)
        self.assertTrue(heard.startswith("First one. one"), heard)
        self.assertNotIn("eight", heard)
        until(idle.is_set)

    def test_a_clip_that_fails_does_not_stop_the_next(self):
        played, idle = [], threading.Event()
        player = Player(lambda: FakeOutput(played), idle.set)

        def gone():
            raise ApiError(404, "Gone")

        with self.assertLogs("familiar_speaker.audio", "ERROR"):
            player.play(Clip(gone, "r1", "Lost."))
            player.play(Clip(lambda: b"abcd", "r1", "Kept."))
            until(idle.is_set)
        self.assertEqual([b"abcd"], played)

    def test_stopping_drops_what_was_waiting(self):
        played = []
        player = Player(lambda: FakeOutput(played, speed=1.0))
        for _ in range(3):
            player.play(Clip(lambda: bytes(PLAY_BYTES_PER_SECOND), "r1", "A sentence."))
        time.sleep(0.1)
        player.stop()
        until(lambda: not player.busy)
        self.assertLess(sum(map(len, played)), PLAY_BYTES_PER_SECOND // 2)


class SessionTests(unittest.TestCase):
    def setUp(self):
        self.now = 0.0
        self.played = []
        self.api = FakeApi()
        self.player = Player(lambda: FakeOutput(self.played))
        self.session = Session(self.api, FakeModel(), FakeModel(), self.player, decode=lambda mp3, volume: mp3,
                               clock=lambda: self.now)
        self.player.on_idle = self.session.on_player_idle

    def hear(self, frame, ms=FRAME_MS):
        for _ in range(ms // FRAME_MS):
            self.session.on_frame(frame)

    def event(self, kind, /, **data):
        self.session.on_event(Event(kind, data))

    def ask(self):
        self.hear(WAKE)
        self.hear(SPEECH, 1000)
        self.hear(QUIET, 800)

    def reply(self, reply="r1", text="It's sunny.", clips=("/a", "/b")):
        self.event("reply.start", id=reply)
        for i, url in enumerate(clips):
            self.event("audio", replyId=reply, seq=i, url=url, text=text)
        self.event("reply.end", id=reply, text=text)
        self.event("audio.end", replyId=reply, clips=len(clips))
        self.event("state", state="idle")

    def heard(self, clip):
        return clip.encode() in self.played

    def test_nothing_is_sent_without_the_wake_word(self):
        self.hear(SPEECH, 2000)
        self.hear(QUIET, 1000)
        self.assertEqual([], self.api.sent)
        self.assertIs(State.ASLEEP, self.session.state)

    def test_a_question_is_sent_and_its_reply_played_then_it_sleeps(self):
        self.ask()
        until(lambda: self.api.sent)
        self.assertEqual(b"RIFF", self.api.sent[0][:4])
        self.event("message", id="m1")
        self.reply()
        until(lambda: self.session.state is State.ASLEEP)
        self.assertLess(self.played.index(b"/a"), self.played.index(b"/b"))

    def test_clips_that_beat_the_answer_to_the_post_wait_for_it(self):
        self.api.gate.clear()
        self.ask()
        until(lambda: self.api.sent)
        self.event("message", id="m1")
        self.reply()
        self.assertFalse(self.heard("/a"))
        self.api.gate.set()
        until(lambda: self.heard("/b"))
        until(lambda: self.session.state is State.ASLEEP)

    def test_a_reply_to_someones_phone_is_not_played(self):
        self.event("message", id="typed-on-a-phone")
        self.reply()
        # Nor a greeting, which answers no message at all.
        self.reply("greeting")
        time.sleep(0.05)
        self.assertEqual([], self.played)

    def test_a_timer_is_chimed_and_said_without_waking_it(self):
        self.event("notify", id="t1", kind="timer", label="pasta", text="Your pasta timer is done.")
        self.reply("r9", "Your pasta timer is done.", ("/timer",))
        until(lambda: self.heard("/timer"))
        self.assertEqual(audio.CHIME, b"".join(self.played[:-1]))
        self.assertIs(State.ASLEEP, self.session.state)

    def test_an_announcement_waiting_behind_a_phones_reply_is_told_apart(self):
        self.event("message", id="typed-on-a-phone")
        self.event("notify", id="h1", kind="announcement", label="Washer", text="The washer's done.")
        self.reply("r1", clips=("/theirs",))
        self.reply("r2", clips=("/washer",))
        until(lambda: self.heard("/washer"))
        self.assertFalse(self.heard("/theirs"))

    def test_a_question_back_is_listened_to_without_the_wake_word(self):
        self.ask()
        self.event("message", id="m1")
        self.reply(text="For how long?")
        until(lambda: self.session.state is State.LISTENING)
        self.hear(SPEECH, 600)
        self.hear(QUIET, 800)
        until(lambda: len(self.api.sent) == 2)

    def test_the_wake_word_stops_a_reply_and_says_what_was_heard(self):
        self.player = Player(lambda: FakeOutput(self.played, speed=1.0))
        self.session = Session(self.api, FakeModel(), FakeModel(), self.player,
                               decode=lambda mp3, volume: bytes(PLAY_BYTES_PER_SECOND * 2), sounds=False, clock=lambda: self.now)
        self.ask()
        self.event("message", id="m1")
        self.event("reply.start", id="r1")
        until(lambda: self.session._sending == 0)
        self.event("audio", replyId="r1", seq=0, url="/a", text="one two three four five six seven eight")
        time.sleep(0.9)
        self.hear(WAKE)
        until(lambda: self.api.interrupts)
        reply, heard = self.api.interrupts[0]
        self.assertEqual("r1", reply)
        self.assertTrue(heard.startswith("one"), heard)
        self.assertNotIn("eight", heard)
        self.assertIs(State.LISTENING, self.session.state)
        # The rest of it was already on its way, and stays unsaid.
        until(lambda: not self.player.busy)
        self.event("audio", replyId="r1", seq=1, url="/b", text="nine")
        self.assertFalse(self.player.busy)

    def test_nobody_says_anything_so_it_goes_back_to_sleep(self):
        self.hear(WAKE)
        self.assertIs(State.LISTENING, self.session.state)
        self.now = LISTEN_SECONDS + 1
        self.hear(QUIET)
        self.assertIs(State.ASLEEP, self.session.state)

    def test_no_words_or_no_server_is_a_tone_and_sleep(self):
        for answer in (None, ApiError(503, "I can't hear right now"), OSError("unreachable")):
            with self.subTest(answer):
                self.api.answer = answer
                self.ask()
                until(lambda: self.session.state is State.ASLEEP)

    def test_a_turn_that_fails_does_not_leave_it_waiting(self):
        self.ask()
        until(lambda: self.session._sending == 0)
        self.event("message", id="m1")
        self.event("turn.error", code="resting", message="I'm resting right now")
        self.event("state", state="resting")
        self.assertIs(State.ASLEEP, self.session.state)

    def test_the_turn_before_ending_is_not_ours_ending(self):
        self.event("message", id="typed-on-a-phone")
        self.ask()
        until(lambda: self.session._sending == 0)
        # Theirs is interrupted by ours, and says so first.
        self.event("state", state="idle")
        self.assertIs(State.ANSWERING, self.session.state)
        self.event("message", id="m1")
        self.reply()
        until(lambda: self.heard("/b"))

    def others(self, action="others"):
        self.event("speaker", speakerId="s1", deviceId=None, action=action)

    def test_with_others_about_it_asks_first_and_loses_nothing_said_meanwhile(self):
        self.others()
        self.api.choosing.clear()
        self.hear(WAKE)
        self.hear(SPEECH, 300)
        # Not a sound until it knows.
        self.assertIs(State.ASLEEP, self.session.state)
        self.assertFalse(self.session.idle)
        self.assertEqual([], self.played)
        self.api.choosing.set()
        until(lambda: self.session._asked.mine is not None)
        self.hear(SPEECH, 300)
        self.assertIs(State.LISTENING, self.session.state)
        self.hear(QUIET, 800)
        until(lambda: self.api.sent)
        self.assertGreater(len(self.api.sent[0]), 600 // FRAME_MS * FRAME_BYTES)
        self.assertEqual(1, len(self.api.woken_for))

    def test_if_another_heard_it_better_it_says_nothing(self):
        self.others()
        self.api.chosen = False
        self.hear(WAKE)
        until(lambda: self.session._asked.mine is not None)
        self.hear(SPEECH, 600)
        self.hear(QUIET, 800)
        time.sleep(0.05)
        self.assertTrue(self.session.idle)
        self.assertEqual(([], []), (self.played, self.api.sent))

    def test_a_reply_goes_on_when_the_wake_word_was_for_another(self):
        self.others()
        self.ask()
        until(lambda: self.session._asked is None and self.session._sending == 0)
        self.event("message", id="m1")
        self.api.chosen = False
        self.hear(WAKE)
        until(lambda: self.session._asked.mine is not None)
        self.hear(QUIET)
        self.assertIs(State.ANSWERING, self.session.state)
        self.assertEqual([], self.api.interrupts)
        self.reply()
        until(lambda: self.heard("/b"))

    def test_with_no_word_from_the_server_it_answers(self):
        self.others()
        self.api.choosing.clear()
        self.hear(WAKE)
        self.hear(QUIET, 300)
        self.assertIs(State.ASLEEP, self.session.state)
        self.now += WOKEN_TIMEOUT + 0.1
        self.hear(QUIET)
        self.assertIs(State.LISTENING, self.session.state)
        self.api.choosing.set()
        # And at once, if it can't be asked at all.
        self.now += LISTEN_SECONDS + 1
        self.hear(QUIET)
        self.api.chosen = OSError("unreachable")
        self.hear(WAKE)
        until(lambda: self.session._asked.mine is not None)
        self.hear(QUIET)
        self.assertIs(State.LISTENING, self.session.state)

    def test_alone_it_does_not_ask(self):
        self.others()
        self.others("alone")
        self.hear(WAKE)
        self.assertIs(State.LISTENING, self.session.state)
        self.assertEqual([], self.api.woken_for)

    def test_what_another_is_answering_is_left_to_it_without_a_sound(self):
        self.api.answer = ELSEWHERE
        self.ask()
        until(lambda: self.session.state is State.ASLEEP and not self.player.busy)
        self.assertNotIn(audio.DIDNT_CATCH, b"".join(self.played))

    def test_an_answer_that_never_comes_is_given_up_on(self):
        self.ask()
        until(lambda: self.session._sending == 0 and not self.player.busy)
        self.now = ANSWER_SECONDS + 1
        self.hear(QUIET)
        self.assertIs(State.ASLEEP, self.session.state)

    def test_what_it_would_ask_first_is_refused_from_a_speaker(self):
        self.ask()
        until(lambda: self.session._sending == 0)
        self.event("message", id="m1")
        self.event("tool.confirm", replyId="r1", callId="c1", tool="home", description="Unlock the front door")
        until(lambda: self.api.confirms)
        self.assertEqual([("c1", False)], self.api.confirms)

    def test_someone_elses_question_is_left_for_them(self):
        self.event("message", id="typed-on-a-phone")
        self.event("tool.confirm", replyId="r1", callId="c1", tool="home", description="Unlock the front door")
        time.sleep(0.05)
        self.assertEqual([], self.api.confirms)


class ApiTests(unittest.TestCase):
    def setUp(self):
        self.requests = requests = []
        self.streams = streams = []

        class Handler(BaseHTTPRequestHandler):
            def do_GET(self):
                requests.append((self.path, {k.lower(): v for k, v in self.headers.items()}, b""))
                if self.path.startswith("/api/conversation/stream"):
                    self.send_response(200)
                    self.end_headers()
                    if streams:
                        self.wfile.write(streams.pop(0))
                else:
                    self.send_response(302)
                    self.send_header("Location", f"http://127.0.0.1:{self.server.server_port}/api/conversation/stream?elsewhere")
                    self.end_headers()

            def do_POST(self):
                requests.append((self.path, {k.lower(): v for k, v in self.headers.items()}, self.rfile.read(int(self.headers["Content-Length"]))))
                status, body = (200, {"token": "fam_x", "name": "Kitchen"}) if self.path.endswith("/speaker") else (429, {"error": "Slow down."})
                self.send_response(status)
                self.end_headers()
                self.wfile.write(json.dumps(body).encode())

            def log_message(self, *_):
                pass

        self.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        threading.Thread(target=self.server.serve_forever, daemon=True).start()
        self.api = FamiliarApi(f"http://127.0.0.1:{self.server.server_port}", "fam_t", "America/Chicago")

    def tearDown(self):
        self.server.shutdown()
        self.server.server_close()

    def test_events_are_read_and_pings_are_not(self):
        lines = [b"retry: 2000\n", b"\n", b": ping\n", b"\n", b"id: e-1\n", b"event: state\n", b'data: {"state":"idle"}\n', b"\n"]
        self.assertEqual([Event("state", {"state": "idle"}, "e-1")], list(parse_events(iter(lines))))

    def test_it_reconnects_from_where_it_got_to_and_asks_for_no_greeting(self):
        self.streams += [b'id: e-1\nevent: a\ndata: {}\n\n', b'id: e-2\nevent: b\ndata: {}\n\n']
        stop, seen = threading.Event(), []

        def on_event(event):
            seen.append(event.type)
            if event.type == "a":
                raise KeyError("something it didn't expect")
            stop.set()

        with self.assertLogs("familiar_speaker.api", "ERROR"):
            self.api.listen(on_event, stop)
        self.assertEqual(["a", "b"], seen)
        first, second = self.requests
        self.assertIn("greet=false", first[0])
        self.assertIn("timeZone=America%2FChicago", first[0])
        self.assertEqual("Bearer fam_t", first[1]["authorization"])
        self.assertEqual("e-1", second[1]["last-event-id"])

    def test_the_servers_reason_comes_back(self):
        with self.assertRaises(ApiError) as caught:
            self.api.send_spoken(b"RIFF", over_reply=False)
        self.assertEqual((429, "Slow down."), (caught.exception.status, str(caught.exception)))
        self.assertEqual("audio/wav", self.requests[0][1]["content-type"])

    def test_a_code_signs_it_in(self):
        self.assertEqual({"token": "fam_x", "name": "Kitchen"}, self.api.sign_in("ABCD-2345"))
        self.assertEqual({"code": "ABCD-2345"}, json.loads(self.requests[0][2]))

    def test_the_token_goes_nowhere_else(self):
        with self.assertRaises(ValueError):
            self.api.clip("http://elsewhere/clip")
        self.api.clip("/moved")
        self.assertNotIn("authorization", self.requests[-1][1])


class ConfigTests(unittest.TestCase):
    def test_it_comes_back_as_it_was(self):
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / "new"
            wanted = config.Config("https://familiar.test", 'The "big" room', speaker="plughw:1,0", sounds=False)
            config.save(path, wanted)
            config.save_token(path, "fam_t")
            config.save_token(path, "fam_u")
            self.assertEqual(wanted, config.load(path))
            self.assertEqual("fam_u", config.load_token(path))

    def test_it_can_answer_to_several_wake_words(self):
        with tempfile.TemporaryDirectory() as folder:
            wanted = config.Config("https://familiar.test", wake_word=["okay_computer", "hey_jarvis"])
            config.save(Path(folder), wanted)
            self.assertEqual(["okay_computer", "hey_jarvis"], config.load(Path(folder)).wake_words)
        self.assertEqual(["hey_jarvis"], config.Config("https://familiar.test").wake_words)

    def test_a_setting_it_does_not_know_is_said_and_left_out(self):
        with tempfile.TemporaryDirectory() as folder:
            (Path(folder) / "config.toml").write_text('url = "https://familiar.test"\nmicrofone = "x"\n', encoding="utf-8")
            with self.assertLogs("familiar_speaker.config", "WARNING") as logged:
                self.assertEqual(config.Config("https://familiar.test"), config.load(Path(folder)))
            self.assertIn("microfone", logged.output[0])

    def test_without_its_state_it_asks_for_everything_again(self):
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder)
            self.assertEqual(0, config.load_state(path)["revision"])
            config.save_state(path, {"revision": 4, "problem": "Oh."})
            self.assertEqual({"revision": 4, "problem": "Oh."}, config.load_state(path))
            (path / "state.json").write_text("half a fi", encoding="utf-8")
            self.assertEqual(0, config.load_state(path)["revision"])


HEADSET = {"id": "plughw:CARD=Headset,DEV=0", "name": "USB Headset"}
BROKEN = {"id": "plughw:CARD=Broken,DEV=0", "name": "Broken"}
WORD = "custom-" + "ab" * 16


class RemoteTests(unittest.TestCase):
    """The website's settings, from being told of them to working to them."""

    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.folder = Path(folder.name)
        self.reports, self.opened, self.loaded, self.played = [], [], [], []
        self.model = b"a model"
        self.gone = False
        self.setup = {"id": "s1", "revision": 1, "name": "Kitchen", "room": "Kitchen", "wakeWords": ["hey_jarvis"], "volume": 100,
                      "sounds": True, "followUp": True, "microphone": "default", "loudspeaker": "default", "files": []}
        self.fetched = 0
        self.loads = True
        self.failures = []
        test = self

        class Api(FakeApi):
            def report(self, status):
                test.reports.append(status)
                if test.failures:
                    raise test.failures.pop(0)
                return json.loads(json.dumps(test.setup))

            def wake_word(self, word_id, most):
                test.fetched += 1
                return test.model

        def microphone(device):
            self.opened.append(device)
            while device != BROKEN["id"] and not self.gone:
                time.sleep(0.001)
                yield QUIET

        def load(names):
            self.loaded.append(names)
            if "okay_nobody" in names:
                raise ValueError("No wake word called okay_nobody.")
            return FakeModel()

        self.player = Player(lambda: FakeOutput(self.played))
        self.session = Session(Api(), FakeModel(), FakeModel(), self.player, decode=lambda mp3, volume: mp3)
        self.player.on_idle = self.session.on_player_idle
        self.remote = Remote(self.session._api, self.folder, config.Config("https://familiar.test", name="Old"), load, "0.2.0",
                             microphone, lambda program: [HEADSET, BROKEN], lambda device: device != BROKEN["id"], lambda manifest: self.loads)
        thread = threading.Thread(target=self.remote.run, args=(self.session,), daemon=True)
        thread.start()
        self.addCleanup(lambda: (self.remote.stop(), thread.join(5)))

    def told(self, **changes):
        """The website changes something, and tells it."""
        self.setup.update(changes, revision=self.setup["revision"] + 1)
        self.remote.on_event(Event("speaker", {"speakerId": "s1", "action": "changed"}))

    def done(self):
        until(lambda: self.reports and self.reports[-1]["revision"] == self.setup["revision"])
        return self.reports[-1]

    def connect(self):
        self.remote.on_event(Event("ready", {}))
        self.done()

    def test_it_says_how_it_is_and_takes_what_its_given(self):
        self.connect()
        self.assertEqual("Old", self.reports[0]["settings"]["name"])
        self.assertEqual([HEADSET, BROKEN], self.reports[0]["microphones"])
        self.assertEqual("Kitchen", config.load(self.folder).name)

        self.told(microphone=HEADSET["id"], loudspeaker=HEADSET["id"], volume=40, sounds=False, wakeWords=["okay_computer", "hey_jarvis"])
        self.assertIsNone(self.done()["problem"])
        self.assertEqual(["okay_computer", "hey_jarvis"], self.loaded[-1])
        kept = config.load(self.folder)
        self.assertEqual((HEADSET["id"], HEADSET["id"], 40, False), (kept.microphone, kept.speaker, kept.volume, kept.sounds))
        until(lambda: self.opened[-1] == HEADSET["id"])

        # Starting again, it has it all already.
        self.assertEqual(self.setup["revision"], config.load_state(self.folder)["revision"])

    def test_what_does_not_work_is_put_back_and_said(self):
        self.connect()
        for change, said in (({"microphone": BROKEN["id"]}, "microphone"), ({"microphone": "default", "loudspeaker": BROKEN["id"]}, "loudspeaker"),
                             ({"loudspeaker": "default", "microphone": "-D anything"}, "plugged in"),
                             ({"microphone": "default", "wakeWords": ["okay_nobody"]}, "wake words"),
                             ({"wakeWords": ["../../etc/passwd"]}, "wake words"), ({"wakeWords": ["/home/me/own.json"]}, "wake words")):
            with self.subTest(change), self.assertNoLogs("familiar_speaker.remote", "ERROR"):
                self.told(**change, volume=50)
                self.assertIn(said, self.done()["problem"])
                kept = config.load(self.folder)
                self.assertEqual(("default", "default", ["hey_jarvis"], 50), (kept.microphone, kept.speaker, kept.wake_words, kept.volume))
        self.told(wakeWords=["hey_jarvis"])
        self.assertIsNone(self.done()["problem"])
        self.assertNotIn("-D anything", self.opened)

    def test_an_uploaded_wake_word_is_fetched_once_checked_and_kept(self):
        self.connect()
        about = {"key": WORD, "phrase": "Hey Familiar", "sha256": hashlib.sha256(self.model).hexdigest(), "cutoff": 0.97, "window": 5}
        self.told(wakeWords=[WORD], files=[about | {"sha256": "0" * 64}])
        self.assertIn("wake words", self.done()["problem"])
        self.loads = False
        self.told(files=[about])
        self.assertIn("wake words", self.done()["problem"])
        self.assertEqual([], list((self.folder / "wake-words").iterdir()))

        self.loads = True
        self.told()
        self.assertIsNone(self.done()["problem"])
        manifest = json.loads((self.folder / "wake-words" / f"{WORD}.json").read_text(encoding="utf-8"))
        self.assertEqual(("Hey Familiar", f"{WORD}.tflite", 0.97), (manifest["wake_word"], manifest["model"], manifest["micro"]["probability_cutoff"]))
        fetched = self.fetched
        self.told(wakeWords=["hey_jarvis", WORD])
        self.assertIsNone(self.done()["problem"])
        self.assertEqual(fetched, self.fetched)

    def test_it_waits_until_nobody_is_talking_to_it(self):
        self.connect()
        self.session.woken("Hey Test")
        self.told(volume=10)
        time.sleep(0.2)
        self.assertEqual(100, self.remote.settings.volume)
        self.session._sleep()
        self.done()
        self.assertEqual(10, self.remote.settings.volume)

    def test_only_what_is_for_it_and_a_chime_is_heard(self):
        self.connect()
        before = len(self.reports)
        self.remote.on_event(Event("speaker", {"speakerId": "another", "action": "changed"}))
        self.remote.on_event(Event("speaker", {"speakerId": "another", "action": "chime"}))
        time.sleep(0.05)
        self.assertEqual((before, []), (len(self.reports), self.played))
        self.remote.on_event(Event("speaker", {"speakerId": "s1", "action": "chime"}))
        until(lambda: b"".join(self.played) == audio.CHIME)

    def test_an_older_server_leaves_it_as_it_is(self):
        self.failures = [ApiError(404, "Not found")]
        self.remote.on_event(Event("ready", {}))
        until(lambda: self.reports)
        time.sleep(0.05)
        self.assertEqual((1, "Old"), (len(self.reports), self.remote.settings.name))

    def test_a_microphone_that_stops_is_said(self):
        self.connect()
        self.gone = True
        until(lambda: self.reports[-1]["problem"], seconds=10)
        self.assertIn("plugged in", self.reports[-1]["problem"])
        self.gone = False
        until(lambda: self.reports[-1]["problem"] is None, seconds=10)


class SoundTests(unittest.TestCase):
    def test_the_devices_are_read_from_alsas_list(self):
        listed = ("null\n    Discard all samples\nhw:CARD=Headset,DEV=0\n    USB Headset, USB Audio\n    Direct\n"
                  "plughw:CARD=Headset,DEV=0\n    USB Headset, USB Audio\n    Converted\nplughw:CARD=Bare,DEV=0\n")
        self.assertEqual([HEADSET, {"id": "plughw:CARD=Bare,DEV=0", "name": "plughw:CARD=Bare,DEV=0"}], audio.parse_devices(listed))

    def test_half_volume_is_quieter_and_none_is_silence(self):
        peak = lambda pcm: max(abs(s) for s in array.array("h", pcm))
        self.assertIs(audio.CHIME, audio.quieter(audio.CHIME, 100))
        self.assertAlmostEqual(peak(audio.CHIME) / 4, peak(audio.quieter(audio.CHIME, 50)), delta=2)
        self.assertEqual(0, peak(audio.quieter(audio.CHIME, 0)))


if __name__ == "__main__":
    unittest.main()
