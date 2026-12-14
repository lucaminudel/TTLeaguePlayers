import React, { useState } from 'react';
import type { AvailabilityChange, PlanningSaveReport } from '../../hooks/useMatchPlanning';
import { ownAvailability } from '../../hooks/useMatchPlanning';
import type { PlanningFixture } from '../../service/match-planning/matchPlanningFixtures';
import { fixtureDetail } from '../../service/match-planning/matchPlanningFixtures';

function availabilityText(fixture: PlanningFixture, player: string): string {
    const reply = ownAvailability(fixture.saved, player);
    return reply === undefined ? 'No reply yet' : reply ? 'Available' : 'Can’t play';
}

export function AvailabilityCoverage({ available, includeOwn = false }: { available: number; includeOwn?: boolean }) {
    const spare = available - 3;
    const coverage = spare < 0 ? `${String(-spare)} short` : spare === 0 ? 'No spare' : `${String(spare)} spare`;
    const tone = spare < 0 ? 'text-[#ffb7c3]' : spare === 0 ? 'text-[#ffe0a0]' : 'text-[#a9ebc6]';
    return <strong className={`text-base ${tone}`}>{available} available{includeOwn ? ' (you)' : ''} · {coverage}</strong>;
}

function LineupSummary({ fixture }: { fixture: PlanningFixture }) {
    const lineup = fixture.saved?.match_lineup;
    if (!lineup?.length) return <strong className="block text-[#ffb7c3]">Lineup missing</strong>;
    return <strong className="block text-[#a9ebc6]">Lineup · {lineup.map((name, index) => {
        const reply = ownAvailability(fixture.saved, name);
        const label = reply === false ? 'Can’t play' : 'No reply';
        return <React.Fragment key={name}>
            {index > 0 && ', '}{name}{reply !== true && <>{'\u00a0'}<span role="img" aria-label={label} title={label}
                className={reply === false ? 'text-[#ff5667]' : 'text-[#ffe0a0]'}>*</span></>}
        </React.Fragment>;
    })}{lineup.length < 3 && <span className="text-[#ffb7c3]"> · {3 - lineup.length} short</span>}</strong>;
}

export function PlanningFixtureCard({ fixture, team, actor, roster, playerView, onClick }: {
    fixture: PlanningFixture;
    team: string;
    actor: string;
    roster: string[];
    playerView: boolean;
    onClick: () => void;
}) {
    const { dateAndLocation, home, opponent } = fixtureDetail(fixture, team);
    const venue = fixture.schedule?.venue;
    const available = roster.filter(name => ownAvailability(fixture.saved, name) === true);
    const missingReply = playerView && ownAvailability(fixture.saved, actor) === undefined;
    return <button type="button"
        className={`${availabilityPanel} block w-full hover:bg-[#193c81] focus-visible:outline-2 focus-visible:outline-offset-2`}
        onClick={onClick}>
        <span className="block text-lg font-bold leading-tight">{dateAndLocation}</span>{' '}
        {!home && venue && <><span className="block text-lg font-bold leading-tight">{venue}</span>{' '}</>}
        <span className="mt-1 mb-2 block text-[#d3def3]">vs {opponent}</span>{' '}
        <LineupSummary fixture={fixture} />{' '}
        <span className="mt-1 block">
            <AvailabilityCoverage available={available.length} includeOwn={available.includes(actor)} />
            {missingReply && <> · {fixture.saved?.availability_requested
                ? <strong className="text-[#ffb7c3]">Enter availability</strong>
                : <span className="text-[#d3def3]">Your avail. is missing</span>}</>}
        </span>
    </button>;
}

interface BatchProps {
    fixtures: PlanningFixture[];
    team: string;
    disabled: boolean;
    onCancel: () => void;
    onSave: (entries: AvailabilityChange[], copy: boolean) => Promise<PlanningSaveReport | undefined>;
}

const shortcut = 'min-h-11 rounded-lg border border-[#6982b5] px-2 py-3 font-bold text-main-text enabled:hover:bg-white/10 focus-visible:outline-2 disabled:opacity-50 max-[340px]:px-1.5';
const availabilityPanel = 'rounded-[0.65rem] border border-[#6982b5] bg-[#0c2b70] p-3 text-left text-base text-main-text';
const availabilityCheckbox = 'size-[1.1rem] shrink-0 accent-[#b6d7ff] [color-scheme:dark]';

