"""Everything but the sound card and the two models, which stand in here: `python -m unittest` in speaker/."""

import json
import tempfile
import threading
import time
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

from familiar_speaker import audio, config
from familiar_speaker.api import ApiError, Event, FamiliarApi, parse_events
from familiar_speaker.audio import PLAY_BYTES_PER_SECOND, Clip, Player
from familiar_speaker.detect import FRAME_BYTES, FRAME_MS, Heard, Once, SpeechDetector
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

    def send_spoken(self, wav, over_reply):
        self.sent.append(wav)
        self.gate.wait(3)
        if isinstance(self.answer, Exception):
            raise self.answer
        return self.answer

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
        self.session = Session(self.api, FakeModel(), FakeModel(), self.player, decode=lambda mp3: mp3,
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
                               decode=lambda mp3: bytes(PLAY_BYTES_PER_SECOND * 2), sounds=False, clock=lambda: self.now)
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
                status, body = (200, {"token": "fam_x"}) if "login" in self.path else (429, {"error": "Slow down."})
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

    def test_a_misspelt_setting_is_said(self):
        with tempfile.TemporaryDirectory() as folder:
            (Path(folder) / "config.toml").write_text('url = "https://familiar.test"\nmicrofone = "x"\n', encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "microfone"):
                config.load(Path(folder))


if __name__ == "__main__":
    unittest.main()
