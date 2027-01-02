# What trains a microWakeWord model: its own TensorFlow, and Piper's generator to say the phrase.
# Both are early releases that change, so each is held at the commit this was tried with.
FROM python:3.11-slim

RUN apt-get update && apt-get install -y --no-install-recommends git ffmpeg libsndfile1 build-essential \
  && rm -rf /var/lib/apt/lists/*

WORKDIR /opt
RUN git clone -q https://github.com/kahrendt/microWakeWord.git \
  && git -C microWakeWord checkout -q 4665173cd35f1cff9a61e06fc427f124766c488e \
  && git clone -q https://github.com/rhasspy/piper-sample-generator.git \
  && git -C piper-sample-generator checkout -q 2971426a55072f7d22fec416ca7800df8bd23207

# The voice generator's model needs torch.jit.script, which newer ones no longer have. Audiomentations is
# last because the generator asks for an old one, and microWakeWord's sound effects need this.
RUN pip install --no-cache-dir torch==2.6.0 torchaudio==2.6.0 --index-url https://download.pytorch.org/whl/cpu
RUN pip install --no-cache-dir -e ./microWakeWord "datasets<3" librosa soundfile tensorboard pymicro-wakeword \
  && pip install --no-cache-dir ./piper-sample-generator \
  && pip install --no-cache-dir audiomentations==0.42.0

COPY quick_reads.py .
RUN python quick_reads.py

# The generator's package leaves out its own piper_train.
ENV PYTHONPATH=/opt/piper-sample-generator

WORKDIR /w
