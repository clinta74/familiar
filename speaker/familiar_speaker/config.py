"""What the speaker is told once, at setup, and keeps: a settings file, and its token beside it."""

import json
import os
import tomllib
from dataclasses import dataclass, fields
from pathlib import Path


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
    # okay_nabu, hey_mycroft, alexa), or the path of any microWakeWord model's .json.
    wake_word: str | list[str] = "hey_jarvis"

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
        raise ValueError(f"config.toml has settings this version doesn't know: {', '.join(sorted(unknown))}")
    return Config(**values)


def save(folder: Path, config: Config) -> None:
    folder.mkdir(parents=True, exist_ok=True)
    # A JSON string, boolean or list of strings is also a TOML one.
    lines = [f"{f.name} = {json.dumps(getattr(config, f.name))}" for f in fields(Config)]
    (folder / "config.toml").write_text("\n".join(lines) + "\n", encoding="utf-8")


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
