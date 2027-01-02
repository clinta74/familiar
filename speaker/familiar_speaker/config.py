"""
What the speaker keeps: its settings, its token, and how far it's got with what the website has set. The
settings are the website's (remote.py); the file is so that it starts the same without the server.
"""

import json
import logging
import os
import tomllib
from dataclasses import dataclass, fields
from pathlib import Path

log = logging.getLogger(__name__)


def default_folder() -> Path:
    base = os.environ.get("XDG_CONFIG_HOME") or Path.home() / ".config"
    return Path(base) / "familiar-speaker"


@dataclass
class Config:
    url: str
    name: str = "Speaker"

    # ALSA device names, from `arecord -L` and `aplay -L`. "default" follows the Pi's own setting.
    microphone: str = "default"
    speaker: str = "default"

    # One, or a list to answer to any of them: ours (okay_computer), pymicro-wakeword's (hey_jarvis,
    # okay_nabu, hey_mycroft, alexa), one uploaded on the website (custom-...), or the path of any
    # microWakeWord model's .json.
    wake_word: str | list[str] = "hey_jarvis"

    # 0-100.
    volume: int = 100

    # Little tones: I'm listening, I didn't catch that.
    sounds: bool = True

    # Answer a question it asked without the wake word again.
    follow_up: bool = True

    # Only when the server's certificate isn't one the Pi already trusts.
    ca_file: str = ""

    @property
    def wake_words(self) -> list[str]:
        return [self.wake_word] if isinstance(self.wake_word, str) else self.wake_word


def load(folder: Path) -> Config:
    with open(folder / "config.toml", "rb") as file:
        values = tomllib.load(file)
    known = {f.name for f in fields(Config)}
    if unknown := set(values) - known:
        # Not an error: going back to an older version has to work with what a newer one left.
        log.warning("config.toml has settings this version doesn't know: %s", ", ".join(sorted(unknown)))
    return Config(**{name: value for name, value in values.items() if name in known})


def save(folder: Path, config: Config) -> None:
    folder.mkdir(parents=True, exist_ok=True)
    # A JSON string, boolean or list of strings is also a TOML one.
    lines = [f"{f.name} = {json.dumps(getattr(config, f.name))}" for f in fields(Config)]
    # Beside it, then over it: they're pulled out of the wall, and half a file would stop it starting.
    new = folder / "config.toml.new"
    with open(new, "w", encoding="utf-8") as file:
        file.write("\n".join(lines) + "\n")
        file.flush()
        os.fsync(file.fileno())
    new.replace(folder / "config.toml")


def wake_word_folder(folder: Path) -> Path:
    """Where the ones uploaded on the website are."""
    return folder / "wake-words"


def load_state(folder: Path) -> dict:
    """The website's settings it's working to, by number, and what it couldn't do of them."""
    try:
        state = json.loads((folder / "state.json").read_text(encoding="utf-8"))
        return {"revision": int(state["revision"]), "problem": state.get("problem")}
    except (OSError, ValueError, KeyError, TypeError, AttributeError):
        return {"revision": 0, "problem": None}


def save_state(folder: Path, state: dict) -> None:
    folder.mkdir(parents=True, exist_ok=True)
    (folder / "state.json").write_text(json.dumps(state) + "\n", encoding="utf-8")


def load_token(folder: Path) -> str:
    return (folder / "token").read_text(encoding="utf-8").strip()


def save_token(folder: Path, token: str) -> None:
    """Readable by its owner only, from the moment it exists: whoever has it can talk as the account."""
    folder.mkdir(parents=True, exist_ok=True)
    path = folder / "token"
    path.unlink(missing_ok=True)
    with os.fdopen(os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600), "w", encoding="utf-8") as file:
        file.write(token + "\n")


def time_zone() -> str:
    """This Pi's IANA zone, so "at seven" means seven here."""
    if zone := os.environ.get("TZ"):
        return zone.lstrip(":")
    try:
        _, found, zone = os.path.realpath("/etc/localtime").partition("zoneinfo/")
        if found:
            return zone
    except OSError:
        pass
    return "UTC"