function remainingAvailabilityDraft(draft: Map<string, boolean>, report: PlanningSaveReport) {
    const next = new Map(draft);
    for (const key of [...report.settled, ...report.conflicted]) next.delete(key);
    return next;
}

export function MatchPlanningFooter({ children }: { children: React.ReactNode }) {
    return <div className="sticky bottom-0 grid grid-cols-[auto_minmax(0,1fr)] gap-2 bg-primary-base py-3 text-base">
        {children}
    </div>;
}

function AvailabilityActions({ action, locked, onCancel, children }: {
    action?: { label: string; disabled: boolean };
    locked: boolean;
    onCancel: () => void;
    children?: React.ReactNode;
}) {
    return <MatchPlanningFooter>
        {children}
        <button type="button" className="min-h-11 rounded-lg bg-[#4b5563] px-4 py-3 font-bold text-main-text shadow-md enabled:hover:bg-[#374151] focus-visible:outline-2 disabled:opacity-50"
            disabled={locked} onClick={onCancel}>Cancel</button>
        {action && <button type="submit" className="min-h-11 rounded-lg bg-action-accent px-4 py-3 font-bold text-white shadow-md focus-visible:outline-2 disabled:opacity-50"
            disabled={action.disabled}>{action.label}</button>}
    </MatchPlanningFooter>;
}

export function RequestForm({ fixtures, team, firstLeg, disabled, onCancel, onSave }: BatchProps & { firstLeg: Set<string> }) {
    const [draft, setDraft] = useState(() => new Map<string, boolean>());
    const [copy, setCopy] = useState(false);
    const [saving, setSaving] = useState(false);
    const selected = (fixture: PlanningFixture) => draft.get(fixture.key) ?? fixture.saved?.availability_requested ?? false;
    const entries = fixtures.filter(fixture => selected(fixture) !== (fixture.saved?.availability_requested ?? false))
        .map(fixture => ({ fixture, value: selected(fixture) }));
    const hasNew = entries.some(entry => entry.value);
    function selectOnly(keys: Set<string>) {
        setDraft(new Map(fixtures.map(fixture => [fixture.key, keys.has(fixture.key)])));
    }
    async function save() {
        if (disabled || saving || !entries.length) return;
        setSaving(true);
        try {
            const report = await onSave(entries, copy && hasNew);
            if (report) setDraft(previous => remainingAvailabilityDraft(previous, report));
        } finally { setSaving(false); }
    }
    const locked = saving;
    return <form className="space-y-3" onSubmit={event => { event.preventDefault(); void save(); }}>
        {fixtures.length === 0 ? <p className={availabilityPanel}>No upcoming fixtures.</p> : <>
            <div role="group" aria-label="Fixture shortcuts" className="flex flex-wrap gap-2 text-base max-[340px]:gap-1.5">
                <button type="button" className={shortcut} disabled={locked} onClick={() => { selectOnly(new Set(fixtures.slice(0, 1).map(f => f.key))); }}>Next match</button>
                <button type="button" className={shortcut} disabled={locked} onClick={() => { selectOnly(new Set(fixtures.slice(0, 3).map(f => f.key))); }}>Next 3</button>
                {fixtures.some(f => firstLeg.has(f.key)) && <button type="button" className={shortcut} disabled={locked} onClick={() => { selectOnly(firstLeg); }}>1st leg</button>}
                <button type="button" className={shortcut} disabled={locked} onClick={() => { selectOnly(new Set(fixtures.map(f => f.key))); }}>All</button>
            </div>
            <fieldset className={`${availabilityPanel} min-w-0`} disabled={locked}>
                <legend className="px-1">Choose fixtures</legend>
                <div className="divide-y divide-[#48669c]">
                    {fixtures.map(fixture => {
                        const { heading, opponent } = fixtureDetail(fixture, team);
                        const checked = selected(fixture);
                        return <label key={fixture.key} className="flex min-h-11 cursor-pointer items-center gap-3 px-1 py-1">
                            <input type="checkbox" className={availabilityCheckbox} checked={checked} onChange={event => {
                                const next = event.currentTarget.checked;
                                setDraft(previous => new Map(previous).set(fixture.key, next));
                            }} />
                            <span className="min-w-0">
                                <strong className="block">{heading}</strong>{' '}
                                <span className="block">vs {opponent}</span>{' '}
                                {fixture.saved?.availability_requested && <span className="block text-sm text-[#d3def3]">
                                    {checked ? 'Already requested' : 'Request will be removed'}
                                </span>}
                            </span>
                        </label>;
                    })}
                </div>
            </fieldset>
        </>}
        <AvailabilityActions locked={locked} onCancel={onCancel}
            action={fixtures.length ? { label: 'Save request', disabled: disabled || locked || !entries.length } : undefined}>
            {fixtures.length > 0 && <label className={`${availabilityPanel} col-span-2 flex min-h-11 items-center gap-3 has-enabled:cursor-pointer`}>
                <input type="checkbox" className={availabilityCheckbox} disabled={locked || !hasNew} checked={copy && hasNew}
                    onChange={event => { setCopy(event.target.checked); }} />
                <span>Copy request message to clipboard (for you to send to the team)</span>
            </label>}
        </AvailabilityActions>
    </form>;
}

