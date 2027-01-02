#!/bin/bash
# Step 1: clips.sh <wake word>: the phrase, and things that sound like it, said by hundreds of mixed
# voices. They come out in /w/clips/<wake word> and /w/clips/near_<wake word>.
set -e

say() { # folder, clips, speeds, phrases...
  out=/w/clips/$1; n=$2; speeds=$3; shift 3
  [ -f "$out.done" ] && return
  printf '%s\n' "$@" > "$out.txt"
  OMP_NUM_THREADS=7 python -m piper_sample_generator "$out.txt" --model /w/dl/en_US-libritts_r-medium.pt \
    --max-samples "$n" --batch-size 50 --max-speakers 700 --slerp-weights 0.5 0.75 1.0 \
    --length-scales $speeds --output-dir "$out" > "$out.log" 2>&1
  touch "$out.done"
}

mkdir -p /w/clips
cp -n /opt/piper-sample-generator/models/en_US-libritts_r-medium.pt.json /w/dl/

# The phrase as people say it: flat, called out, and straight into a question. The near misses matter as
# much: half of each phrase is an everyday word, and only the two together count.
case $1 in
hey_familiar)
  say hey_familiar 16000 "0.7 0.85 1.0 1.15 1.3" "Hey Familiar." "Hey Familiar!" "Hey, Familiar." "Hey Familiar?" \
    "Hey Familiar, what" &
  say near_hey_familiar 16000 "0.8 1.0 1.2" "familiar." "that looks familiar." "she's familiar with it." \
    "it sounds familiar." "a familiar face." "are you familiar with that?" "hey family." "hey Emilia." "hey Amelia." \
    "hey Camilla." "hey Pamela." "hey for a minute." "hey, from earlier." "hey, for real." "hey there." "hey Jamila." \
    "hey familia." "say family." "they're familiar." "hey, females." "unfamiliar." "similar." "okay, familiar." \
    "hey, for me?" "hey, family dinner." "the familiar one." "hey, what's for dinner?" "hey mister." "hey, finally." \
    "hey, if I'm here." &
  ;;
okay_computer)
  say okay_computer 16000 "0.7 0.85 1.0 1.15 1.3" "Okay Computer." "Okay Computer!" "Okay, Computer." "O.K. Computer?" \
    "Okay Computer, what" &
  say near_okay_computer 16000 "0.8 1.0 1.2" "okay." "okay, let's go." "okay, go ahead." "okay, I'm heading in." \
    "okay, come here." "okay, come on then." "okay, coming." "okay, can you do it?" "okay, compare them." "computer." \
    "my computer." "on the computer." "the computer's broken." "a new computer." "okay, commuter." "okay, Peter." \
    "okay, compete." "okay, complete it." "okay, confused." "they compute it." "okay, cool." "okay, could you?" \
    "okay, cucumber." "the cake computer." "okay, thank you." "okay, got it." "hey computer." "okay, what's for dinner?" \
    "okay, come and help her." "okay, can you put her down?" &
  ;;
*) echo "There are no phrases here for $1."; exit 1 ;;
esac
wait
for d in "$1" "near_$1"; do echo "$d: $(find "/w/clips/$d" -name '*.wav' | wc -l) clips"; done
