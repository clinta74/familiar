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
- With other speakers about, asks the server which heard you best, and only that one answers.
- Chimes and speaks timers, reminders and announcements.
- Plays only replies to what was said to it, not ones to your phone.
- Takes its settings from the website: room, wake words, volume, microphone and loudspeaker. If one
  doesn't work, it goes back to what it had, and the website says so.
- Says no to anything that asks first, such as unlocking a door: anyone in the room could say yes.
  For now that includes remembering something straight after a look-up.

## What it needs

- **A Pi Zero 2 W, Pi 2B or newer.** Not the first Pi Zero or a Pi Pico.
- **A microphone and speaker ALSA can use.** It should have echo cancellation, or it will hear
  itself: a USB speakerphone, or the reSpeaker XVF3800 with its USB firmware.
- **Familiar's server from this version or later,** to add a speaker. One that's signed in already
  carries on with an older server, set by its own file.
- **An account for the home.** Anyone in the room talks as it, so don't use your own. An administrator
  makes it on the website, in Settings > Household > "Set up the speakers' account". Then everyone in the
  household can add speakers and change them.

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
4. On the website, in Settings > Speakers, under "Add a speaker", get a code. Then sign the Pi in
   with it, and check the sound:
   ```
   ~/familiar-speaker/bin/familiar-speaker setup
   ~/familiar-speaker/bin/familiar-speaker test
   ```
   `setup` asks for Familiar's address and the code. The Pi then turns up in Settings > Speakers as "New
   speaker": give it a name and a room there. From `test`,
   you should hear a chime, then yourself. If not, see "Choosing the microphone and speaker" below.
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

Once it works, the rest can be chosen on the website.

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

It stays signed in, and keeps its settings. One signed in with a password, before version 0.2, turns up in
Settings > Speakers by itself the first time it connects. Give it a room there.

## Signing it out

Remove it in Settings > Speakers. If it's ever signed out by itself (changing the home account's password
does that), choose "Sign in again" there for a code, and run `setup`: it keeps its name and settings.

## Settings

Change them on the website, in Settings > Speakers. The speaker keeps a copy in
`~/.config/familiar-speaker/config.toml`, so it starts the same without the server. A change made in the file
lasts only until the next one on the website, except for these two, which are only there:

| Setting | |
|---|---|
| `url` | Familiar's address |
| `ca_file` | The server's certificate authority, if the Pi doesn't already trust it |

`wake_word` in the file can also be the path of a microWakeWord model's `.json`, to try one out. To use one
properly, upload its `.json` and `.tflite` in Settings > Speakers.

## Changing it

`python -m unittest` in this folder: the tests need no Pi, sound card or packages.
