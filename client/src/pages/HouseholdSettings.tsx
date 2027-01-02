import { useEffect, useState, type FormEvent } from 'react';
import { Link } from 'react-router';
import { api } from '../api/client';
import { householdApi } from '../api/household';
import { useAuth } from '../auth/AuthContext';
import type { HomeAssistantView, HouseholdDetailView, HouseholdInvitationView, HouseholdMemberView, HouseholdView } from '../protocol/generated';

/** Makes a change and shows how the household is after it, or why it couldn't be made. True if it was. */
type Change = (change: () => Promise<HouseholdView>) => Promise<boolean>;

/** The two names plain enough to go in the others' prompts are checked by the server, which says what's wrong. */
const NAME = 24;
const HOUSEHOLD_NAME = 40;

function NameField({ value, onChange }: { value: string; onChange: (value: string) => void }) {
  return (
    <label>
      What they call you
      <input value={value} onChange={(e) => onChange(e.target.value)} maxLength={NAME} required placeholder="Sam, Mum…" />
    </label>
  );
}

function Invitation({ invitation, suggested, change }: { invitation: HouseholdInvitationView; suggested: string; change: Change }) {
  const [name, setName] = useState(suggested);

  function accept(event: FormEvent) {
    event.preventDefault();
    void change(() => householdApi.accept(invitation.id, name));
  }

  return (
    <form className="stack" onSubmit={accept}>
      <p><strong>{invitation.invitedBy}</strong> has asked you to join <strong>{invitation.household}</strong>.</p>
      <NameField value={name} onChange={setName} />
      <div className="row-actions">
        <button type="submit">Join</button>
        <button type="button" className="secondary" onClick={() => void change(() => householdApi.withdraw(invitation.id))}>No thanks</button>
      </div>
    </form>
  );
}

function Create({ suggested, change }: { suggested: string; change: Change }) {
  const [name, setName] = useState('');
  const [yourName, setYourName] = useState(suggested);

  function create(event: FormEvent) {
    event.preventDefault();
    void change(() => householdApi.create(name, yourName));
  }

  return (
    <form className="stack" onSubmit={create}>
      <h3>Start a household</h3>
      <label>
        Its name
        <input value={name} onChange={(e) => setName(e.target.value)} maxLength={HOUSEHOLD_NAME} required placeholder="Home" />
      </label>
      <NameField value={yourName} onChange={setYourName} />
      <button type="submit">Start it</button>
    </form>
  );
}

function Rename({ label, value, max, save }: { label: string; value: string; max: number; save: (value: string) => Promise<boolean> }) {
  const [draft, setDraft] = useState<string | null>(null);
  if (draft === null) return <button type="button" className="link" onClick={() => setDraft(value)}>Rename</button>;

  async function submit(event: FormEvent) {
    event.preventDefault();
    if (await save(draft ?? '')) setDraft(null);
  }

  return (
    <form className="memory-edit" onSubmit={(e) => void submit(e)}>
      <input value={draft} onChange={(e) => setDraft(e.target.value)} maxLength={max} aria-label={label} required autoFocus />
      <button type="submit">Save</button>
      <button type="button" className="secondary" onClick={() => setDraft(null)}>Cancel</button>
    </form>
  );
}

/**
 * Whose account the speakers in the rooms use. An administrator's to set up, as it's an account on the
 * server, and it gives everyone in the household a say over its speakers.
 */
function HomeAccount({ household, change }: { household: HouseholdDetailView; change: Change }) {
  const { account } = useAuth();
  const admin = account?.role === 'admin';
  const home = household.members.find((m) => m.home);
  const [name, setName] = useState('Home');
  const [existing, setExisting] = useState('');
  const [connected, setConnected] = useState<string | null>(null);
  const [homeAssistant, setHomeAssistant] = useState(true);
  const asking = admin && !home;

  useEffect(() => {
    if (asking) void api<HomeAssistantView>('/api/home-assistant').then((v) => setConnected(v.connected ? v.urlHost ?? 'Home Assistant' : null)).catch(() => undefined);
  }, [asking]);

  if (home) {
    return (
      <div className="stack">
        <h3>The speakers’ account</h3>
        <p className="muted">
          The speakers in your rooms are signed in as <strong>{home.name}</strong>
          {home.username && <> (username <strong>{home.username}</strong>)</>}, not as any one of you, because anyone in the room can talk to them.
          Everyone in {household.name} can add speakers and change their settings in <Link to="/settings/speakers">Speakers</Link>.
        </p>
        {admin && (
          <p className="muted">
            To see what’s said to them, sign in to this website{home.username && <> as <strong>{home.username}</strong></>}. You can set its password in <Link to="/admin">Users</Link>.
          </p>
        )}
        {admin && (
          <button type="button" className="secondary" onClick={() => {
            if (window.confirm(`Stop using ${home.name} for the speakers? It stays in the household and its speakers keep working, but nobody else can change their settings.`)) void change(() => householdApi.setHome(null));
          }}>Stop using {home.name} for the speakers</button>
        )}
      </div>
    );
  }

  const about = 'The speakers in your rooms share one account, and everyone in the household can change their settings.';
  if (!admin) return <div className="stack"><h3>The speakers’ account</h3><p className="muted">{about} An administrator who’s in the household can set it up here.</p></div>;

  function create(event: FormEvent) {
    event.preventDefault();
    void change(() => householdApi.createHome(name, homeAssistant && connected !== null));
  }

  function choose(event: FormEvent) {
    event.preventDefault();
    const member = household.members.find((m) => m.accountId === existing);
    if (member && window.confirm(`Use ${member.name} for the speakers? Everyone in the household can then change its speakers’ settings.`)) void change(() => householdApi.setHome(member.accountId));
  }

  const others = household.members.filter((m) => !m.you);
  return (
    <div className="stack">
      <h3>The speakers’ account</h3>
      <p className="muted">{about} It’s separate from yours, because anyone in the room can talk to them.</p>
      <form className="stack" onSubmit={create}>
        <label>
          What to call it
          <input value={name} onChange={(e) => setName(e.target.value)} maxLength={NAME} required placeholder="Home" />
        </label>
        {connected && (
          <label className="check">
            <input type="checkbox" checked={homeAssistant} onChange={(e) => setHomeAssistant(e.target.checked)} />
            <span>Let it use your Home Assistant connection <span className="muted">({connected})</span>. Anyone near a speaker can then use the devices you can.</span>
          </label>
        )}
        <button type="submit">Set up the speakers’ account</button>
      </form>
      {others.length > 0 && (
        <form className="stack" onSubmit={choose}>
          <label>
            Or use one that’s in the household already
            <select value={existing} onChange={(e) => setExisting(e.target.value)} required>
              <option value="">Choose…</option>
              {others.map((m) => <option key={m.accountId} value={m.accountId}>{m.name}{m.username && ` (${m.username})`}</option>)}
            </select>
          </label>
          <button type="submit" className="secondary">Use this one</button>
        </form>
      )}
    </div>
  );
}

