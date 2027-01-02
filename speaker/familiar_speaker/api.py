"""The server, as a phone sees it: a device token, one event stream, and a few POSTs (PLAN.md §3.1)."""

import json
import logging
import ssl
import threading
import urllib.error
import urllib.parse
import urllib.request
from collections.abc import Callable, Iterator
from dataclasses import dataclass

log = logging.getLogger(__name__)

# How long to wait to be told whether to answer. Two answers are better than none, so after this it does.
WOKEN_TIMEOUT = 0.6

# What sending a recording gives back, in place of a message's id, when another speaker is answering it.
ELSEWHERE = "elsewhere"

# The server pings an idle stream every 15 s, so this long without a byte means it's gone.
STREAM_TIMEOUT = 45
REQUEST_TIMEOUT = 60


class ApiError(Exception):
    def __init__(self, status: int, message: str):
        super().__init__(message)
        self.status = status


@dataclass
class Event:
    type: str
    data: dict
    id: str | None = None


def parse_events(lines: Iterator[bytes]) -> Iterator[Event]:
    """Server-sent events from a response's lines. Comments (the pings) and retry hints are skipped."""
    event_id: str | None = None
    kind = ""
    data: list[str] = []
    for raw in lines:
        line = raw.decode("utf-8").rstrip("\r\n")
        if not line:
            if kind and data:
                yield Event(kind, json.loads("\n".join(data)), event_id)
            event_id, kind, data = None, "", []
            continue
        field, _, value = line.partition(":")
        value = value.removeprefix(" ")
        if field == "event":
            kind = value
        elif field == "data":
            data.append(value)
        elif field == "id":
            event_id = value


class FamiliarApi:
    def __init__(self, url: str, token: str = "", time_zone: str = "UTC", ca_file: str = ""):
        self._base = url.rstrip("/")
        self._token = token
        self._zone = urllib.parse.quote(time_zone, safe="")
        self._tls = ssl.create_default_context(cafile=ca_file or None) if url.startswith("https:") else None

    def sign_in(self, code: str) -> dict:
        """Uses a code from the website: a long-lived token for this speaker, its name and its room."""
        body = json.dumps({"code": code}).encode()
        with self._open("POST", "/api/auth/devices/speaker", body, "application/json") as response:
            return json.load(response)

    def report(self, status: dict) -> dict:
        """How the speaker is, answered with how it should be."""
        body = json.dumps(status).encode()
        with self._open("PUT", "/api/speaker/status", body, "application/json") as response:
            return json.load(response)

    def wake_word(self, word_id: str, most: int) -> bytes:
        """An uploaded wake word's model."""
        with self._open("GET", f"/api/speaker/wake-words/{urllib.parse.quote(word_id, safe='')}") as response:
            data = response.read(most + 1)
        if len(data) > most:
            raise ValueError("That's too big to be a wake word.")
        return data

    def send_spoken(self, wav: bytes, over_reply: bool) -> str | None:
        """What was said. Returns the message's id, None if there were no words in it, or ELSEWHERE."""
        path = f"/api/conversation/audio?timeZone={self._zone}&overReply={str(over_reply).lower()}"
        with self._open("POST", path, wav, "audio/wav") as response:
            if response.status == 204:
                return ELSEWHERE if response.headers.get("X-Heard-Elsewhere") else None
            return json.load(response)["id"]

    def woken(self, clear: float, ago_ms: int) -> bool:
        """It heard the wake word, and others may have. Whether it's the one to answer."""
        body = json.dumps({"clear": round(clear, 1), "agoMs": ago_ms}).encode()
        with self._open("POST", "/api/speaker/woken", body, "application/json", timeout=WOKEN_TIMEOUT) as response:
            return bool(json.load(response)["yours"])

    def interrupt(self, reply_id: str | None, heard: str | None) -> None:
        body = json.dumps({"replyId": reply_id, "heard": heard}).encode()
        self._open("POST", "/api/conversation/interrupt", body, "application/json").close()

    def confirm(self, call_id: str, approve: bool) -> None:
        body = json.dumps({"callId": call_id, "approve": approve}).encode()
        self._open("POST", "/api/conversation/confirm", body, "application/json").close()

    def clip(self, path: str) -> bytes:
        if not path.startswith("/"):
            # Only ever the server's own: the token goes with it.
            raise ValueError("A clip's address must be on the server.")
        with self._open("GET", path) as response:
            return response.read()

    def listen(self, on_event: Callable[[Event], None], stop: threading.Event) -> None:
        """Every event, for as long as the program runs: reconnects, and picks up from where it got to."""
        last_id: str | None = None
        wait = 1.0
        while not stop.is_set():
            try:
                headers = {"Last-Event-ID": last_id} if last_id else {}
                path = f"/api/conversation/stream?timeZone={self._zone}&greet=false"
                with self._open("GET", path, headers=headers, timeout=STREAM_TIMEOUT) as response:
                    log.info("Connected to %s", self._base)
                    for event in parse_events(response):
                        wait = 1.0
                        last_id = event.id or last_id
                        try:
                            on_event(event)
                        except Exception:
                            # One event it couldn't follow isn't a reason to stop hearing the rest.
                            log.exception("Couldn't handle %s", event.type)
                        if stop.is_set():
                            return
            except ApiError as error:
                if error.status == 401:
                    log.error("The server has signed this speaker out. Get a code from Settings > Speakers, and run `familiar-speaker setup`.")
                    wait = 60.0
                else:
                    log.warning("The server answered %s: %s", error.status, error)
            except (OSError, ValueError) as error:
                log.warning("Lost the server: %s", error)
            stop.wait(wait)
            wait = min(wait * 2, 60.0)

    def _open(self, method: str, path: str, body: bytes | None = None, content_type: str | None = None,
              headers: dict[str, str] | None = None, timeout: float = REQUEST_TIMEOUT):
        request = urllib.request.Request(self._base + path, data=body, method=method, headers=headers or {})
        if self._token:
            # Unredirected, so a redirect elsewhere never carries it.
            request.add_unredirected_header("Authorization", f"Bearer {self._token}")
        if content_type:
            request.add_header("Content-Type", content_type)
        try:
            return urllib.request.urlopen(request, timeout=timeout, context=self._tls)
        except urllib.error.HTTPError as error:
            with error:
                raise ApiError(error.code, _message(error)) from None


def _message(error: urllib.error.HTTPError) -> str:
    try:
        body = json.loads(error.read())
        return body.get("error") or body.get("message") or error.reason
    except (ValueError, AttributeError):
        return str(error.reason)
