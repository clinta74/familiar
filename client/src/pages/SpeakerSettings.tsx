import { useEffect, useId, useRef, useState, type FormEvent } from 'react';
import { speakersApi } from '../api/speakers';
import type { SoundDevice, SpeakerCodeView, SpeakersView, SpeakerView, WakeWordView } from '../protocol/generated';

/** Makes a change and shows how the speakers are after it, or why it couldn't be made. True if it was. */
type Change = (change: () => Promise<SpeakersView>) => Promise<boolean>;

const NAME = 40;
const ROOM = 60;
const MAX_WAKE_WORDS = 4;

/** How often to look again while the page is open: a speaker takes a few seconds to do what it's told. */
const LOOK_AGAIN = 4000;

const timeFormat = new Intl.DateTimeFormat(undefined, { timeStyle: 'short' });
const dateFormat = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' });
const message = (e: unknown, fallback: string) => (e instanceof Error ? e.message : fallback);

/** What there is to say about how a speaker is, in a line. */
function status(speaker: SpeakerView): string {
  if (!speaker.reportedAt) return speaker.online ? 'Connected, but its program needs updating to be set from here' : 'Not connected yet';
  if (!speaker.online) return `Not connected. Last heard from ${dateFormat.format(new Date(speaker.reportedAt))}`;
  return speaker.upToDate ? 'Connected' : 'Connected, and changing its settings…';
}

function PlaceFields({ name, room, rooms, onName, onRoom }: {
  name: string; room: string; rooms: string[]; onName: (value: string) => void; onRoom: (value: string) => void;
}) {
  const list = useId();
  return (
    <>
      <label>
        Name
        <input value={name} onChange={(e) => onName(e.target.value)} maxLength={NAME} required placeholder="Kitchen" />
      </label>
      <label>
        Room
        <input value={room} onChange={(e) => onRoom(e.target.value)} maxLength={ROOM} list={list} placeholder={rooms[0] ?? 'Kitchen'} />
        <datalist id={list}>{rooms.map((r) => <option key={r} value={r} />)}</datalist>
      </label>
    </>
  );
}

function DeviceChoice({ label, value, devices, onChange }: { label: string; value: string; devices: SoundDevice[]; onChange: (value: string) => void }) {
  const known = value === 'default' || devices.some((d) => d.id === value);
  return (
    <label>
      {label}
      <select value={value} onChange={(e) => onChange(e.target.value)}>
        <option value="default">The Pi’s own choice</option>
        {!known && <option value={value}>{value} (not plugged in)</option>}
        {devices.map((d) => <option key={d.id} value={d.id}>{d.name}</option>)}
      </select>
    </label>
  );
}

function Edit({ speaker, view, change, close }: { speaker: SpeakerView; view: SpeakersView; change: Change; close: () => void }) {
  const [draft, setDraft] = useState({
    name: speaker.name,
    room: speaker.room ?? '',
    wakeWords: speaker.wakeWords,
    volume: speaker.volume,
    sounds: speaker.sounds,
    followUp: speaker.followUp,
    microphone: speaker.microphone,
    loudspeaker: speaker.loudspeaker,
  });
  const set = (part: Partial<typeof draft>) => setDraft((d) => ({ ...d, ...part }));
  const choose = (key: string, on: boolean) => set({ wakeWords: on ? [...draft.wakeWords, key] : draft.wakeWords.filter((w) => w !== key) });

  async function save(event: FormEvent) {
    event.preventDefault();
    if (await change(() => speakersApi.update(speaker.id, { ...draft, room: draft.room || null }))) close();
  }

  return (
    <form className="stack" onSubmit={(e) => void save(e)}>
      <PlaceFields name={draft.name} room={draft.room} rooms={view.rooms} onName={(name) => set({ name })} onRoom={(room) => set({ room })} />
      <fieldset className="check-group">
        <legend>Wake words</legend>
        {view.wakeWords.map((w) => (
          <label key={w.key} className="check">
            <input
              type="checkbox"
              checked={draft.wakeWords.includes(w.key)}
              disabled={!draft.wakeWords.includes(w.key) && draft.wakeWords.length >= MAX_WAKE_WORDS}
              onChange={(e) => choose(w.key, e.target.checked)}
            />
            <span>“{w.phrase}”{w.uploadedId && <span className="muted"> (uploaded)</span>}</span>
          </label>
        ))}
      </fieldset>
      <label className="slider">
        Volume: {draft.volume}%
        <input type="range" min={0} max={100} step={5} value={draft.volume} onChange={(e) => set({ volume: Number(e.target.value) })} />
      </label>
      <label className="check">
        <input type="checkbox" checked={draft.sounds} onChange={(e) => set({ sounds: e.target.checked })} />
        <span>A little tone when it starts listening, or didn’t catch something</span>
      </label>
      <label className="check">
        <input type="checkbox" checked={draft.followUp} onChange={(e) => set({ followUp: e.target.checked })} />
        <span>When it asks something, listen for the answer without the wake word</span>
      </label>
      <DeviceChoice label="Microphone" value={draft.microphone} devices={speaker.microphones} onChange={(microphone) => set({ microphone })} />
      <DeviceChoice label="Loudspeaker" value={draft.loudspeaker} devices={speaker.loudspeakers} onChange={(loudspeaker) => set({ loudspeaker })} />
      <p className="muted small">If it can’t use the microphone, loudspeaker or wake word you choose, it goes back to what it had.</p>
      <div className="row-actions">
        <button type="submit" disabled={draft.wakeWords.length === 0}>Save</button>
        <button type="button" className="secondary" onClick={close}>Cancel</button>
      </div>
    </form>
  );
}

