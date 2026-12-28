# Familiar speaker

Talk to your familiar from a room, with no phone: a Raspberry Pi with a microphone and a speaker.
Say the wake word, ask, and it answers in the familiar's own voice. The plan it's part of is
[docs/DEVICES.md](../docs/DEVICES.md).

**Not yet run on a Pi.** Its tests pass, and it has talked to a real server from a PC with recorded
speech. The microphone, the wake word and the sound card are what's left to try.

## What it does

- Listens for the wake word on the Pi. Nothing leaves the room until it's heard.
- Sends what's said next, up to the first pause, and plays the reply.
- After a question of its own ("for how long?"), listens for the answer without the wake word.
- The wake word during a reply stops it and listens.
- Chimes and speaks timers, reminders and announcements.
- Plays only replies to what was said to it, not ones to your phone.
- Says no to anything that asks first, such as unlocking a door: anyone in the room could say yes.
  For now that includes remembering something straight after a look-up.

## What it needs

- **A Pi Zero 2 W, Pi 2B or newer.** Not the first Pi Zero or a Pi Pico.
- **A microphone and speaker ALSA can use.** It should have echo cancellation, or it will hear
  itself: a USB speakerphone, or the reSpeaker XVF3800 with its USB firmware.
- **Familiar's server from this version or later.** An older one works, but may say hello out of
  nowhere when the speaker connects.
- **An account for the speaker,** made on the website like anyone's. Anyone in the room talks as that
  account, so don't use your own.

## Setting it up

1. Flash Raspberry Pi OS Lite with Raspberry Pi Imager; set the Wi-Fi, a user and SSH there. Use the
   64-bit one if the Pi can run it (a Zero 2 W, or a Pi 2B marked v1.2). An earlier Pi 2B needs the
   32-bit one, where step 3 has to build a package or two and takes a while.
2. Copy this folder to the Pi, from the repository on your computer:
   ```
   scp -r speaker <user>@<pi>:familiar-speaker-source
   ```
3. On the Pi:
   ```
   sudo apt install -y python3-venv python3-dev build-essential alsa-utils mpg123
   python3 -m venv ~/familiar-speaker
   ~/familiar-speaker/bin/pip install ~/familiar-speaker-source
   ```
4. Sign it in, then check the sound:
   ```
   ~/familiar-speaker/bin/familiar-speaker setup
   ~/familiar-speaker/bin/familiar-speaker test
   ```
   If it's the wrong microphone or speaker, find the right names with `arecord -L` and `aplay -L`, and
   put them in `~/.config/familiar-speaker/config.toml`.
5. Try it with `~/familiar-speaker/bin/familiar-speaker run`: "Hey Jarvis", then a question.
6. Keep it running, from now on and after a restart:
   ```
   mkdir -p ~/.config/systemd/user
   cp ~/familiar-speaker-source/familiar-speaker.service ~/.config/systemd/user/
   systemctl --user enable --now familiar-speaker
   sudo loginctl enable-linger $USER
   ```
   Its log: `journalctl --user -u familiar-speaker -f`

To sign a speaker out, remove it from its account's devices in Settings on the website.

## Settings

In `~/.config/familiar-speaker/config.toml`; restart the service after a change.

| Setting | |
|---|---|
| `microphone`, `speaker` | ALSA device names |
| `wake_word` | `hey_jarvis`, `okay_nabu`, `hey_mycroft` or `alexa`, or the path of a microWakeWord model's `.json` |
| `sounds` | The little tones when it starts listening or didn't catch something. Timers chime regardless |
| `follow_up` | Listen for the answer when it asks something |
| `ca_file` | The server's certificate authority, if the Pi doesn't already trust it |

## Changing it

`python -m unittest` in this folder: the tests need no Pi, sound card or packages.
