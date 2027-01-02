"""
Records people saying the wake words, to test them with real voices and to train them better. Needs
only Python. Nothing is sent anywhere: the clips go in a folder beside the project, not in it.

    python record.py          on a PC: opens a page that uses its microphone
    python3 record.py --pi    on a speaker, in a terminal: uses the speaker's own microphone
"""

import argparse
import array
import json
import re
import subprocess
import sys
import threading
import time
import tomllib
import wave
import webbrowser
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

RATE = 16_000

# What's asked for, and how many seconds each has. The near misses matter as much as the phrases.
PHRASES = [("hey_familiar", "Hey Familiar"), ("okay_computer", "Okay Computer")]
WAYS = ["as you normally would", "quickly", "slowly", "quietly", "from across the room", "facing away", "as you normally would", "a bit louder",
        "half asleep", "as you normally would"]
NEAR = ["Hey, are you familiar with it?", "That looks familiar.", "Hey, family.", "Hey Amelia.",
        "Okay, go ahead.", "My computer is slow.", "Okay, compute it.", "Okay, come here."]
# It records from when the phrase is shown, as some people start at once, and goes on until they've
# stopped, for this much longer at most: three seconds from "Recording" alone cut a third of the first clips.
LATE = 3
TALK = "Talk about anything for a minute: your day, or read something out. Don't say either wake word."
PROMPTS = [
    *({"kind": key, "say": phrase, "how": way, "seconds": 3} for way in WAYS for key, phrase in PHRASES),
    *({"kind": "near", "say": words, "how": "as you normally would", "seconds": 3} for words in NEAR),
    {"kind": "talk", "say": TALK, "how": "", "seconds": 60},
]


def clean(text: str) -> str:
    """Safe in a file's name."""
    return re.sub(r"[^a-z0-9]+", "-", text.lower()).strip("-")[:40] or "someone"


def clip_path(folder: Path, who: str, where: str, prompt: dict, number: int) -> Path:
    path = folder / clean(who) / f"{prompt['kind']}_{clean(where)}_{time.strftime('%Y%m%d-%H%M%S')}_{number:02}.wav"
    path.parent.mkdir(parents=True, exist_ok=True)
    return path