export function ReplyForm({ fixtures, team, actor, roster, disabled, onCancel, onSave }: BatchProps & {
    actor: string;
    roster: string[];
}) {
    const [draft, setDraft] = useState(() => new Map<string, boolean>());
    const [copy, setCopy] = useState(false);
    const [saving, setSaving] = useState(false);
    const entries = fixtures.flatMap(fixture => {
        const value = draft.get(fixture.key);
        return value === undefined ? [] : [{ fixture, value }];
    });
    const withdrawal = entries.some(({ fixture, value }) => !value && fixture.saved?.match_lineup?.includes(actor));
    async function save() {
        if (disabled || saving || !entries.length) return;
        setSaving(true);
        try {
            const report = await onSave(entries, copy && withdrawal);
            if (report) setDraft(previous => remainingAvailabilityDraft(previous, report));
        } finally { setSaving(false); }
    }
    const locked = saving;
    return <form className="space-y-3" onSubmit={event => { event.preventDefault(); void save(); }}>
        <div className="grid gap-3">
          {fixtures.map(fixture => {
            const { heading, opponent } = fixtureDetail(fixture, team);
            const value = draft.get(fixture.key) ?? ownAvailability(fixture.saved, actor);
            const available = roster.filter(name => ownAvailability(fixture.saved, name) === true);
            const lineup = fixture.saved?.match_lineup;
            return <section key={fixture.key} className={`${availabilityPanel} grid gap-3`}>
                <div>
                    <h3 className="text-lg font-bold leading-tight">{heading}</h3>
                    <p className="mt-1 text-[#d3def3]">vs {opponent}</p>
                </div>
                <dl className="space-y-3">
                    <div>
                        <dt className="mb-1 text-sm text-[#d3def3]">Team availability</dt>
                        <dd><AvailabilityCoverage available={available.length} /></dd>
                    </div>
                    <div>
                        <dt className="mb-1 text-sm text-[#d3def3]">Available players</dt>
                        <dd>{available.length ? available.join(', ') : 'None yet'}</dd>
                    </div>
                    <div>
                        <dt className="mb-1 text-sm text-[#d3def3]">Published lineup</dt>
                        <dd>{lineup?.length ? lineup.join(', ') : 'Not published'}</dd>
                    </div>
                </dl>
                <fieldset className="min-w-0" disabled={locked} aria-label={`Your availability for ${heading} vs ${opponent}`}>
                    <legend className="mb-2">Your availability</legend>
                    <div className="grid grid-cols-2 gap-2">
                        {([true, false] as const).map(choice => <label key={String(choice)}
                            className="flex min-h-11 cursor-pointer items-center gap-2 rounded-lg border border-[#6982b5] px-2 py-1.5 leading-tight has-checked:border-[#b6d7ff] has-checked:bg-[#193c81] has-focus-visible:outline-2 has-focus-visible:outline-offset-2">
                            <input type="radio" name={`reply-${fixture.key}`} checked={value === choice}
                                className="size-[1.1rem] shrink-0 accent-[#b6d7ff] [color-scheme:dark]"
                                onChange={() => {
                                    setDraft(previous => new Map(previous).set(fixture.key, choice));
                                    if (choice && !entries.some(entry => entry.fixture.key !== fixture.key &&
                                        !entry.value && entry.fixture.saved?.match_lineup?.includes(actor))) setCopy(false);
                                }} />
                            {choice ? 'Available' : 'Can’t play'}
                        </label>)}
                    </div>
                </fieldset>
            </section>;
          })}
        </div>
        {withdrawal && <p className="text-left text-sm text-[#ffb7c3]" role="alert">
            Important: Inform the Captain/Team you can no longer play!
        </p>}
        <AvailabilityActions locked={locked} onCancel={onCancel}
            action={{ label: 'Confirm', disabled: disabled || locked || !entries.length }}>
            {withdrawal && <label className={`${availabilityPanel} col-span-2 flex min-h-11 items-center gap-3 has-enabled:cursor-pointer`}>
                <input type="checkbox" className={availabilityCheckbox} disabled={locked} checked={copy}
                    onChange={event => { setCopy(event.target.checked); }} />
                <span>Copy Can’t play message to clipboard (for you to send to the Captain/Team)</span>
            </label>}
        </AvailabilityActions>
    </form>;
}

