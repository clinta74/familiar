"""
Run once, when the image is made. The clips are read a little at a time from all over files of several
gigabytes, and Linux reads megabytes ahead each time in case it's wanted: 4.5 MB for a 16 KB clip, which
also pushes everything useful out of memory. This tells it not to.
"""

from pathlib import Path

import mmap_ninja.numpy as library

path = Path(library.__file__)
text = path.read_text()
before = '    memmap = np.memmap(str(out_dir / "data.ninja"), mode=mode, **kwargs)\n'
if text.count(before) != 1:
    raise SystemExit("mmap_ninja has changed: see what opens its files now.")
path.write_text(text.replace(before, before + "    memmap._mmap.madvise(__import__('mmap').MADV_RANDOM)\n"))
