# Familiar — Room devices plan

**Status: started (2026-12-28).** Talking to the familiar from a speaker in a room, hands-free, with
no phone. Backlog item 46. The first version of the speaker program is in [speaker/](../speaker/README.md),
and answers from a Pi 2B with a USB headset. The server is in [PLAN.md](PLAN.md), the phone apps in [MOBILE.md](MOBILE.md).

---

## 1. What we're building

1. **A Raspberry Pi with our own small program**, talking to the server directly, as the phone app
   does. To the server, a speaker is a phone with no screen.
2. **A household** that people join from their own accounts, and that speakers belong to: its own
   familiar, a family calendar, shared reminders and lists, and messages between its people.
3. **Home Assistant keeps doing the house.** The `home` tool goes on handing commands to Assist
   (item 29), later knowing which room was speaking.

The first idea was a Voice PE and a bridge container speaking its protocol. It was on back order, and a
Pi fits Familiar better: no bridge, our own wake word when we want it, and room for a screen.

## 2. Hardware

**The Pi.** A Zero 2 W is small enough to go inside a speaker's case. The Pi 2B to hand does for
testing. The first Zero is too slow, and a Pico can't run this.

**The microphone matters most:** what it can't hear, nothing later can fix.

| | Good for | |
|---|---|---|
| **reSpeaker XVF3800** | A room | Four microphones, with echo cancellation and noise reduction on the board. Needs a small speaker plugged into it. Sold with a chip of its own (XIAO), it could also work with no Pi, through ESPHome |
| **USB speakerphone** | A desk, or starting today | Microphone, speaker and usually echo cancellation in one |
| **PiSugar Whisplay HAT** | A bedside or desk gadget with a face | Two microphones, a 1 W speaker, a button and a 1.69" screen, on top of a Zero 2 W. Its makers describe no echo cancellation or noise reduction, so it may not hear over its own voice or across a room |

The Linux Voice Assistant project reports a problem between the Zero 2 W and another reSpeaker, the
Lite. Try one Zero with the XVF3800 before buying one per room.

