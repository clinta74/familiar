# Familiar speaker

Talk to your familiar from a room, with no phone: a Raspberry Pi with a microphone and a speaker.
Say the wake word, ask, and it answers in the familiar's own voice. The plan it's part of is
[docs/DEVICES.md](../docs/DEVICES.md).

**Working on a Pi 2B with a USB headset** (2026-12-28): the wake word, questions and timers. Still to try:
a microphone across a room, and being heard over its own voice.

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

The commands are for the test Pi: a Pi 2B called `pi-familiar`, signed in to as `clint`. For another,
change those two. If the name isn't found, try `pi-familiar.local`, or its address from the router.

1. Flash Raspberry Pi OS Lite with Raspberry Pi Imager. In its settings, give it the hostname
   `pi-familiar` and the user `clint`, and turn on SSH. A Pi 2B has no Wi-Fi of its own: it needs a
   network cable, or a USB adapter and the Wi-Fi set there too. Use the
   64-bit one if the Pi can run it (a Zero 2 W, or a Pi 2B marked v1.2). An earlier Pi 2B needs the
   32-bit one.
2. Copy this folder to the Pi, from the repository on your computer:
   ```
   scp -r speaker clint@pi-familiar:familiar-speaker-source
   ```
3. Sign in to the Pi with `ssh clint@pi-familiar`. The rest is done there:
   ```
   sudo apt install -y python3-venv python3-dev build-essential alsa-utils mpg123 libopenblas0
   python3 -m venv ~/familiar-speaker
   ~/familiar-speaker/bin/pip install --prefer-binary ~/familiar-speaker-source
   ```
   Without `--prefer-binary`, a 32-bit Pi can spend hours building the newest numpy, when the one before
   it is there ready-made.
4. Sign it in, then check the sound:
   ```
   ~/familiar-speaker/bin/familiar-speaker setup
   ~/familiar-speaker/bin/familiar-speaker test
   ```
   You should hear a chime, then yourself. If not, see "Choosing the microphone and speaker" below.
5. Try it with `~/familiar-speaker/bin/familiar-speaker run`: "Hey Jarvis", then a question.
6. Keep it running, from now on and after a restart:
   ```
   mkdir -p ~/.config/systemd/user
   cp ~/familiar-speaker-source/familiar-speaker.service ~/.config/systemd/user/
   systemctl --user enable --now familiar-speaker
   sudo loginctl enable-linger $USER
   ```
   Its log: `sudo journalctl _SYSTEMD_USER_UNIT=familiar-speaker.service -f`

   (`journalctl --user` says "No journal files were found" on Raspberry Pi OS, which keeps its log in memory
   to spare the SD card. So the log also starts again whenever the Pi does.) How often it's woken since then:
   `sudo journalctl _SYSTEMD_USER_UNIT=familiar-speaker.service | grep -c Woken`. That counts real
   questions too. Run by hand, it prints to the terminal instead, and nothing's in the log.

## Choosing the microphone and speaker

For testing, a USB headset is easiest: it's both in one, and it can't hear itself. The Pi may go on using
its own headphone jack, though, so it has to be told. List what there is:

```
arecord -L
aplay -L
```

Find the lines starting `plughw:` that name the headset, and put them in
`~/.config/familiar-speaker/config.toml`. They'll look something like this:

```
microphone = "plughw:CARD=Headset,DEV=0"
speaker = "plughw:CARD=Headset,DEV=0"
```

Then run `test` again. A headset says nothing about hearing across a room, or over its own voice: those
need the real microphone.

## If it says "Lost the server: The read operation timed out"

It reached the server, but a proxy in front is holding the stream back. Update the site's image, which now
asks the proxy not to. Or in Nginx Proxy Manager, edit Familiar's proxy host and turn on **Websockets
Support**.

## Updating it

On the Pi, clear out the old copy: `rm -r ~/familiar-speaker-source`. Copy the folder over again (step 2),
then on the Pi:

```
~/familiar-speaker/bin/pip install --force-reinstall --no-deps ~/familiar-speaker-source
systemctl --user restart familiar-speaker
```

It stays signed in, and keeps its settings.

## Signing it out

To sign a speaker out, remove it from its account's devices in Settings on the website.

## Settings

In `~/.config/familiar-speaker/config.toml`; restart the service after a change.

| Setting | |
|---|---|
| `microphone`, `speaker` | ALSA device names |
| `wake_word` | `okay_computer`, `hey_jarvis`, `okay_nabu`, `hey_mycroft` or `alexa`, or the path of a microWakeWord model's `.json`. For several at once, a list: `["okay_computer", "hey_jarvis"]` |
| `sounds` | The little tones when it starts listening or didn't catch something. Timers chime regardless |
| `follow_up` | Listen for the answer when it asks something |
| `ca_file` | The server's certificate authority, if the Pi doesn't already trust it |

## Changing it

`python -m unittest` in this folder: the tests need no Pi, sound card or packages.