/** What to type on the Pi, until it's been used or has run out. */
function Code({ code, done }: { code: SpeakerCodeView; done: () => void }) {
  return (
    <div className="reveal" role="status">
      <p>On the speaker, run <code>familiar-speaker setup</code>, and give it this address and code:</p>
      <div className="reveal-value"><code>{window.location.origin}</code></div>
      <div className="reveal-value"><code>{code.code}</code></div>
      <p className="muted small">It’s good for one speaker, until {timeFormat.format(new Date(code.expiresAt))}.</p>
      <button type="button" className="secondary" onClick={done}>Done</button>
    </div>
  );
}

function SpeakerRow({ speaker, view, change, fail }: { speaker: SpeakerView; view: SpeakersView; change: Change; fail: (message: string) => void }) {
  const [editing, setEditing] = useState(false);
  const [code, setCode] = useState<SpeakerCodeView | null>(null);
  const phrases = speaker.wakeWords.map((key) => view.wakeWords.find((w) => w.key === key)?.phrase ?? key);

  return (
    <li className="speaker">
      <div>
        <strong>{speaker.name}</strong>
        <span className="muted">{speaker.room ? `In the ${speaker.room}` : 'No room yet: “turn on the lights” needs one'}</span>
        <span className="muted">{status(speaker)}{speaker.version && ` · version ${speaker.version}`}</span>
        <span className="muted">Listens for {phrases.map((p) => `“${p}”`).join(' or ')}</span>
        {speaker.problem && <span className="error" role="status">{speaker.problem}</span>}
      </div>
      {editing ? <Edit speaker={speaker} view={view} change={change} close={() => setEditing(false)} /> : (
        <span className="row-actions">
          <button type="button" className="link" onClick={() => setEditing(true)}>Change</button>
          {speaker.online && speaker.reportedAt && (
            <button type="button" className="link" onClick={() => void speakersApi.chime(speaker.id).catch((e: unknown) => fail(message(e, 'Couldn’t reach it.')))}>Play a chime</button>
          )}
          {!speaker.online && (
            <button
              type="button"
              className="link"
              onClick={() => void speakersApi.code({ speakerId: speaker.id }).then(setCode, (e: unknown) => fail(message(e, 'Couldn’t make a code.')))}
            >
              Sign in again
            </button>
          )}
          <button
            type="button"
            className="link danger"
            onClick={() => { if (window.confirm(`Remove ${speaker.name}? It’s signed out, and has to be added again to use it.`)) void change(() => speakersApi.remove(speaker.id)); }}
          >
            Remove
          </button>
        </span>
      )}
      {code && <Code code={code} done={() => setCode(null)} />}
    </li>
  );
}

function Add({ rooms, fail }: { rooms: string[]; fail: (message: string | null) => void }) {
  const [name, setName] = useState('');
  const [room, setRoom] = useState('');
  const [code, setCode] = useState<SpeakerCodeView | null>(null);

  async function add(event: FormEvent) {
    event.preventDefault();
    fail(null);
    try {
      setCode(await speakersApi.code({ name, room: room || null }));
      setName('');
      setRoom('');
    } catch (e) {
      fail(message(e, 'Couldn’t make a code.'));
    }
  }

  return (
    <div className="stack">
      <h3>Add a speaker</h3>
      {code ? <Code code={code} done={() => setCode(null)} /> : (
        <form className="stack" onSubmit={(e) => void add(e)}>
          <PlaceFields name={name} room={room} rooms={rooms} onName={setName} onRoom={setRoom} />
          <button type="submit">Get a code</button>
        </form>
      )}
    </div>
  );
}

