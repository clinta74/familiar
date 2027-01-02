# Familiar — Speakers in the home

**Status: parts A (2027-01-01), B and C (2027-01-02) built; B is still to be tried on the Pi in use, and C with two. D and E to come.** How several speakers work as one home: one account they all belong to,
each in its room, looked after together from Settings. The hardware, households and why there's a
speaker at all are in [DEVICES.md](DEVICES.md); the program that runs on the Pi is in
[speaker/](../speaker/README.md).

---

## 1. What it should do

1. **One account for the home.** Every speaker belongs to it: same familiar, same voice, same timers,
   same Home Assistant. Anyone in the household looks after its speakers from their own Settings.
2. **A speaker knows its room.** "Turn on the lights" in the living room does the living room's.
3. **Rooms don't interrupt each other.** The kitchen asks about the oven while the living room is being
   told a story.
4. **One answer.** When two speakers hear the same request, the nearer one takes it and the other says
   nothing.
5. **No trips to the Pi.** Name, room, wake words, volume, microphone and updates are all from Settings.

## 2. The parts

```
 Household
 ├─ people ............ an account each, as now
 └─ the home's account  set up by an administrator in Settings > Household
     ├─ familiar, voice, Home Assistant, timers, lists
     ├─ wake words .... the built-in ones, and any uploaded
     └─ speakers
         ├─ Living Room   room, settings, its own conversation
         └─ Kitchen       room, settings, its own conversation
```

**The home's account** is an ordinary login that has been given the job. An administrator who's in the
household sets it up from their own account, in a browser: Settings > Household > **Set up the speakers'
account**, which is what the page calls it. That makes the account, puts it in the household and, if they say
so, lets it use their Home Assistant connection (a copy: if the address or token changes, change it there too).
The page shows what it signs in as beside what the household calls it, as the two can be nothing alike. Nobody has its
password, and adding speakers doesn't need it; to sign in as it, an administrator gives it one in Users.
They can choose someone who's in the household already instead.

It lets everyone in the household change that account's speakers, and no more than that: not read its
conversations, or change its familiar or Home Assistant. An account with no household can have speakers
too; then only it looks after them.

**A speaker** is a signed-in device (`AccessToken`) with a row of its own:

| | |
|---|---|
| Name and room | The room is one of Home Assistant's areas, or typed in if there's no Home Assistant |
| What it's set to | Wake words, volume, tones, follow-up questions, which microphone and loudspeaker; later, quiet hours |
| What it says of itself | Version, the microphones and loudspeakers it has, the wake words it's listening for, when it last woke, what's wrong if anything is |

What's set is the server's, and the Pi's settings file is a copy, so a speaker works while it can't reach
the server, and picks up changes when it can. Each change has a number, and the speaker says which one it
has got to: Settings can show "waiting for the speaker" rather than pretend.

**Its token can do less than a phone's.** It sits in a room, on a card anyone can take out. It can hold a
conversation and look after its own row. Anything else - the account, the household, memories, connections -
answers 403.

## 3. Adding one

1. Settings > Speakers > **Add a speaker** > **Get a code**. It's good for ten minutes and for one use.
2. On the Pi, `familiar-speaker setup` asks for two things: Familiar's address and the code. It gives the
   code to the server, which answers with a sign-in of the Pi's own, and the code is gone. That's the kind
   of sign-in a username and password would get it, held to less (section 2), and no password is typed on
   the Pi.
3. It turns up in Settings as "New speaker", to be given a name and a room.

**Moving one, and telling which is which.** Settings > Speakers, on the website and in the phone app, has "Move" for
when one's carried to another room, and "Identify", which has that one chime. The app's page does those, names
and adding; wake words, volume and sound devices are on the website.

A speaker has no screen, so `setup` is run over SSH, as installing it is. There's no list of speakers waiting to be let in: the site
is on the internet, and a stranger's could be in it.

Eight characters with no look-alikes (40 bits), stored as a hash, and tried no faster than signing in is.

**The one already in use** signed in with a password before any of this. The first time its new version
connects, it's given a row from what it knows of itself (its name; no room yet), and turns up in Settings.

## 4. Settings reaching the speaker