PAGE = """<!doctype html><html lang="en"><meta charset="utf-8"><title>Record the wake words</title>
<meta name="viewport" content="width=device-width">
<style>
 body { font: 18px/1.5 system-ui; max-width: 36rem; margin: 3rem auto; padding: 0 1rem; background: #15131c; color: #eee; }
 input, select, button { font: inherit; padding: .6rem .8rem; border-radius: .6rem; border: 1px solid #555; background: #221f2e; color: inherit; }
 label { display: block; margin: 1rem 0; } label input, label select { display: block; width: 100%; box-sizing: border-box; margin-top: .3rem; }
 button { background: #6d54b5; border: 0; cursor: pointer; margin-right: .5rem; } button.quiet { background: #333; }
 #say { font-size: 2.2rem; line-height: 1.25; margin: 1.5rem 0 .2rem; } #how, .muted { color: #aaa; } [hidden] { display: none; }
 #bar { height: 12px; border-radius: 6px; background: #333; overflow: hidden; margin: 1.5rem 0; } #level { height: 100%; width: 0; background: #6fcf97; }
 #state { font-weight: 600; min-height: 1.6em; }
</style>
<h1>Record the wake words</h1>
<form id="start">
 <p>It shows something to say and records until you've said it, one after another: about three minutes each. The last is a
 minute of ordinary talk. The clips stay on this PC.</p>
 <label>Who's talking? <input id="who" required maxlength="40" autocomplete="off"></label>
 <label>How far from the microphone, and what's on? <input id="where" maxlength="40" value="desk, quiet"></label>
 <label>Microphone <select id="mic"><option value="">The usual one</option></select></label>
 <button>Start</button>
</form>
<div id="take" hidden>
 <p class="muted" id="count"></p><p id="say"></p><p id="how"></p>
 <div id="bar"><div id="level"></div></div><p id="state" aria-live="polite"></p>
 <button id="pause">Pause</button><button id="again" class="quiet">Redo the last one</button><button id="skip" class="quiet">Skip</button>
</div>
<p id="done" hidden></p>
<script>
const PROMPTS = __PROMPTS__, $ = id => document.getElementById(id), wait = ms => new Promise(r => setTimeout(r, ms));
let heard = [], recording = false, loudest = 0, lastLoud = 0, paused = false, at = 0, jump = null, saved = [];
async function microphones() {
  const all = (await navigator.mediaDevices.enumerateDevices()).filter(d => d.kind === 'audioinput' && d.label);
  if (all.length) $('mic').replaceChildren(new Option('The usual one', ''), ...all.map(d => new Option(d.label, d.deviceId)));
}
microphones();
async function open() {
  // As the microphone hears it: what a call does to clean it up, a speaker doesn't.
  const audio = { echoCancellation: false, noiseSuppression: false, autoGainControl: false, channelCount: 1 };
  if ($('mic').value) audio.deviceId = { exact: $('mic').value };
  const stream = await navigator.mediaDevices.getUserMedia({ audio }), context = new AudioContext({ sampleRate: __RATE__ });
  const code = 'registerProcessor("tap", class extends AudioWorkletProcessor { process(i) { if (i[0][0]) this.port.postMessage(i[0][0].slice()); return true; } })';
  await context.audioWorklet.addModule(URL.createObjectURL(new Blob([code], { type: 'text/javascript' })));
  const tap = new AudioWorkletNode(context, 'tap');
  tap.port.onmessage = ({ data }) => {
    const peak = data.reduce((m, x) => Math.max(m, Math.abs(x)), 0);
    loudest = Math.max(peak, loudest); $('level').style.width = Math.min(100, Math.sqrt(peak) * 100) + '%';
    if (peak > Math.max(0.01, loudest / 5)) lastLoud = performance.now();
    if (recording) heard.push(data);
  };
  context.createMediaStreamSource(stream).connect(tap); microphones();
}
async function take(prompt) {
  $('count').textContent = `${at + 1} of ${PROMPTS.length}`; $('say').textContent = prompt.say; $('how').textContent = prompt.how;
  heard = []; loudest = 0; recording = true;
  $('state').textContent = 'Get ready\u2026'; await wait(prompt.seconds > 10 ? 3000 : 1100);
  if (jump || paused) return;
  const end = performance.now() + prompt.seconds * 1000;
  const talking = () => performance.now() < end + __LATE__ * 1000 && performance.now() - lastLoud < 800;
  while ((performance.now() < end || talking()) && !jump) { $('state').textContent = '\u25cf Recording' + (prompt.seconds > 10 ? `: ${Math.max(0, Math.ceil((end - performance.now()) / 1000))}` : ''); await wait(50); }
  recording = false; if (jump) return;
  if (loudest < 0.005) { $('state').textContent = "Nothing was heard. Is that the right microphone? Trying again."; await wait(2500); return; }
  const samples = Int16Array.from(heard.flatMap(h => [...h]), x => Math.max(-1, Math.min(1, x)) * 32767);
  const q = new URLSearchParams({ who: $('who').value, where: $('where').value, prompt: at });
  const answer = await fetch('/clip?' + q, { method: 'POST', body: samples.buffer, headers: { 'X-Recorder': '1' } });
  if (!answer.ok) { $('state').textContent = "Couldn't save that. Trying again."; await wait(2000); return; }
  saved.push({ at, file: await answer.text() }); at++;
}
$('pause').onclick = () => { paused = !paused; $('pause').textContent = paused ? 'Carry on' : 'Pause'; if (paused) { jump = 'stay'; $('state').textContent = 'Paused'; } };
$('skip').onclick = () => { jump = 'next'; };
$('again').onclick = () => { jump = 'back'; };
$('start').onsubmit = async event => {
  event.preventDefault();
  try { await open(); } catch (error) { alert("Couldn't use the microphone: " + error.message); return; }
  $('start').hidden = true; $('take').hidden = false;
  while (at < PROMPTS.length) {
    if (jump === 'next') at++;
    const last = jump === 'back' ? saved.pop() : null;
    if (last) { await fetch('/undo?' + new URLSearchParams({ file: last.file }), { method: 'POST', headers: { 'X-Recorder': '1' } }); at = last.at; }
    jump = null;
    if (at >= PROMPTS.length) break;
    if (paused) { $('state').textContent = 'Paused'; await wait(100); continue; }
    await take(PROMPTS[at]);
  }
  $('take').hidden = true; $('done').hidden = false;
  $('done').textContent = `Done: ${saved.length} saved. Thank you! For someone else, or from further away, reload the page.`;
};
</script></html>"""