/** A file's bytes in base64, as the server takes them. */
async function base64(file: File): Promise<string> {
  const bytes = new Uint8Array(await file.arrayBuffer());
  let text = '';
  for (let i = 0; i < bytes.length; i += 0x8000) text += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
  return btoa(text);
}

/** The server allows no more, and there's no point sending it a film to find out. */
const MAX_MODEL = 300 * 1024;

function WakeWords({ wakeWords, change, fail }: { wakeWords: WakeWordView[]; change: Change; fail: (message: string) => void }) {
  const uploaded = wakeWords.filter((w) => w.uploadedId);
  const input = useRef<HTMLInputElement>(null);

  async function upload(files: File[]) {
    const manifest = files.find((f) => f.name.toLowerCase().endsWith('.json'));
    const model = files.find((f) => f.name.toLowerCase().endsWith('.tflite'));
    if (!manifest || !model) return fail('Choose both of its files together: the .json and the .tflite.');
    if (manifest.size > MAX_MODEL || model.size > MAX_MODEL) return fail('That’s too big to be a wake word.');
    await change(async () => speakersApi.addWakeWord({ manifest: await manifest.text(), model: await base64(model) }));
  }

  return (
    <div className="stack">
      <h3>Your own wake words</h3>
      <p className="muted">
        Upload a microWakeWord model, then choose it for a speaker under Change. Only use one from somewhere you trust: your speakers run it.
      </p>
      {uploaded.length > 0 && (
        <ul className="device-list">
          {uploaded.map((w) => (
            <li key={w.key}>
              <strong>“{w.phrase}”</strong>
              <button type="button" className="link danger" onClick={() => void change(() => speakersApi.removeWakeWord(w.uploadedId!))}>Remove</button>
            </li>
          ))}
        </ul>
      )}
      <input
        ref={input}
        type="file"
        multiple
        hidden
        accept=".json,.tflite"
        aria-label="A wake word’s .json and .tflite files"
        onChange={(e) => {
          const files = [...(e.target.files ?? [])];
          e.target.value = '';
          if (files.length > 0) void upload(files);
        }}
      />
      <button type="button" className="secondary" onClick={() => input.current?.click()}>Upload a wake word…</button>
    </div>
  );
}

/** The speakers in the home: where they are, how they're set, and adding more. */
export function SpeakerSettings() {
  const [view, setView] = useState<SpeakersView | null>(null);
  const [error, setError] = useState<string | null>(null);

  const change: Change = async (make) => {
    setError(null);
    try {
      setView(await make());
      return true;
    } catch (e) {
      setError(message(e, 'Couldn’t change that.'));
      return false;
    }
  };

  useEffect(() => {
    let open = true;
    const look = (first: boolean) =>
      speakersApi.get().then((v) => { if (open) setView(v); }, (e: unknown) => { if (open && first) setError(message(e, 'Couldn’t load the speakers.')); });
    void look(true);
    const timer = window.setInterval(() => { if (!document.hidden) void look(false); }, LOOK_AGAIN);
    return () => {
      open = false;
      window.clearInterval(timer);
    };
  }, []);

  if (!view) return error ? <p className="error">{error}</p> : <p className="muted">Loading…</p>;

  return (
    <div className="stack">
      <p className="muted">
        A speaker is a small computer in a room that you talk to with a wake word.{' '}
        {view.homeAccount
          ? `They belong to ${view.homeAccount}, your home’s account, and anyone in the household can look after them.`
          : 'New ones talk as this account. Make it the home’s, in Settings under Household, and everyone you live with can look after them.'}
      </p>
      {error && <p className="error" role="alert">{error}</p>}
      {view.speakers.length === 0 ? <p className="muted">No speakers yet.</p> : (
        <ul className="device-list">
          {view.speakers.map((s) => <SpeakerRow key={s.id} speaker={s} view={view} change={change} fail={setError} />)}
        </ul>
      )}
      <Add rooms={view.rooms} fail={setError} />
      <WakeWords wakeWords={view.wakeWords} change={change} fail={setError} />
    </div>
  );
}