**Other ways, set aside:** a Voice PE or other ESPHome speaker with a bridge (still possible, and it
mustn't also be added to Home Assistant, as the two would take it from each other); going through
Home Assistant's Assist, which loses the familiar's voice; firmware of our own for an ESP32, which is
the most work for little gain. An Android tablet running the app is worth doing later for the avatar;
it needs a wake word.

## 3. Compared with Home Assistant's voice control

Home Assistant as of 2026.12, from its docs.

| | Home Assistant Assist | Familiar with room devices |
|---|---|---|
| Lights, heating, blinds, locks | Built in, no AI model needed | Through Assist, with looser wording understood |
| Speed of "lights off" | **Better:** matched to set sentences, no model | A model turn first; the shortcut in phase 4 narrows it |
| "The light" means this room's | Yes | Phase 4 |
| Conversation and follow-ups | Only with an AI agent added (it supports Ollama, so a local one) | Yes, already how it works |
| Remembers things between chats | Not described; history lasts for the chat session | Yes: memories you can see, edit and delete |
| Who's speaking | **"Home Assistant can't tell who is speaking"** | Phase 5, as a hint and never as a key |
| Weather, look-ups, sums, holidays, shopping list | Some, through integrations or an AI agent | Yes, already built |
| Personal calendar, reminders to a phone | Not per person | Yes on phones; from a speaker in phase 5, for people who opt in |
| Messages between people | Broadcasts to rooms | Yes |
| A family calendar | Not compared | Yes |
| Timers | Yes, with a timer list on the dashboard | Yes, and they'll ring where they were set (phase 4) |
| Announcements, by room | Yes | Spoken now; by room in phase 4 |
| A character: name, voice, personality | Choice of voice; a prompt if using an AI agent | Yes, and a face on a tablet or small screen (phase 6) |
| False wake-ups | **Better:** a preview double-checks the wake word with a larger model | On-device check only, at first |
| Languages | **Better:** many | English, as set up now |
| Hardware needed | Modest without AI | The NAS's GPU |
| Setup and upkeep | **Better:** maintained by others, updates itself | Ours |

**In short:** Home Assistant is better at being a voice remote. Familiar is better at being someone
to talk to who can also work the house. If all that's wanted from a room is "lights off", pair that
speaker with Home Assistant and skip this plan. Mixing is fine: some rooms on one, some on the other.

## 4. How it fits together

```
 Raspberry Pi                                        familiar-server
 wake word -> what's said, up to a pause -- POST --> speech-to-text, model, tools
 plays the reply, in order              <-- SSE ---- state, reply, clips
                                        <-- GET ---- Kokoro's sentences
```

It uses the phone app's API as it is: a device token, `/api/conversation/audio`, and the event stream.
The one addition is `greet=false` on the stream, since a speaker being plugged in isn't somebody coming
back. The wake word (microWakeWord, as on the Voice PE) and the end of speech (Silero, as in the app and
on the website) are both worked out on the Pi.

The stream is the whole account's, so the speaker plays only replies to what was said to it, and
announcements.

**Until there are households,** give each speaker an ordinary account of its own.

## 5. Server changes

**A household - built (2026-12-28).** The people who live together, each with an account of their own.
On the website or in the app, under Settings > Household: anyone starts one, and anyone in it asks others to join by
username. They say yes in their own Settings, where the app's Household line says who's asking; nobody is put in one. An account is in one at a time.
Whoever has been in it longest can take someone out.

**An account for the household itself - later, with speakers.** One of a second kind, with no password:
it can't sign in. It has what any account has: a familiar, voice, home place, Home Assistant link,
shopping list, timers and memories. There can be more than one, so a child's room can have look-ups off
and a different character. Until then, a speaker's own account can join the household like a person's,
under the room's name.

**Room devices.** A new table beside `AccessToken`: account, name, room (matched to Home Assistant's
areas), volume, quiet hours, what it may do, last seen. A page in Settings
to add, test ("say hello"), move, mute and remove one, and a one-time code to sign one in, in place of
a password.

**Between its people**, from phones as well as speakers:

- **Messages - built.** "Tell Sam dinner's ready", or "tell everyone": their familiar says "Message from
  Alex: dinner's ready" wherever they have Familiar open, and their phone or browser shows it if not. It
  waits for a reply in progress, is kept through a restart, and is in their conversation afterwards.
  A phone that's been off still shows it, up to two days late. From a speaker it's from the room ("Kitchen")
  until voices are recognised (phase 5).
- **A family calendar - built.** "Put the school play on the family calendar, Friday at six": everyone in the
  household sees it, on their Calendars page and when they ask what's on, and it's in their familiar's
  greeting. Anyone in it can take something off, on that page. It belongs to the household, so it stays when whoever added it leaves.
  Something that's one person's has their name on it ("Alex: Dentist"), so nobody is told it's theirs.
  Only events they ask to go there do; people's own calendars stay theirs. It's Familiar's own, so it
  isn't in Google or a phone's calendar.
- **Reminders - built.** "Remind Sam to take the bins out at eight" or "remind everyone…": each person gets
  their own, on their list and their phone, marked with who it's from. They can cancel theirs, and whoever set it can
  cancel it for everyone. It notifies; only the person themself can set an alarm that rings on their phone.
- **One shopping list - built.** What anyone in the household adds is on it, and it changes live for
  everyone. "Just for me" keeps something off it, like a present. What someone had on their own list before
  stays theirs alone, marked "only you", until they share that item or add it again.

What someone else wrote is outside text to the familiar it's delivered to, like a look-up's: said word
for word, and never an instruction. For the next two replies, remembering, the shopping list and the like
ask first. Answering ("tell Sam I'm coming") doesn't, since a message only goes to people in the
household. Nothing in a message is remembered as a fact about the person it was sent to.

**A conversation per device: the biggest change.** Today an account has one conversation and one
turn at a time, and a new message interrupts the reply in progress. With two speakers on one
account, the kitchen would cut off the living room and be answered about its question. Conversations,
turns and events need to belong to an account *and* a device; timers, lists and memories stay with
the account. Phones and browsers keep sharing one conversation, as now.

**The prompt.** The room, and that there's no screen: short answers, no links, no "tap here".

**What a speaker may do.** Anyone in the room can talk to it: a guest, a child, the television.

| | From a speaker |
|---|---|
| Lights, heating, media, timers, lists, look-ups | Yes |
| Unlocking, opening the garage, disarming | **Refused by default.** Asking first is no protection when anyone can say "yes" |
| Texts, calls, contacts, directions | Never: they need someone's phone |
| Someone's own calendar and memories | Only once they're recognised and have opted in (phase 5) |

**What it keeps.** Recordings are never stored, as now. Room conversations are deleted after 7 days.
The background pass that picks facts out of conversations is **off** for households, since guests
haven't agreed to be remembered; "remember that the bins go out on Tuesday" still works.

## 6. What could go wrong

- **Hearing from across a room.** Speech-to-text runs a small model picked for a phone held close.
  A larger one may be needed, and the NAS's card has about 1 GB free. This is the risk most likely
  to change the plan, so phase 0 measures it.
- **Speed.** On the dev box a spoken turn takes 1.3-1.5 s to the first words; the NAS is slower.
  Every switch between the home's familiar and a person's also makes the model re-read its prompt.
- **Two rooms at once.** The model answers one at a time, so the second waits.
- **Hearing itself.** The speaker listens for its wake word while it talks, which needs a microphone
  that cancels echo. The XVF3800's guide doesn't say how well it does for its own speaker output.
- **A Pi per room to keep up to date.** For now that's copying the program over again.
- **When Familiar is down, so is voice in those rooms.** Switches and the Home Assistant app still
  work.

## 7. Phases

| Phase | What | Done when |
|---|---|---|
| **0. Prove it** - under way | The speaker program, on the Pi 2B (`pi-familiar`): first with a USB headset, then a room microphone | It answers in the familiar's voice, and there are numbers for: time to first words, words heard right at 1, 3 and 5 m, false wake-ups in a day, the GPU memory a better speech-to-text model needs |
| **1. Households** - built | Joining one; messages, the family calendar, shared reminders and list | Used between two phones. Needs no speaker, so it can go before phase 0 is finished |
| **2. Speakers on the server** | Room devices, a conversation per device, the limits in §5, the Settings page | Two speakers hold two conversations at once, and phones work as before |
| **3. One box** | A Zero 2 W, microphone and speaker in one case | The kitchen speaker is in daily use for a week |
| **4. Behaving like part of the house** | "The light" means this room's; timers ring where they were set; announcements to a room or everywhere; quiet hours; plain commands tried on Assist before the model | "Lights off" feels as quick as Home Assistant's |
| **5. Who's speaking** | People record a few sentences; a small model on the CPU matches the voice; those who opt in get their own calendar, reminders and name on messages | It's right on real household voices, and says "I'm not sure who this is" rather than guess |
| **6. Extras, as wanted** | A wake word from the familiar's name; the reSpeaker's light ring; the avatar on a screen; double-checking the wake word | - |

**Tried so far (2026-12-28), from a PC with recorded speech against the dev server:** nothing sent without
the wake word; a question answered in the familiar's voice; a ten-second timer set, chimed and announced;
a story talked over, cut off, and stored as only what was heard. The wake word and end of speech were
stand-ins there.

**On the Pi 2B, with a USB headset, against the NAS (2026-12-28):** the real wake word heard, a question
answered, a timer set. No timings or distances measured yet. Nginx Proxy Manager held the stream back
until the site's nginx passed on the server's request not to (v0.3.34).

**A wake word from the familiar's name:** the server already sends the name when a speaker connects. A
detector that takes any phrase as text ("Hey" and the name) would follow a rename without training.
Tried (2026-12-28 to 2027-01-01) with sherpa-onnx's keyword spotter and its 3M zh-en model, which
takes the name as sounds:

- *On a PC, with generated voices* (30 names, 26 voices each; real people will differ): heard about 86%
  of the time close up and 62% across an echoing room with talk in it, at threshold 0.15 and score 1.5.
  No false wake-ups in 1.6 hours of generated household talk. How a name is said matters more than its
  length, but names of two or three sounds have everyday words like them ("pipe" for Pip): four sounds
  is the least to recommend, as a warning rather than a rule. Kokoro's own pronunciation of a name does
  for ones not in the dictionary.
- *On the Pi 2B, too slow:* one core takes 105% of real time, two threads 84% with over three cores busy,
  more are worse. "Hey Jarvis" (microWakeWord) takes 7% of one core there, and Silero 26%.

So the Pi 2B stays on "Hey Jarvis". Next, either the same test on a Zero 2 W, or a microWakeWord model
trained for the name, which the Pi 2B could run but which has to be made again for each name.

**On recognising voices:** good models are small enough for the CPU, but a command is only a second
or two long and published accuracy is for longer speech. So it picks whose calendar to read, and
never unlocks anything.

## 8. Defaults, unless decided otherwise

- One household for the whole house, with a speaker per room.
- Unlocking refused from speakers, and nothing remembered unless asked.

---

Sources, read 2026-12-28: Home Assistant's [Voice PE](https://www.home-assistant.io/voice-pe/),
[voice control](https://www.home-assistant.io/voice_control/),
[2026.12 release](https://www.home-assistant.io/blog/2026/12/02/release-202612/),
[Ollama](https://www.home-assistant.io/integrations/ollama/) and
[satellites](https://www.home-assistant.io/integrations/assist_satellite/) pages; ESPHome's `api.proto`
and `voice_assistant` source;
PiSugar's [Whisplay](https://docs.pisugar.com/docs/product-wiki/whisplay/intro) and Seeed's
[XVF3800](https://wiki.seeedstudio.com/respeaker_xvf3800_introduction/) guides; and a community
[comparison of speakers](https://community.home-assistant.io/t/voice-satellite-comparison-ha-voice-pe-vs-futureproofhomes-satellite1-vs-seeed-respeaker-xvf3800/1026509).
