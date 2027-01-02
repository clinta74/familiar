"""
Step 2: the clips as the model hears them - in a room, over noise, loud and quiet - turned into the
spectrograms it learns from. `features.py <folder in /w/clips>...`, which come out in /w/features.
"""

import subprocess
import sys
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path

W = Path("/w")
MUSIC = W / "music"
# Side by side, each taking the clips whose number ends in its digit.
SHARDS = 10


def build(job: tuple[str, int]) -> str:
    from microwakeword.audio.augmentation import Augmentation
    from microwakeword.audio.clips import Clips
    from microwakeword.audio.spectrograms import SpectrogramGeneration
    from mmap_ninja.ragged import RaggedMmap

    name, shard = job
    clips = Clips(input_directory=str(W / "clips" / name), file_pattern=f"*{shard}.wav", random_split_seed=10,
                  split_count=0.05)
    augmenter = Augmentation(
        augmentation_duration_s=3.2,
        augmentation_probabilities={
            "SevenBandParametricEQ": 0.2, "TanhDistortion": 0.1, "PitchShift": 0.2, "BandStopFilter": 0.1,
            "AddColorNoise": 0.25, "AddBackgroundNoise": 0.6, "Gain": 1.0, "RIR": 0.6,
        },
        impulse_paths=[str(W / "rirs")], background_paths=[str(MUSIC)],
        background_min_snr_db=-3, background_max_snr_db=15, min_jitter_s=0.195, max_jitter_s=0.205)
    for split, of, repeat, slide in (("training", "train", 2, 10), ("validation", "validation", 1, 10),
                                     ("testing", "test", 1, 1)):
        folder = W / "features" / name / split / f"{shard}_mmap"
        folder.parent.mkdir(parents=True, exist_ok=True)
        spectrograms = SpectrogramGeneration(clips=clips, augmenter=augmenter, slide_frames=slide, step_ms=10)
        RaggedMmap.from_generator(out_dir=str(folder), batch_size=100, verbose=False,
                                  sample_generator=spectrograms.spectrogram_generator(split=of, repeat=repeat))
    return f"{name} {shard} done"


def as_wav(mp3: Path) -> None:
    subprocess.run(["ffmpeg", "-loglevel", "error", "-y", "-i", mp3, "-ac", "1", "-ar", "16000",
                    MUSIC / f"{mp3.stem}.wav"], check=False)


if __name__ == "__main__":
    with ProcessPoolExecutor(SHARDS) as pool:
        if not MUSIC.exists():
            # Reading an mp3 afresh for every clip would take longer than everything else together.
            MUSIC.mkdir()
            list(pool.map(as_wav, (W / "fma").rglob("*.mp3")))
        for done in pool.map(build, [(name, shard) for name in sys.argv[1:] for shard in range(SHARDS)]):
            print(done, flush=True)