export function LineupForm({ fixture, roster, disabled, onCancel, onSave }: {
    fixture: PlanningFixture; roster: string[]; disabled: boolean; onCancel: () => void;
    onSave: (names: string[]) => Promise<PlanningSaveReport | undefined>;
}) {
    const [draft, setDraft] = useState<string[]>();
    const savedNames = fixture.saved?.match_lineup?.filter(name => roster.includes(name)) ?? [];
    const names = draft ?? savedNames;
    const [saving, setSaving] = useState(false);
    const unavailable = names.filter(name => ownAvailability(fixture.saved, name) === false);
    const unanswered = names.filter(name => ownAvailability(fixture.saved, name) === undefined);
    const removing = names.length === 0 && Boolean(fixture.saved?.match_lineup?.length);
    const canSubmit = !disabled && !saving && (removing || (names.length >= 1 && names.length <= 3));
    async function save() {
        if (!canSubmit) return;
        setSaving(true);
        try {
            const report = await onSave(names);
            if (report?.conflicted.includes(fixture.key)) setDraft(undefined);
        } finally { setSaving(false); }
    }
    const difference = 3 - names.length;
    const notice = 'border-l-[3px] border-[#ffe0a0] px-3 py-1.5';
    return <form className="space-y-3" onSubmit={event => { event.preventDefault(); void save(); }}>
        <h3 className="text-left text-lg font-bold text-main-text">{fixture.saved?.match_lineup?.length ? 'Edit lineup' : 'Pick lineup'}</h3>
        <fieldset className={`${availabilityPanel} min-w-0`} disabled={saving}>
            <legend className="px-1">{names.length} selected · 3 needed</legend>
            <div className="divide-y divide-[#48669c]">
                {roster.map(name => {
                    const selected = names.includes(name);
                    const reply = ownAvailability(fixture.saved, name);
                    const tone = reply === true ? 'text-[#a9ebc6]' : reply === false ? 'text-[#ffb7c3]' : 'text-[#ffe0a0]';
                    return <label key={name} className="flex min-h-11 cursor-pointer items-center gap-3 px-1 py-2">
                        <input type="checkbox" className={availabilityCheckbox} checked={selected} onChange={event => {
                            const checked = event.currentTarget.checked;
                            setDraft(previous => {
                                const selectedNames = previous ?? savedNames;
                                return checked ? [...selectedNames, name] : selectedNames.filter(value => value !== name);
                            });
                        }} />
                        <span className="min-w-0 [overflow-wrap:anywhere]">
                            <span className={selected ? tone : undefined}>{name}</span>{' '}
                            <small className={`ml-1 text-sm ${selected ? tone : 'text-[#d3def3]'}`}>{availabilityText(fixture, name)}</small>
                        </span>
                    </label>;
                })}
            </div>
        </fieldset>
        <div role="status" className="space-y-2 text-left text-base text-main-text empty:sr-only">
            {difference < 0 && <p className={notice}>Untick {-difference} {difference === -1 ? 'player' : 'players'} to publish.</p>}
            {difference > 0 && !removing && <p className={`${notice} text-[#ffb7c3]`}><strong>{difference} short.</strong>{' '}
                {names.length ? 'You can still publish this lineup.' : 'Select at least one player to publish.'}</p>}
            {unavailable.length > 0 && <p className={`${notice} text-[#ffb7c3]`}>Marked Can’t play: {unavailable.join(', ')}. You can still publish this lineup.</p>}
            {unanswered.length > 0 && <p className={notice}>No reply yet: {unanswered.join(', ')}. You can still publish this lineup.</p>}
        </div>
        <AvailabilityActions locked={saving} onCancel={onCancel}
            action={{ label: removing ? 'Remove lineup' : 'Publish lineup', disabled: !canSubmit }} />
    </form>;
}
