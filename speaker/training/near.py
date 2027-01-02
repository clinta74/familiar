"""
How often the nearer of two speakers in a room is the one picked (docs/SPEAKERS.md, section 7), in
made-up rooms with the real wake words. Run it after clips.sh, for the phrases it's given:

    python /opt/training/near.py /opt/speaker hey_familiar okay_computer

Each time: a voice, one speaker 0.7 to 2.5 m from it and another 1.5 to 3 times as far. The voice
falls off with distance and its echo doesn't, a fan hums, and the microphones differ in how sensitive
they are and how much they hiss.
"""

import glob
import random
import sys
from concurrent.futures import ProcessPoolExecutor
from math import gcd
from pathlib import Path

import numpy as np
from scipy.io import wavfile
from scipy.signal import fftconvolve, resample_poly

sys.path.insert(0, sys.argv[1])
from familiar_speaker.detect import FRAME_BYTES, Clearness, MicroWakeWord  # noqa: E402

RATE = 16_000
SECONDS = 12
TIMES = 1000
PHRASES = sys.argv[2:]
CLIPS = {p: sorted(glob.glob(f"/w/clips/{p}/*.wav"))[::37] for p in PHRASES}
ECHOES = sorted(glob.glob("/w/rirs/**/*.wav", recursive=True))


def read(path: str) -> np.ndarray:
    rate, x = wavfile.read(path)
    x = (x[:, 0] if x.ndim > 1 else x).astype(float) / (np.iinfo(x.dtype).max if x.dtype.kind == "i" else 1)
    return x if rate == RATE else resample_poly(x, RATE // gcd(rate, RATE), rate // gcd(rate, RATE))


def noticed(phrase: str, sound: np.ndarray) -> tuple[float, float, float] | None:
    """When, how clear, and how loud."""
    pcm = (np.clip(sound, -1, 1) * 32767).astype("<i2")
    data = pcm.tobytes()
    wake, clearness = MicroWakeWord([phrase]), Clearness()
    for at in range(0, len(data) - FRAME_BYTES + 1, FRAME_BYTES):
        frame = data[at:at + FRAME_BYTES]
        clearness.heard(frame)
        if wake.heard(frame):
            return at / 2 / RATE, clearness.now(), float(np.abs(pcm[max(0, at // 2 - RATE):at // 2 + 1].astype(float)).max())
    return None


def once(seed: int):
    noise, pick = np.random.default_rng(seed), random.Random(seed)
    phrase = PHRASES[seed % len(PHRASES)]
    voice = read(pick.choice(CLIPS[phrase]))
    voice /= np.abs(voice).max()
    said = np.zeros(RATE * SECONDS)
    start = len(said) - RATE - len(voice)
    said[start:start + len(voice)] = voice

    spectrum = np.fft.rfft(noise.standard_normal(len(said)))
    hum = np.fft.irfft(spectrum / np.sqrt(np.arange(len(spectrum)) + 1), len(said))
    hum *= 10 ** (pick.uniform(-50, -32) / 20) / hum.std()

    echo = read(pick.choice(ECHOES))
    straight = int(np.abs(echo).argmax())
    echo = echo[straight + RATE // 200:straight + RATE * 6 // 10]
    echo = echo / np.sqrt((echo ** 2).sum()) * pick.uniform(0.15, 0.35)

    near = pick.uniform(0.7, 2.5)
    heard = []
    for metres in (near, near * pick.uniform(1.5, 3)):
        room = np.zeros(len(echo) + 80)
        room[0] = 1 / metres
        room[80:] += echo * pick.uniform(0.8, 1.25)
        sound = fftconvolve(said, room)[:len(said)] + hum * 10 ** (pick.uniform(-2, 2) / 20)
        sound += noise.standard_normal(len(sound)) * 10 ** (pick.uniform(-62, -48) / 20)
        heard.append(noticed(phrase, sound * 10 ** (pick.uniform(-18, 0) / 20)))
    return heard


if __name__ == "__main__":
    with ProcessPoolExecutor(6) as workers:
        both = [(a, b) for a, b in workers.map(once, range(TIMES), chunksize=5) if a and b]
    apart = np.array([abs(a[0] - b[0]) * 1000 for a, b in both])
    clear = np.array([a[1] - b[1] for a, b in both])
    loud = np.array([a[2] - b[2] for a, b in both])
    print(f"Said {TIMES} times, and both noticed it {len(both)}: within {np.percentile(apart, 95):.0f} ms of each other 95% of the time, {apart.max():.0f} at most")
    print(f"The nearer picked: by clearness {(clear > 0).mean() * 100:.1f}%, by loudness {(loud > 0).mean() * 100:.1f}%")
    for level in (1, 2, 3):
        print(f"Calling it level within {level} dB: {(np.abs(clear) <= level).mean() * 100:.0f}% are, and {(clear < -level).mean() * 100:.1f}% are still wrong")
