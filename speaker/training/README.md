# Training a wake word

Makes a microWakeWord model for a phrase of our own, on a PC with Docker: no graphics card, and no recordings
of anyone. A voice generator says the phrase thousands of ways, they're put in rooms with noise and music, and
a small model learns to tell them from ordinary talk.

**For use at home.** Some of the sounds it learns from are for non-commercial use only (the Free Music Archive
clips, and parts of the speech). So are the models that come out: don't sell or publish them.

It needs about 60 GB of disk, 12 GB of memory for Docker, and an hour or two a phrase on a PC with 16 threads.

## What to download

Into a Docker volume, mounted at `/w`. About 6 GB altogether.

| To | From |
|---|---|
| `/w/dl/en_US-libritts_r-medium.pt` | [Piper's sample generator](https://github.com/rhasspy/piper-sample-generator/releases/tag/v2.0.0), 204 MB: the voices |
| `/w/neg/`, unzipped | `speech.zip`, `no_speech.zip`, `dinner_party.zip` and `dinner_party_eval.zip` from [kahrendt/microwakeword](https://huggingface.co/datasets/kahrendt/microwakeword), 5.7 GB: everything that isn't the phrase |
| `/w/fma/`, unzipped | `fma_xs.zip` from [mchl914/fma_xsmall](https://huggingface.co/datasets/mchl914/fma_xsmall): music |
| `/w/rirs/` | The `.wav` files of [MIT's room echoes](https://huggingface.co/datasets/davidscripka/MIT_environmental_impulse_responses) |

## The steps

In this folder:

```
docker build -t wake-training .
docker run -it --rm -v wake-training:/w -v .:/opt/training wake-training bash
```

Then in there, one after another (two at once runs out of memory):

```
bash /opt/training/clips.sh hey_familiar
python /opt/training/features.py hey_familiar near_hey_familiar
bash /opt/training/train.sh hey_familiar near_hey_familiar
```

For another phrase, add it to `clips.sh`: the ways it's said, and things that sound like it. Those matter as
much. Without "okay, go ahead" among them, "Okay Computer" learns to wake on any "okay".

The last step ends in a table of how often it misses the phrase, and how often it wakes by mistake in an hour,
at each cutoff. The model is `/w/trained/<name>/tflite_stream_state_internal_quant/stream_state_internal_quant.tflite`.

The checkpoint that's best isn't always from the longest training: of two runs of "Hey Familiar", the shorter woke for as many
voices, with fewer false wakes. Try them on talk it hasn't heard before choosing.

## Which speaker is nearer

`near.py` measures how often the nearer of two speakers is the one to answer, with the same voices and echoes:

```
docker run --rm -v wake-training:/w -v .:/opt/training -v ..:/opt/speaker wake-training \
  python /opt/training/near.py /opt/speaker hey_familiar okay_computer
```

## Using it

Write it a `.json`, like those in [familiar_speaker/wake_words](../familiar_speaker/wake_words), with the phrase
and the cutoff chosen from the table. Then upload both in Settings > Speakers, and choose it for a speaker.

## Made here

| | Woke for, of 27 voices | Woke by mistake, in 1.6 hours of talk |
|---|---|---|
| Hey Familiar, which comes with the speaker | 21 | 0 |
| Okay Computer, in [models](models), to upload in Settings > Speakers | 22 | 3 |
| To compare: the Okay Computer that comes with the speaker | 19 | 3 |
| To compare: Hey Jarvis | 23 | 0 |

All at a cutoff of 0.99, and with made-up voices.

## Real voices

`record.py` asks someone to say the phrases, things like them, and a minute of anything: about three minutes each. It
only needs Python. On a PC it opens a page, and the clips go in a `familiar-voices` folder beside the project, so they
aren't put on GitHub with it:

```
python record.py
```

On a speaker, `python3 record.py --pi` uses its own microphone, which is the one that matters most. The speaker stops
listening meanwhile. Each time, say how far away they were and what was on, so the results can be told apart.

Keep some people's clips, or some days', out of the training, or there's nothing fair left to test with.

The first real voice, saying each phrase 17 times to the speaker's own microphone with a furnace blower on: normally,
quickly, slowly, quietly, from across the room, facing away. Then 8 things like them, and 7 hours of other people's talk
(the 1.6 above, and the dinner parties kept out of the training):

| | Cutoff | Woke for, of 17 | For 8 near misses | By mistake, in 7 hours |
|---|---|---|---|---|
| Hey Familiar | 0.99 | 7 | 0 | 0 |
| Hey Familiar, as it comes with the speaker | 0.95 | 11 | 0 | 2 |
| Okay Computer that comes with the speaker | 0.97 | 16 | 1 | 3 |
| Okay Computer, ours | 0.99 | 16 | 2 | 3 |

So Hey Familiar's cutoff is 0.95. It was chosen with these same clips, so expect a little worse of it. It still misses lower
voices and slow ones, its own made-up ones too: at 0.99 it woke for 18 of 100 of those, and for 52 of the same 100 pitched
up by a fifth. It needs training with more of both.

A PC's headset did worse (Hey Familiar 1 of 7 at 0.99, 3 at 0.95): something on the PC cleans the sound up. Trust the speaker's own.

## How far to trust it

The voices it learned from are the generator's, so the table flatters it. Try it with real people before
trusting it.
