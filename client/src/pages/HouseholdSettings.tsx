import { useEffect, useState, type FormEvent } from 'react';
import { householdApi } from '../api/household';
import type { HouseholdDetailView, HouseholdInvitationView, HouseholdMemberView, HouseholdView } from '../protocol/generated';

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
 * Whose account the speakers in the rooms use. Only ever taken or given up as that account, because it
 * lets everyone in the household look after them.
 */
function HomeAccount({ household, change }: { household: HouseholdDetailView; change: Change }) {
  const home = household.members.find((m) => m.home);
  if (home && !home.you) return null;
  return (
    <div className="stack">
      <h3>The home’s account</h3>
      <p className="muted">
        {home
          ? 'That’s this one. The speakers in your rooms belong to it, and everyone in the household can look after them in Settings, under Speakers.'
          : 'The speakers in your rooms all talk as one account, and everyone in the household can look after them. Anyone in the room talks as it, so use one made for the home, not your own: sign in as that one and choose this.'}
      </p>
      <button type="button" className="secondary" onClick={() => void change(() => householdApi.beHome(!home))}>
        {home ? 'Stop being the home’s account' : 'Make this the home’s account'}
      </button>
    </div>
  );
}

function Members({ household, change }: { household: HouseholdDetailView; change: Change }) {
  const [username, setUsername] = useState('');
  const others = household.members.filter((m) => !m.you);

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
      : `Take ${member.name} out of ${household.name}?`;
    if (window.confirm(question)) void change(() => householdApi.remove(member.accountId));
  }

  return (
    <div className="stack">
      <div className="row-actions">
        <h3>{household.name}</h3>
        <Rename label="The household’s name" value={household.name} max={HOUSEHOLD_NAME} save={(name) => change(() => householdApi.rename(name))} />
      </div>
      <p className="muted">
        {others.length > 0
          ? `Say “tell ${others[0]!.name} dinner’s ready” and their familiar tells them, or their phone shows it.`
          : 'Ask someone to join, and you can send each other messages through your familiars.'}{' '}
        You can remind each other too (“remind everyone to put the bins out at eight”), and you share a family calendar
        (“put the school play on the family calendar, Friday at six”) and one shopping list.
      </p>

      <ul className="device-list">
        {household.members.map((m) => (
          <li key={m.accountId}>
            <div>
              <strong>{m.name}</strong>
              {m.you && <span className="muted">You</span>}
              {m.home && <span className="muted">The home’s account: the speakers are its</span>}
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
