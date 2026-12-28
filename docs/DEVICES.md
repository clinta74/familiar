# Familiar — Room devices plan

**Status: proposed (2026-12-28), nothing built.** Talking to the familiar from a speaker in a room,
hands-free, with no phone: hardware like Home Assistant's
[Voice Preview Edition](https://www.home-assistant.io/voice-pe/) ("Voice PE"), with Familiar's
model, voice and tools behind it. Backlog item 46. The server is in [PLAN.md](PLAN.md), the phone
apps in [MOBILE.md](MOBILE.md).

---

## 1. The recommendation

1. **Hardware: buy one Voice PE** and leave its own firmware on it. It does the hard parts itself:
   wake word, echo cancellation, a mute switch that cuts the microphones' power, a light ring.
2. **Connect it straight to Familiar, not through Home Assistant's Assist.** A small new container,
   the **bridge**, speaks the device's protocol (ESPHome's native API) on one side and the API the
   phone app already uses on the other. To the server, a speaker is a phone with no screen.
3. **A "home" account** for the house: its own familiar, no password, managed by people who have
   accounts. Speakers belong to it, and each is in a room.
4. **Home Assistant keeps doing the house.** The `home` tool goes on handing commands to Assist
   (item 29), now knowing which room was speaking.

## 2. Three ways to connect a speaker

| | A. Through Home Assistant | B. A bridge (recommended) | C. Our own firmware |
|---|---|---|---|
| How | The speaker pairs with HA; Familiar is plugged in as its conversation agent | The bridge connects to the speaker; HA isn't in the voice path | ESPHome build that calls Familiar directly |
| We write | A Python integration inside HA, and an endpoint for it | The bridge container | Firmware, and its updates |
| Hearing and voice | HA's, so the familiar's Kokoro voice needs wiring into HA as well | Familiar's own, already running | Familiar's own |
| Knows the room | Yes, HA passes the satellite | Yes, we store it | Yes |
| Depends on | HA being up, and its integration API | ESPHome's protocol | Everything |
| Wake words | HA's three | The same three | Any we train |

**Why B.** The server needs little that's new: the bridge posts recordings to
`/api/conversation/audio` and plays the clips announced on the event stream, as the app does. The
familiar keeps its voice, its follow-up questions and its asking first. A is still worth doing later
if Familiar should also answer from HA's own app. C only pays off for our own wake word (§7).

**The catch with B:** a speaker talks to one assistant at a time, and in the current firmware source
the newest to connect wins. So a speaker used with Familiar must **not** also be added to Home
Assistant, or the two will take it from each other.