def page(folder: Path, port: int) -> None:
    written: set[str] = set()
    html = PAGE.replace("__PROMPTS__", json.dumps(PROMPTS)).replace("__RATE__", str(RATE)).replace("__LATE__", str(LATE)).encode()

    class Handler(BaseHTTPRequestHandler):
        def do_GET(self):
            self.answer(200, html, "text/html; charset=utf-8") if self.path == "/" else self.answer(404)

        def do_POST(self):
            from urllib.parse import parse_qs, urlsplit

            # Another site's page can't send this header here, so only ours can save or remove anything.
            if self.headers.get("X-Recorder") != "1":
                return self.answer(403)
            url, size = urlsplit(self.path), int(self.headers.get("Content-Length") or 0)
            asked = {k: v[0] for k, v in parse_qs(url.query).items()}
            if url.path == "/undo" and asked.get("file") in written:
                written.discard(asked["file"])
                (folder / asked["file"]).unlink(missing_ok=True)
                return self.answer(204)
            number = int(asked.get("prompt", "-1"))
            if url.path != "/clip" or not 0 <= number < len(PROMPTS) or not 0 < size <= RATE * 2 * 90:
                return self.answer(400)
            path = clip_path(folder, asked.get("who", ""), asked.get("where", ""), PROMPTS[number], number)
            save(path, self.rfile.read(size))
            name = path.relative_to(folder).as_posix()
            written.add(name)
            print("saved", name, flush=True)
            self.answer(200, name.encode())

        def answer(self, status: int, body: bytes = b"", kind: str = "text/plain"):
            self.send_response(status)
            self.send_header("Content-Type", kind)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def log_message(self, *_):
            pass

    # Only this PC: a browser gives a microphone to a page from here, and nobody else needs it.
    server = ThreadingHTTPServer(("127.0.0.1", port), Handler)
    url = f"http://localhost:{server.server_port}/"
    print(f"Open {url} if it doesn't open by itself. The clips go in {folder}. Ctrl+C when everyone's done.", flush=True)
    threading.Timer(0.5, webbrowser.open, [url]).start()
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass


def save(path: Path, pcm: bytes) -> None:
    with wave.open(str(path), "wb") as out:
        out.setnchannels(1)
        out.setsampwidth(2)
        out.setframerate(RATE)
        out.writeframes(pcm[:len(pcm) // 2 * 2])


def take(device: str, prompt: dict, show) -> bytes:
    """One clip, from when the phrase is shown until it's been said."""
    command = ["arecord", "-q", "-D", device, "-t", "raw", "-f", "S16_LE", "-r", str(RATE), "-c", "1"]
    ready = 3 if prompt["seconds"] > 10 else 1.5
    with subprocess.Popen(command, stdout=subprocess.PIPE) as recorder:
        try:
            pcm, loudest, last_loud = b"", 0, 0.0
            tenth = RATE // 10 * 2
            while True:
                piece = recorder.stdout.read(tenth)
                if len(piece) < tenth:
                    raise subprocess.CalledProcessError(recorder.wait(), command)
                if not pcm:
                    show()  # Only now is it really recording.
                pcm += piece
                now = len(pcm) / 2 / RATE
                if now - 0.1 < ready <= now:
                    print("   recording...", end="", flush=True)
                peak = max(map(abs, array.array("h", piece)))
                loudest = max(peak, loudest)
                if peak > max(300, loudest / 5):
                    last_loud = now
                end = ready + prompt["seconds"]
                if now >= end + LATE or now >= end and now - last_loud >= 0.8:
                    return pcm
        finally:
            recorder.terminate()


def speaker(folder: Path) -> None:
    settings = Path.home() / ".config/familiar-speaker/config.toml"
    device = tomllib.loads(settings.read_text(encoding="utf-8")).get("microphone", "default") if settings.exists() else "default"
    service = ["systemctl", "--user"]
    who, where = input("Who's talking? "), input("How far from the microphone, and what's on? (3 m, tv on) ")
    # It has the microphone, and it would answer.
    running = subprocess.run([*service, "is-active", "-q", "familiar-speaker"]).returncode == 0
    if running:
        print("The speaker stops listening until this is done.")
        subprocess.run([*service, "stop", "familiar-speaker"], check=True)
    count = 0
    try:
        print("It shows something to say, then records. Ctrl+C stops, and keeps what's been done.\n")
        for number, prompt in enumerate(PROMPTS):
            words = f"{number + 1} of {len(PROMPTS)}   {prompt['say']}   {'(' + prompt['how'] + ')' if prompt['how'] else ''}"
            pcm = take(device, prompt, lambda words=words: print(words))
            save(clip_path(folder, who, where, prompt, number), pcm)
            count += 1
            print(" saved")
    except KeyboardInterrupt:
        print()
    except subprocess.CalledProcessError as error:
        print(f"\nThe microphone didn't work: {error}")
    finally:
        if running:
            subprocess.run([*service, "start", "familiar-speaker"])
            print("The speaker is listening again.")
        print(f"{count} saved in {folder}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description="Record people saying the wake words.")
    parser.add_argument("--pi", action="store_true", help="in a terminal on a speaker, with its own microphone")
    parser.add_argument("--folder", type=Path, help="where the clips go")
    parser.add_argument("--port", type=int, default=5290)
    chosen = parser.parse_args()
    if chosen.pi:
        speaker(chosen.folder or Path.home() / "familiar-voices")
    else:
        page((chosen.folder or Path(__file__).resolve().parents[3] / "familiar-voices").resolve(), chosen.port)
    sys.exit(0)
