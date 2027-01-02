"""familiar-speaker: `setup` once, then `run` (the service does). `test` checks the sound."""

import argparse
import logging
import sys
import threading
from importlib import metadata
from pathlib import Path

from . import audio, config
from .api import ApiError, Event, FamiliarApi


def main() -> None:
    parser = argparse.ArgumentParser(prog="familiar-speaker", description="Talk to a Familiar from a room.")
    parser.add_argument("--config", type=Path, default=config.default_folder(), help="the folder its settings are in")
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("setup", help="sign in to the server, with a code from its website")
    commands.add_parser("run", help="listen for the wake word")
    commands.add_parser("test", help="play a sound, then record you and play it back")
    # For the speaker itself, so it isn't in the list.
    commands.add_parser("check-wake-word").add_argument("manifest", type=Path)
    arguments = parser.parse_args()
    logging.basicConfig(level=logging.INFO, format="%(levelname)s %(message)s")
    if arguments.command == "check-wake-word":
        check_wake_word(arguments.manifest)
        return
    {"setup": setup, "run": run, "test": test}[arguments.command](arguments.config)


def setup(folder: Path) -> None:
    print("On the website: Settings > Speakers > Add a speaker. It gives you a code for this.")
    url = input("Familiar's address (https://...): ").strip().rstrip("/")
    if url.startswith("http://"):
        print("That address isn't encrypted: what's said to it would cross the network in the open.")
        if input("Carry on anyway? (yes/no) ").strip().lower() != "yes":
            return
    elif not url.startswith("https://"):
        sys.exit("It needs the whole address, starting with https://")

    settings = config.load(folder) if (folder / "config.toml").exists() else config.Config(url)
    settings.url = url
    try:
        signed_in = FamiliarApi(url, ca_file=settings.ca_file).sign_in(input("The code: ").strip())
    except (ApiError, OSError) as error:
        sys.exit(f"Couldn't sign in: {error}")

    settings.name = signed_in["name"]
    config.save(folder, settings)
    config.save_token(folder, signed_in["token"])
    # It may be a new speaker to the website, so nothing it was told before counts.
    config.save_state(folder, {"revision": 0, "problem": None})
    print(f"Signed in as {settings.name}. Next: familiar-speaker test")
    print("The rest is on the website: its name and room, wake words, volume, microphone and loudspeaker.")


def run(folder: Path) -> None:
    from .detect import MicroWakeWord, Silero
    from .remote import Remote
    from .session import Session

    settings = _settings(folder)

    def load_wake(names: list[str]) -> MicroWakeWord:
        return MicroWakeWord(names, config.wake_word_folder(folder))

    try:
        wake = load_wake(settings.wake_words)
    except (ValueError, OSError) as error:
        # Better to answer to something than not to start: nobody could put it right from the website.
        logging.error("%s Listening for Hey Jarvis.", error)
        settings.wake_word = "hey_jarvis"
        config.save_state(folder, {"revision": 0, "problem": None})
        wake = load_wake(settings.wake_words)

    api = FamiliarApi(settings.url, config.load_token(folder), config.time_zone(), settings.ca_file)
    remote = Remote(api, folder, settings, load_wake, _version())
    player = audio.Player(lambda: audio.Aplay(remote.settings.speaker))
    session = Session(api, wake, Silero(), player,
                      sounds=settings.sounds, follow_up=settings.follow_up, volume=settings.volume)
    player.on_idle = session.on_player_idle

    def on_event(event: Event) -> None:
        remote.on_event(event)
        session.on_event(event)

    stop = threading.Event()
    threading.Thread(target=api.listen, args=(on_event, stop), name="stream", daemon=True).start()
    try:
        remote.run(session)
    except KeyboardInterrupt:
        stop.set()
        remote.stop()


def check_wake_word(manifest: Path) -> None:
    """Loads a wake word and gives it a second of quiet. Whether that works is the exit code (remote.py)."""
    from .detect import FRAME_BYTES, MicroWakeWord

    model = MicroWakeWord([str(manifest)])
    for _ in range(32):
        model.heard(bytes(FRAME_BYTES))


def test(folder: Path) -> None:
    settings = _settings(folder)
    _play(settings, audio.CHIME)
    print("You should have heard a chime. Say something for four seconds...")
    frames = []
    for frame in audio.microphone(settings.microphone):
        frames.append(frame)
        if len(frames) >= 125:
            break
    if not frames:
        sys.exit("Nothing came from the microphone. `arecord -L` lists them; put one in config.toml.")
    print("...and this is what it heard.")
    # 16 kHz mono to 48 kHz stereo: each sample three times over, on both sides.
    heard = b"".join(frames)
    _play(settings, b"".join(heard[i:i + 2] * 6 for i in range(0, len(heard), 2)))


def _version() -> str:
    try:
        return metadata.version("familiar-speaker")
    except metadata.PackageNotFoundError:
        return ""


def _play(settings: config.Config, pcm: bytes) -> None:
    output = audio.Aplay(settings.speaker)
    output.write(pcm)
    output.finish()


def _settings(folder: Path) -> config.Config:
    try:
        return config.load(folder)
    except FileNotFoundError:
        sys.exit("It isn't set up yet: run `familiar-speaker setup`.")
    except ValueError as error:
        sys.exit(str(error))


if __name__ == "__main__":
    main()