function Members({ household, change }: { household: HouseholdDetailView; change: Change }) {
  const [username, setUsername] = useState('');
  // Someone to name in the example: a person, not the speakers.
  const other = household.members.find((m) => !m.you && !m.home);

  async function invite(event: FormEvent) {
    event.preventDefault();
    if (await change(() => householdApi.invite(username))) setUsername('');
  }

  function remove(member: HouseholdMemberView) {
    const last = household.members.length === 1;
    const question = member.you
      ? last
        ? `Leave ${household.name}? You’re the only one in it, so it ends, and the family calendar with it. You keep the shopping list.`
        : `Leave ${household.name}? The family calendar and the shared shopping list stay with the others.`
      : `Take ${member.name} out of ${household.name}?${member.home ? ' Your speakers use its account: they keep working, but nobody else can change their settings.' : ''}`;
    if (window.confirm(question)) void change(() => householdApi.remove(member.accountId));
  }

  return (
    <div className="stack">
      <div className="row-actions">
        <h3>{household.name}</h3>
        <Rename label="The household’s name" value={household.name} max={HOUSEHOLD_NAME} save={(name) => change(() => householdApi.rename(name))} />
      </div>
      <p className="muted">
        {other
          ? `Say “tell ${other.name} dinner’s ready” and their familiar tells them, or their phone shows it.`
          : 'Ask someone to join, and you can send each other messages through your familiars.'}{' '}
        You can remind each other too (“remind everyone to put the bins out at eight”), and you share a family calendar
        (“put the school play on the family calendar, Friday at six”) and one shopping list.
      </p>

      <ul className="device-list">
        {household.members.map((m) => (
          <li key={m.accountId}>
            <div>
              <strong>{m.name}</strong>
              <span className="muted">
                {[m.you && 'You', m.username && `Signs in as ${m.username}`, m.home && 'Used by your speakers'].filter(Boolean).join(' · ')}
              </span>
            </div>
            <span className="row-actions">
              {m.you && <Rename label="What they call you" value={m.name} max={NAME} save={(name) => change(() => householdApi.renameMe(name))} />}
              {m.canRemove && <button type="button" className="link danger" onClick={() => remove(m)}>{m.you ? 'Leave' : 'Remove'}</button>}
            </span>
          </li>
        ))}
        {household.invited.map((i) => (
          <li key={i.id}>
            <div>
              <strong>{i.username}</strong>
              <span className="muted">Asked by {i.invitedBy}. They can say yes in their own Settings, under Household.</span>
            </div>
            <button type="button" className="link" onClick={() => void change(() => householdApi.withdraw(i.id))}>Cancel</button>
          </li>
        ))}
      </ul>

      <HomeAccount household={household} change={change} />

      <form className="stack" onSubmit={(e) => void invite(e)}>
        <h3>Ask someone to join</h3>
        <label>
          Their username <span className="muted">(they need an account here already)</span>
          <input value={username} onChange={(e) => setUsername(e.target.value)} maxLength={32} required autoComplete="off" autoCapitalize="none" />
        </label>
        <button type="submit">Ask them</button>
      </form>
    </div>
  );
}

/** The household: the people someone lives with, so their familiars can pass messages between them. */
export function HouseholdSettings() {
  const [view, setView] = useState<HouseholdView | null>(null);
  const [error, setError] = useState<string | null>(null);

  const change: Change = async (make) => {
    setError(null);
    try {
      setView(await make());
      return true;
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Couldn’t change that.');
      return false;
    }
  };

  useEffect(() => {
    householdApi.get().then(setView).catch((e: unknown) => setError(e instanceof Error ? e.message : 'Couldn’t load your household.'));
  }, []);

  if (!view) return error ? <p className="error">{error}</p> : <p className="muted">Loading…</p>;

  return (
    <div className="stack">
      {error && <p className="error" role="alert">{error}</p>}
      {view.household ? <Members household={view.household} change={change} /> : (
        <>
          <p className="muted">A household is the people you live with, each with an account of their own. Your familiars can pass messages between you, and you share a family calendar and a shopping list.</p>
          {view.invitations.map((i) => <Invitation key={i.id} invitation={i} suggested={view.suggestedName} change={change} />)}
          <Create suggested={view.suggestedName} change={change} />
        </>
      )}
    </div>
  );
}
