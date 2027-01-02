"""The trainer, without what it kept of each check: `steady.py <what microwakeword.model_train_eval takes>`.

Every thousand steps it checks itself against hours of talk, and handed TensorFlow the lot as one array,
which was still held at the next check. At the fifth, 16 GB ran out. This gives it a piece at a time.
"""

import ctypes
import gc
import resource
import runpy

import numpy
import tensorflow as tf

PIECE = 8192
whole = tf.keras.Model.evaluate


def in_pieces(self, x=None, y=None, **how):
    if not isinstance(x, numpy.ndarray) or len(x) <= PIECE:
        return whole(self, x, y, **how)
    reset = self.reset_metrics
    reset()
    self.reset_metrics = lambda: None  # They add up over the pieces.
    try:
        for start in range(0, len(x), PIECE):
            result = whole(self, x[start:start + PIECE], y[start:start + PIECE], **how)
    finally:
        self.reset_metrics = reset
    gc.collect()
    ctypes.CDLL("libc.so.6").malloc_trim(0)
    now = next(line for line in open("/proc/self/status") if line.startswith("VmRSS")).split()[1]
    print(f"\nchecked {len(x)}: {int(now) >> 20} GB held, {resource.getrusage(resource.RUSAGE_SELF).ru_maxrss >> 20} at most", flush=True)
    return result


tf.keras.Model.evaluate = in_pieces
runpy.run_module("microwakeword.model_train_eval", run_name="__main__", alter_sys=True)
