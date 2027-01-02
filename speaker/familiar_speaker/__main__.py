"""familiar-speaker: `setup` once, then `run` (the service does). `test` checks the sound."""

import argparse
import getpass
import logging
import socket
import sys
import threading
import time
from pathlib import Path

from . import audio, config
from .api import ApiError, FamiliarApi


def main() -> None:
    parser = argparse.ArgumentParser(prog="familiar-speaker", description="Talk to a Familiar from a room.")
    parser.add_argument("--config", type=Path, default=config.default_folder(), help="the folder its settings are in")
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("setup", help="sign in to the server, as the account this speaker talks to")
    commands.add_parser("run", help="listen for the wake word")
    commands.add_parser("test", help="play a sound, then record you and play it back")
    arguments = parser.parse_args()
    logging.basicConfig(level=logging.INFO, format="%(levelname)s %(message)s")
    {"setup": setup, "run": run, "test": test}[arguments.command](arguments.config)


def setup(folder: Path) -> None:
    url = input("Familiar's address (https://...): ").strip().rstrip("/")
    if url.startswith("http://"):
        print("That address isn't encrypted: your password would cross the network in the open.")
        if input("Carry on anyway? (yes/no) ").strip().lower() != "yes":
            return
    elif not url.startswith("https://"):
        sys.exit("It needs the whole address, starting with https://")

    name = input(f"Which room is this speaker in? [{socket.gethostname()}] ").strip() or socket.gethostname()
    settings = config.load(folder) if (folder / "config.toml").exists() else config.Config(url)
    settings.url, settings.name = url, name

    print("Which account does it talk to? Anyone in the room will be talking as them, so give the")
    print("speaker an account of its own.")
    username = input("Username: ").strip()
    try:
        token = FamiliarApi(url, ca_file=settings.ca_file).sign_in(username, getpass.getpass("Password: "), f"{name} speaker")
    except (ApiError, OSError) as error:
        sys.exit(f"Couldn't sign in: {error}")

    config.save(folder, settings)
    config.save_token(folder, token)
    print(f"Signed in. Its settings are in {folder / 'config.toml'}. Next: familiar-speaker test")


def run(folder: Path) -> None:
    from .detect import MicroWakeWord, Silero
    from .session import Session

    settings = _settings(folder)
    api = FamiliarApi(settings.url, config.load_token(folder), config.time_zone(), settings.ca_file)
    player = audio.Player(lambda: audio.Aplay(settings.speaker))
    session = Session(api, MicroWakeWord(settings.wake_words), Silero(), player,
                      sounds=settings.sounds, follow_up=settings.follow_up)
    player.on_idle = session.on_player_idle

    stop = threading.Event()
    threading.Thread(target=api.listen, args=(session.on_event, stop), name="stream", daemon=True).start()
    try:
        while True:
            for frame in audio.microphone(settings.microphone):
                session.on_frame(frame)
            logging.warning("The microphone stopped. Trying it again.")
            time.sleep(3)
    except KeyboardInterrupt:
        stop.set()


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