**Other hardware.** Anything running ESPHome's voice assistant should work through the same bridge,
as should a Raspberry Pi running
[Linux Voice Assistant](https://github.com/OHF-Voice/linux-voice-assistant), which speaks the same
protocol. Satellite1 has a bigger speaker, but reviews put it behind the Voice PE at hearing its
wake word, and it was on back order in December 2026.

## 3. Compared with Home Assistant's voice control

Home Assistant as of 2026.12, from its docs.

| | Home Assistant Assist | Familiar with room devices |
|---|---|---|
| Lights, heating, blinds, locks | Built in, no AI model needed | Through Assist, with looser wording understood |
| Speed of "lights off" | **Better:** matched to set sentences, no model | A model turn first; the shortcut in phase 3 narrows it |
| "The light" means this room's | Yes | Phase 3 |
| Conversation and follow-ups | Only with an AI agent added (it supports Ollama, so a local one) | Yes, already how it works |
| Remembers things between chats | Not described; history lasts for the chat session | Yes: memories you can see, edit and delete |
| Who's speaking | **"Home Assistant can't tell who is speaking"** | Phase 4, as a hint and never as a key |
| Weather, look-ups, sums, holidays, shopping list | Some, through integrations or an AI agent | Yes, already built |
| Personal calendar, reminders to a phone | Not per person | Phase 4, for people who opt in |
| Timers | Yes, with a timer list on the dashboard | Yes, and they'll ring where they were set (phase 3) |
| Announcements, by room | Yes | Phase 3 |
| A character: name, voice, personality | Choice of voice; a prompt if using an AI agent | Yes, and a face on a tablet (phase 5) |
| False wake-ups | **Better:** a preview double-checks the wake word with a larger model | On-device check only, at first |
| Languages | **Better:** many | English, as set up now |
| Hardware needed | Modest without AI | The NAS's GPU |
| Setup and upkeep | **Better:** maintained by others, updates itself | Ours |

**In short:** Home Assistant is better at being a voice remote. Familiar is better at being someone
to talk to who can also work the house. If all that's wanted from a room is "lights off", pair that
speaker with Home Assistant and skip this plan. Mixing is fine: some rooms on one, some on the other.

## 4. How it fits together

```
 Voice PE (kitchen)            familiar-bridge (new)              familiar-server
 wake word, mics  -- audio --> end of speech, WAV  -- POST -----> speech-to-text, model, tools
 lights, speaker  <- events -- listening/thinking  <- SSE ------- state, reply, clips
                  <- FLAC ---- joins the clips     <- GET ------- Kokoro's sentences
```

**The bridge** is Python, for one reason: ESPHome maintains the protocol's client library
([aioesphomeapi](https://github.com/esphome/aioesphomeapi)) in Python, and the firmware keeps moving.
Like speech-to-text and speech, it's a sidecar; decisions stay in the .NET server. It:

- keeps a connection to each speaker, and sets its encryption key when it's first paired;
- decides when the user has stopped talking (Silero, which the website already uses), on the CPU;
- turns the server's states into the ring's listening, thinking and replying lights;
- serves the reply as one stream, so the first sentence plays while the rest is being written;
- when two speakers hear the same wake word, lets one answer.

**Network.** The bridge calls the speakers, so it needs their addresses (typed in: discovery doesn't
cross Docker's network). The speakers fetch audio from the bridge over plain HTTP, so it publishes
one port on the LAN that serves only short-lived clips at unguessable addresses. Nothing is opened
to the internet.

## 5. Server changes

**A home account.** `Account` gains a kind, person or home. A home account has no password and can't
sign in; the people who manage it are listed, and its creator is the first. It has what any account
has: a familiar, voice, home place, Home Assistant link, shopping list, timers and memories. There
can be more than one, so a child's room can have look-ups off and a different character.

**Room devices.** A new table beside `AccessToken`: account, name, room (matched to Home Assistant's
areas), address, encrypted key, volume, quiet hours, what it may do, last seen. A page in Settings
to add, test ("say hello"), move, mute and remove one. The bridge pairs with a one-time code from an
admin and only ever acts as these devices.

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
| Someone's own calendar and memories | Only once they're recognised and have opted in (phase 4) |

**What it keeps.** Recordings are never stored, as now. Room conversations are deleted after 7 days.
The background pass that picks facts out of conversations is **off** for home accounts, since guests
haven't agreed to be remembered; "remember that the bins go out on Tuesday" still works.

## 6. What could go wrong

- **Hearing from across a room.** Speech-to-text runs a small model picked for a phone held close.
  A larger one may be needed, and the NAS's card has about 1 GB free. This is the risk most likely
  to change the plan, so phase 0 measures it.
- **Speed.** On the dev box a spoken turn takes 1.3-1.5 s to the first words; the NAS is slower.
  Every switch between the home's familiar and a person's also makes the model re-read its prompt.
- **Two rooms at once.** The model answers one at a time, so the second waits.
- **No example to copy.** Nobody was found driving a Voice PE from something other than Home
  Assistant. The protocol allows it and Linux Voice Assistant shows the other end, but it's unproven
  until phase 0.
- **Wi-Fi setup and firmware updates** normally go through Home Assistant. Phase 0 has to find how
  each is done without it.
- **When Familiar is down, so is voice in those rooms.** Switches and the Home Assistant app still
  work.

## 7. Phases

Each ends in something usable, and the order can stop anywhere after 2.

| Phase | What | Done when |
|---|---|---|
| **0. Prove it** | One Voice PE and a throwaway bridge script against the dev server | It answers in the familiar's voice, and there are numbers for: time to first words, words heard right at 1, 3 and 5 m, the GPU memory a better speech-to-text model needs |
| **1. Homes and devices** | Home accounts, room devices, a conversation per device, the limits in §5, the Settings page | Two pretend speakers hold two conversations at once in the tests, and phones work as before |
| **2. The bridge** | The real container: pairing, encryption, reconnecting, lights, streamed replies; in the NAS's YAML | The kitchen speaker is in daily use for a week |
| **3. Behaving like part of the house** | "The light" means this room's; timers ring where they were set; announcements to a room or everywhere; quiet hours; follow-ups without the wake word; plain commands tried on Assist before the model | "Lights off" feels as quick as Home Assistant's |
| **4. Who's speaking** | People record a few sentences; a small model on the CPU matches the voice; those who opt in get their own calendar and reminders | It's right on real household voices, and says "I'm not sure who this is" rather than guess |
| **5. Extras, as wanted** | Our own wake word ("Hey Pip"; needs training, and our own firmware build or a Pi); a tablet on the wall with the avatar; double-checking the wake word | - |

**On recognising voices:** good models are small enough for the CPU, but a command is only a second
or two long and published accuracy is for longer speech. So it picks whose calendar to read, and
never unlocks anything.

## 8. Decisions needed

1. **The bridge (B), rather than through Home Assistant (A)?** Recommended: B.
2. **Buy one Voice PE ($69 list) for phase 0?** Recommended: one, not one per room, until §6's first
   risk is settled.
3. **One home account for the whole house, with a speaker per room?** Recommended, and add another
   only for a room that needs different limits.
4. **Unlocking refused from speakers, and nothing remembered unless asked?** Recommended as the
   defaults; each could be switched on per home.

---

Sources, read 2026-12-28: Home Assistant's [Voice PE](https://www.home-assistant.io/voice-pe/),
[voice control](https://www.home-assistant.io/voice_control/),
[2026.12 release](https://www.home-assistant.io/blog/2026/12/02/release-202612/),
[Ollama](https://www.home-assistant.io/integrations/ollama/) and
[satellites](https://www.home-assistant.io/integrations/assist_satellite/) pages; ESPHome's `api.proto`
and `voice_assistant` source and the Voice PE's firmware configuration, all from their development
branches, so phase 0 checks them against what the speaker ships with; and a community
[comparison of speakers](https://community.home-assistant.io/t/voice-satellite-comparison-ha-voice-pe-vs-futureproofhomes-satellite1-vs-seeed-respeaker-xvf3800/1026509).