- A change is saved, then `speaker.changed` goes out on the stream with the speaker's id, and nothing else.
  The speaker says how it is (`PUT /api/speaker/status`) and is answered with how it should be; it does that, and
  says so the same way. It asks each time it connects as well, so one that was off catches up.
- **Something that doesn't work is undone.** A microphone that won't open, or a wake word that won't load:
  it goes back to what worked, and says so, and Settings shows it. A wrong choice must not need a trip to
  the Pi to put right.
- Only those settings, as values it checks. There's no way to send a speaker a command, a path or a file name.

**Wake words.** Settings lists the built-in ones and any uploaded: a microWakeWord model's `.json` and
`.tflite`. The server checks that they're what they say (a TensorFlow Lite file under 300 KB; the numbers in
the `.json` within reason) and keeps them under a name of its own. A speaker downloads the ones it's set to, checks each
against its SHA-256, and loads it in a program of its own first, so that a bad one can't take the speaker down. A model is read by TensorFlow's own code on the Pi, so only upload ones from somewhere trusted.

Changing the home account's password signs its speakers out, as it does its phones. "Sign in again" in Settings
gives a code that brings one back with its settings.

## 5. A conversation for each speaker

`ConversationHub` has a channel for each **place**: an account's phones and browsers share one, and each
speaker has its own. Each is one stream of events and one turn at a time, and a new message there stops the
reply in progress there.

- `Conversation` has the speaker it's with (null for phones and browsers). "The current conversation" is
  the place's.
- A turn, its reply, its clips, its questions and its interruption stay in their place. Timers going off,
  messages and announcements are said in every place, each when nobody's talking there; changes to the timers
  and the shopping list are told to every place.
- The model answers one at a time, so two rooms at once means the second waits a little. It isn't cut off.
- What's said to speakers is deleted after 7 days, and the pass that picks out facts to remember skips it: guests
  haven't agreed to it. "Remember that the bins go out on Tuesday" still works.
- The prompt is told which room it is and that there's no screen: a sentence or two, no links or lists.
- It calls whoever's there what Settings says it calls them ("Family"), or else the household's name for the account.
  Not the speaker's name: told both, the model used both.

**Seeing what the rooms say.** A speaker can't show what it heard, so the account's own chat on the website does:
each thing said to a speaker and its reply, with the room, and what it did (the same chips as anywhere). It comes as it
happens (the `room` event) and is there when the page is opened later (`GET /api/conversation/messages?rooms=true`).
It's only to be seen: not said aloud there, not part of that conversation, and it interrupts nothing. Waking and
hearing no words is shown too, as that's what a false wake looks like. "New conversation" clears the rooms from view.
To see it, sign in to the website as the speakers' account.

## 6. "The lights" means this room's

The home tool hands plain commands to Home Assistant's Assist. Home Assistant knows a room only for its own
voice devices, so Familiar puts the room in the words (`HomeRooms`):

| Said in the living room | Sent |
|---|---|
| "Turn on the lights" | turn on the lights **in the Living Room** |
| "Set the fan to speed 3" | the living room's fan, if it has one |
| "Turn off the kitchen light" | as said: a room is named |
| "Turn on the bedside lamp" | as said: that's a device's name, wherever it is |
| "Turn off all the lights", "…everywhere" | as said: the whole house |
| "Turn on the fan", and there isn't one here, or there are two | nothing yet: it says so, and asks which |
| "Turn on the overhead lights", and the kitchen has some too | this room's |
| "Turn on the lights in the garage", and there's no garage in the list | as said: it isn't here |

It's done in code, from the words and the device list, not left to the model. The model is told the room as well,
for "is it warm in here?". Set from a phone or browser, nothing changes: those aren't in a room.

## 7. Which speaker answers

Two speakers in earshot both hear "Hey Familiar".

**What can be told from what.** Sound takes 3 ms a metre, so the far speaker hears it some 30 ms later at
most. Noticing the wake word takes steps of 30 ms and the network varies by more, so *when* can't say which is
nearer. It says whether they heard the **same** request. *How loud* says which is nearer, but not as the
microphone gives it: a sensitive one across the room can be louder than a dull one close by. So each
speaker measures the wake word against its own room's quiet:

> **clearness** = level while the wake word was said − the room's level over the last ten seconds, in dB

It's measured on the sharper part of the sound, each sample against the two beside it: a voice's reaches you
straight, while its echo and a fan's hum, which fill a room evenly, are duller. In made-up rooms with the real wake
words, one speaker 1.5 to 3 times as far as the other, that picked the nearer 97% of the time. The whole of the sound
picked it 92%, and loudness about 70%. ([speaker/training/near.py](../speaker/training/near.py) measures it.)

How *sure* each was of the wake word says nothing: it's noticed the moment it passes the cutoff, so it's always just over it.

**How it goes** (`WhichSpeaker`):

1. Each speaker that wakes asks the server at once whether to answer: how clear, and how long ago (so their clocks
   needn't agree). It keeps what's said meanwhile, so nothing is lost, and makes no sound yet.
2. The server holds the first until every speaker that's connected has asked, or 250 ms. Others from the same home, heard
   within 700 ms of it, are the same request. One that asks later is told it's answered.
3. The clearest wins. Within 1 dB, it's whichever was last spoken to, if that's one of them.
4. The winner gives its tone and carries on. The others go back to sleep without a sound, and a reply or story they
   were in the middle of isn't stopped.

**Not waiting for nothing.** The server tells each speaker whether there are others, as they come and go. One alone doesn't
ask. If the server doesn't answer in 600 ms, the speaker carries on by itself: two answers are better than none.

**A second catch, for one that slips through.** If two speakers of a home send recordings that began within a second of
each other, and more than four words in five are the same, the second to arrive is dropped. Unless both were told to
answer: then it's two people asking much the same.

**Seeing it.** The account's chat on the website says when a speaker left something to another, and how clear it was to
each. The log has every one with its numbers.

**What it can't tell:** two people in different rooms saying the wake word within the same second. One would
be ignored, and have to say it again. If that turns out to matter, speakers that can't hear each other can
be put in separate groups.

**Needs measuring.** Two whole speaker programs in a made-up room did this right, and were told in under 100 ms. Real rooms
have doors, and furniture, and two speakers that aren't the same: the 250 ms, 700 ms and 1 dB may change.

## 8. Timers and announcements

- **A timer rings where it was set.** "Cancel the timer" means this room's if there is one; "what timers are there?" says
  every room's.
- **Reminders, messages and hooks** are said on every speaker of the home, since nobody knows where they
  are. Later: "tell the kitchen dinner's ready".
- **Quiet hours** for each speaker: timers set there still ring, nothing else is said.

## 9. Updates and finding out what's wrong

- **Update** in Settings. The server carries the speaker's program that goes with it. The speaker downloads it from
  there over HTTPS, checks its SHA-256, and installs it beside the old one. If the new one hasn't connected
  within two minutes it goes back, and says so.
- It means whoever controls the server can change what runs on the Pis. They could already hear the
  recordings, so it's no new trust, but it's why a speaker takes updates only from the address it was set
  up with, and only over HTTPS.
- **What happened lately:** the last 200 lines of its log, on request, and how often each wake word has
  woken it with nothing said after: a count of false wake-ups.

## 10. The order

Each is used on the Pi before the next.

| | What | Done when |
|---|---|---|
| **A** | The home's account; the Speakers page; rooms; settings that reach the Pi; uploading wake words; adding by code | The Pi in use is renamed, given a room and a wake word from a browser, and a wrong microphone puts itself right |
| **B** | A conversation for each speaker; "the lights" means this room's | Two speakers talk at once without cutting each other off |
| **C** | Which speaker answers | Two in earshot give one answer, from the nearer, 19 times in 20 |
| **D** | Timers where they were set, quiet hours, announcements by room | A timer set in the kitchen rings in the kitchen |
| **E** | Updates and troubleshooting from Settings | A new version goes on without SSH, and a broken one takes itself off |

C can be built and tested with one Pi and pretend speakers, but its numbers need two real ones.

## 11. Decided, unless changed

- One home account per household. A second, for a child's room with a different character, can come later.
- Everyone in the household can look after the speakers; an administrator who's in it decides which account is the home's.
- The nearest speaker answers, not all of them, and not the one in the room that was named.
- Unlocking and the like stay refused from a speaker.
