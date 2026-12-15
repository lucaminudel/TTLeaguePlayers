import { useCallback, useEffect, useEffectEvent, useLayoutEffect, useMemo, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import { Link } from 'react-router-dom';
import type { PlanningScope } from '../api/matchPlanningApi';
import { Button } from '../components/common/Button';
import { ErrorMessage } from '../components/common/ErrorMessage';
import { InfoModal } from '../components/common/InfoModal';
import { MobileLayout } from '../components/layout/MobileLayout';
import { PageContainer } from '../components/layout/PageContainer';
import { StandingsTeamButton } from '../components/ui/StandingsTeamButton';
import {
    AvailabilityCoverage, LineupForm, MatchPlanningFooter, PlanningFixtureCard, ReplyForm, RequestForm,
} from '../components/ui/MatchPlanningForms';
import { getConfig } from '../config/environment';
import type { ActiveSeasonDataSource } from '../config/environment';
import type { ActiveSeason } from '../contexts/AuthContextDefinition';
import { useAuth } from '../hooks/useAuth';
import { useInfoModalSuppression } from '../hooks/useInfoModalSuppression';
import { ownAvailability, planningScopeKey, useMatchPlanning } from '../hooks/useMatchPlanning';
import type { AvailabilityChange, PlanningSaveReport } from '../hooks/useMatchPlanning';
import type { ActiveSeasonProcessor } from '../service/league-season-processors/ActiveSeasonProcessor';
import { createActiveSeasonProcessor } from '../service/league-season-processors/ActiveSeasonProcessorFactory';
import { classifyMaintenance, countPublishedLineups, firstLegKeys, fixtureDescription, fixtureDetail, joinPlanningFixtures, londonNow, upcomingFixtures } from '../service/match-planning/matchPlanningFixtures';
import type { PlanningFixture } from '../service/match-planning/matchPlanningFixtures';
import { formatFixtureDateTime, getClockTimeInEpochSeconds } from '../utils/DateUtils';

interface EligibleTeam {
    membership: ActiveSeason;
    source: ActiveSeasonDataSource;
    scope: PlanningScope;
}

type Screen = { kind: 'overview' | 'requests' } |
    { kind: 'reply'; keys: string[]; single: boolean } |
    { kind: 'fixture' | 'lineup'; key: string };

const panel = 'rounded-lg border border-white/25 bg-white/10 p-3 text-left';
const detailButton = 'rounded-md border border-white/40 px-3 py-2 text-main-text focus-visible:outline-2 focus-visible:outline-offset-2';
const fixtureDetailPanel = 'rounded-[0.65rem] border border-[#6982b5] bg-[#0c2b70] p-3 text-left text-main-text';
const requestAvailabilityModalId = 'match-planning-request-availability';
function datedKickoff(kickoff: number): string {
    const time = new Date(kickoff * 1000);
    return `${formatFixtureDateTime(time)} (${String(time.getUTCFullYear())})`;
}

function eligibleTeams(
    seasons: ActiveSeason[], sources: ActiveSeasonDataSource[] | undefined, now: number,
): EligibleTeam[] {
    return seasons.flatMap(membership => {
        const source = sources?.find(candidate => candidate.league === membership.league && candidate.season === membership.season);
        if (!source || now < source.registrations_start_date || now > source.ratings_end_date) return [];
        const { league, season, team_division: division, team_name } = membership;
        return [{ membership, source, scope: { league, season, division, team_name } }];
    });
}

function saveStatus(label: string, report: PlanningSaveReport): string {
    if (!report.failed.length && !report.unresolved.length && !report.saved.length) return report.message ?? 'Your changes are up to date.';
    return [
        report.saved.length ? `${label} · ${String(report.saved.length)} saved.` : '',
        report.failed.length ? `${String(report.failed.length)} failed.` : '',
        report.unresolved.length ? `${String(report.unresolved.length)} unresolved.` : '',
        report.message,
    ].filter(Boolean).join(' ');
}

function withdrawalMessage(team: string, actor: string, fixtures: PlanningFixture[]): string {
    const subject = fixtures.length === 1 ? 'this fixture' : 'these fixtures';
    const matches = fixtures.map(fixture => `• ${fixtureDescription(fixture, team)}`).join('\n');
    return `Hi ${team}, I’ve changed my availability to Can’t play for ${subject}:\n\n${matches}\n\nI’m in the published lineup and can no longer play.\n${actor}`;
}

function replyLabel(value: boolean | undefined): string {
    if (value === true) return 'Available';
    if (value === false) return 'Can’t play';
    return 'No reply';
}

function MatchPlanningError({ messages, retry = true }: { messages: string[]; retry?: boolean }) {
    return <div role="alert">
        <ErrorMessage>
            {messages.map((message, index) => {
                const text = message.trimEnd();
                const sentence = /[.!?]$/.test(text) ? text : `${text}.`;
                return <p key={message}>{sentence}{retry && index === messages.length - 1 ? ' Please try again later.' : ''}</p>;
            })}
            {!retry && <p>Please{' '}
                <Link className="underline" to="/about-and-contact-us">contact us</Link>.</p>}
        </ErrorMessage>
    </div>;
}

function TeamPlanningSession({ team, processor, pendingWrites, teamSelector }: {
    team: EligibleTeam;
    processor: ActiveSeasonProcessor;
    pendingWrites: Map<string, Promise<unknown>>;
    teamSelector?: ReactNode;
}) {
    const { membership, scope } = team;
    const showTeamName = teamSelector === undefined;
    const canCaptain = membership.role === 'CAPTAIN';
    const [role, setRole] = useState<'captain' | 'player'>(canCaptain ? 'captain' : 'player');
    const [screen, setScreen] = useState<Screen>({ kind: 'overview' });
    const [showRequestAvailabilityNotice, setShowRequestAvailabilityNotice] = useState(false);
    const { isSuppressed: isRequestAvailabilityNoticeSuppressed } = useInfoModalSuppression(requestAvailabilityModalId);
    const [status, setStatus] = useState('');
    const [availabilitySaveFailures, setAvailabilitySaveFailures] = useState(0);
    const [manualCopy, setManualCopy] = useState('');
    const [retained, setRetained] = useState(() => new Set<string>());
    const [failedMaintenance, setFailedMaintenance] = useState(() => new Set<string>());
    const [maintenanceError, setMaintenanceError] = useState('');
    const [kickoffNotice, setKickoffNotice] = useState<PlanningFixture>();
    const [maintaining, setMaintaining] = useState(false);
    const headingRef = useRef<HTMLHeadingElement>(null);
    const statusRef = useRef<HTMLParagraphElement>(null);
    const verificationErrorRef = useRef<HTMLParagraphElement>(null);
    const messageRef = useRef<HTMLTextAreaElement>(null);
    const live = useRef(false);
    const clipboardSequence = useRef(0);
    const session = useMatchPlanning(scope, membership.person_name, processor, pendingWrites);
    const { actor, roster, plans } = session;
    const now = londonNow();
    const fixtures = joinPlanningFixtures(session.schedule, plans ?? new Map());
    const upcoming = upcomingFixtures(fixtures, now);
    const fixture = 'key' in screen ? fixtures.find(row => row.key === screen.key) : undefined;
    const repliesDue = upcoming.filter(row => row.saved?.availability_requested && actor && ownAvailability(row.saved, actor) === undefined);
    const ready = !session.busy && !session.loading && !session.planError && !session.saveVerificationFailed && Boolean(plans);
    const nextMaintenance = actor && role === 'captain' && ready && session.schedule && !kickoffNotice && !maintaining
        ? upcoming.find(item => !retained.has(item.key) && !failedMaintenance.has(item.key) && classifyMaintenance(item, true))
        : undefined;
    const removal = nextMaintenance && classifyMaintenance(nextMaintenance, true) === 'offer-removal' ? nextMaintenance : undefined;
    const kickoffChange = nextMaintenance && classifyMaintenance(nextMaintenance, true) === 'update-kickoff' ? nextMaintenance : undefined;
    const canWrite = ready && !nextMaintenance && !maintaining && !kickoffNotice;

    useLayoutEffect(() => {
        live.current = true;
        return () => { live.current = false; };
    }, []);

    useLayoutEffect(() => {
        const heading = headingRef.current;
        if (heading) {
            heading.focus();
        }
    }, [screen.kind, role, actor]);

    useLayoutEffect(() => {
        if (manualCopy && screen.kind === 'overview') {
            messageRef.current?.focus();
            messageRef.current?.select();
        }
    }, [manualCopy, screen.kind]);

    useLayoutEffect(() => {
        if (!availabilitySaveFailures && !session.saveVerificationFailed) return;
        const message = session.saveVerificationFailed ? verificationErrorRef.current : statusRef.current;
        message?.focus({ preventScroll: true });
        message?.scrollIntoView({ block: 'center', behavior: 'instant' });
    }, [availabilitySaveFailures, session.saveVerificationFailed]);

    const updateKickoff = useEffectEvent(async (item: PlanningFixture) => {
        setMaintaining(true);
        try {
            const result = await session.maintain(item, 'kickoff');
            if (!live.current || !result) return;
            if (result.kind === 'saved') {
                setKickoffNotice(item);
            } else if (result.kind === 'failed') {
                setFailedMaintenance(previous => new Set(previous).add(item.key));
                setMaintenanceError(`Could not update kickoff. ${result.message}`);
            }
        } finally {
            if (live.current) setMaintaining(false);
        }
    });

    useEffect(() => {
        if (kickoffChange) void updateKickoff(kickoffChange);
    }, [kickoffChange]);

    async function removePlan(item: PlanningFixture) {
        setMaintaining(true);
        try {
            const result = await session.maintain(item, 'remove');
            if (!live.current || !result) return;
            if (result.kind === 'deleted') {
                setStatus('Saved match plan removed.');
            } else if (result.kind === 'failed') {
                setFailedMaintenance(previous => new Set(previous).add(item.key));
                setMaintenanceError(`Could not remove the saved match plan. ${result.message}`);
            }
        } finally {
            if (live.current) setMaintaining(false);
        }
    }

    function open(next: Screen) {
        clipboardSequence.current += 1;
        setManualCopy('');
        setStatus('');
        setScreen(next);
    }

    function requestAvailability() {
        if (isRequestAvailabilityNoticeSuppressed()) open({ kind: 'requests' });
        else setShowRequestAvailabilityNotice(true);
    }

    async function copyMessage(message: string) {
        const id = ++clipboardSequence.current;
        setManualCopy('');
        try {
            await navigator.clipboard.writeText(message);
            if (live.current && clipboardSequence.current === id) setStatus(previous => `${previous} Message copied.`);
        } catch {
            if (live.current && clipboardSequence.current === id) {
                setManualCopy(message);
                setStatus(previous => `${previous} Copy the selected message manually.`);
            }
        }
    }

    function showReport(report: PlanningSaveReport, label: string, successScreen: Screen) {
        setStatus(saveStatus(label, report));
        if (!report.failed.length && !report.unresolved.length) {
            setScreen(successScreen);
        } else if (screen.kind === 'requests' || screen.kind === 'reply') {
            setAvailabilitySaveFailures(previous => previous + 1);
        }
    }

    async function saveRequests(entries: AvailabilityChange[], copy: boolean) {
        const report = await session.saveRequests(entries);
        if (!report || !live.current) return;
        showReport(report, 'Availability requests updated', { kind: 'overview' });
        if (copy && entries.some(({ fixture, value }) => value && report.saved.includes(fixture.key))) {
            void copyMessage(`Please fill your availability, go to the app (${window.location.origin}/#/match-planning)`);
        }
        return report;
    }

    async function saveReplies(entries: AvailabilityChange[], copy: boolean) {
        if (!actor) return;
        const report = await session.saveReplies(entries);
        if (!report || !live.current) return;
        showReport(report, 'Availability confirmed', { kind: 'overview' });
        if (report.settled.length && (report.failed.length || report.unresolved.length)) {
            setScreen(current => current.kind === 'reply' && !current.single
                ? { ...current, keys: current.keys.filter(key => !report.settled.includes(key)) }
                : current);
        }
        const withdrawn = entries.filter(({ fixture, value }) => !value && report.saved.includes(fixture.key) &&
            fixture.saved?.match_lineup?.includes(actor)).map(entry => entry.fixture);
        if (copy && withdrawn.length) void copyMessage(withdrawalMessage(scope.team_name, actor, withdrawn));
        return report;
    }

    const captainFixture = screen.kind === 'fixture' ? fixture : undefined;
    const captainDetail = fixture && fixtureDetail(fixture, scope.team_name);
    const singleReply = screen.kind === 'reply' && screen.single;
    const showOverviewControls = screen.kind === 'overview';
    const title = screen.kind === 'requests' ? 'Request availability' : screen.kind === 'reply' ? 'Your availability' :
        captainDetail ? captainDetail.heading :
            screen.kind === 'overview' ? scope.team_name : 'Fixture unavailable';
    const showTitle = screen.kind !== 'overview' || showTeamName;
    const ScreenHeading = showOverviewControls ? 'h3' : 'h2';
    const OverviewHeading = showTeamName ? 'h4' : 'h3';
    const errors = [
        session.scheduleError && `League schedule unavailable. Saved fixtures are still shown. ${session.scheduleError}`,
        session.rosterError && `The roster could not be loaded. ${session.rosterError}`,
        session.planError && `Couldn’t load the saved match plans. ${session.planError}`,
        maintenanceError,
    ].filter((error): error is string => Boolean(error));

    const content = <div className="space-y-4 pb-6">
        {session.loading && <p role="status">Loading team planning…</p>}
        {errors.length > 0 && <MatchPlanningError messages={errors} />}
        {session.saveVerificationFailed && <div role="alert">
            <ErrorMessage>
                <p ref={verificationErrorRef} tabIndex={-1}>
                    Your save couldn’t be verified. Refresh the page to check what was saved. Any unsaved changes will be lost.
                </p>
            </ErrorMessage>
        </div>}
        {roster && !actor && <MatchPlanningError retry={false} messages={['We couldn’t match your registration to this roster.']} />}
        {actor && roster && <>
            {canCaptain && showOverviewControls && <div role="group" aria-label="Planning view" className="grid grid-cols-2 gap-2">
                {(['captain', 'player'] as const).map(view => <button key={view} type="button"
                    className="min-h-11 rounded-lg border border-[#6982b5] bg-[#0c2b70] p-3 text-base font-bold text-main-text enabled:hover:bg-[#193c81] aria-pressed:border-white aria-pressed:bg-[#193c81] aria-pressed:shadow-[inset_0_0_0_1px_white] focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-[#ffe0a0] disabled:opacity-50"
                    aria-pressed={role === view}
                    disabled={session.busy || maintaining}
                    onClick={() => { if (role !== view) { setRole(view); open({ kind: 'overview' }); } }}>
                    {view === 'captain' ? 'As Captain' : 'As Player'}
                </button>)}
            </div>}
            {showTitle && <ScreenHeading ref={headingRef} tabIndex={-1}
                className={captainDetail || screen.kind === 'requests' ? 'text-3xl font-bold leading-tight text-main-text' : 'text-xl font-semibold text-main-text'}>{title}</ScreenHeading>}
            {captainDetail && <p className="text-sm text-[#d3def3]">vs {captainDetail.opponent}</p>}
            {screen.kind === 'requests' && <p className="text-sm text-[#d3def3]">{scope.team_name}</p>}
            {screen.kind === 'reply' && !singleReply && <p className="text-sm text-[#d3def3]">{actor}</p>}
            <p ref={statusRef} role="status" tabIndex={-1} className="text-sm text-main-text empty:sr-only">{session.busy ? 'Saving…' : status}</p>
            {manualCopy && (screen.kind === 'overview' || status.includes('Copy the selected message manually.')) &&
                <div className={panel}>
                    <label className="block font-semibold text-main-text">
                        Message to copy
                        <textarea ref={messageRef} value={manualCopy} readOnly rows={5}
                            className="mt-2 block w-full rounded border border-white/50 bg-primary-base p-2 text-sm"
                            onFocus={event => { event.currentTarget.select(); }} />
                    </label>
                    <button type="button" className={detailButton} onClick={() => { setManualCopy(''); headingRef.current?.focus(); }}>Done</button>
                </div>}
            {screen.kind === 'overview' && <>
                <div className={panel}>
                    <OverviewHeading ref={showTitle ? undefined : headingRef} tabIndex={showTitle ? undefined : -1}
                        className="mb-2 font-semibold text-main-text">Availability</OverviewHeading>
                    {role === 'captain' ?
                        <Button fullWidth disabled={!canWrite || !upcoming.length} onClick={requestAvailability}>Request availability</Button> :
                        <Button fullWidth disabled={!canWrite || !repliesDue.length}
                            onClick={() => { open({ kind: 'reply', keys: repliesDue.map(row => row.key), single: false }); }}>
                            {repliesDue.length ? `Reply to ${String(repliesDue.length)} ${repliesDue.length === 1 ? 'fixture' : 'fixtures'}` : 'No replies due'}
                        </Button>}
                </div>
                <OverviewHeading className="text-lg font-semibold text-main-text">Upcoming fixtures</OverviewHeading>
                {upcoming.length === 0 && !session.loading && <p>No upcoming fixtures.</p>}
                <ul className="space-y-2">
                    {upcoming.map(row => <li key={row.key}>
                        <PlanningFixtureCard fixture={row} team={scope.team_name} actor={actor} roster={roster} playerView={role === 'player'}
                            onClick={() => {
                                open(role === 'captain' ? { kind: 'fixture', key: row.key } : { kind: 'reply', keys: [row.key], single: true });
                            }} />
                    </li>)}
                </ul>
            </>}
            {screen.kind === 'requests' && <RequestForm fixtures={upcoming} firstLeg={firstLegKeys(session.schedule)}
                team={scope.team_name} disabled={!canWrite} onCancel={() => { open({ kind: 'overview' }); }} onSave={saveRequests} />}
            {screen.kind === 'reply' && <ReplyForm fixtures={screen.keys.flatMap(key => fixtures.find(row => row.key === key) ?? [])}
                team={scope.team_name} actor={actor} roster={roster} disabled={!canWrite}
                onCancel={() => { open({ kind: 'overview' }); }} onSave={saveReplies} />}
            {captainFixture && <>
                <section className="space-y-2 text-left">
                    <h3 className="text-lg font-bold text-main-text">Team availability</h3>
                    <div className={fixtureDetailPanel}>
                        <CaptainAvailability fixture={captainFixture} roster={roster}
                            counts={countPublishedLineups(plans?.values() ?? [], scope.team_name, roster)} />
                    </div>
                </section>
                <section className="space-y-2 text-left">
                    <h3 className="text-lg font-bold text-main-text">Published lineup</h3>
                    <div className={fixtureDetailPanel}>
                        {captainFixture.saved?.match_lineup?.length
                            ? <p className="text-base">{captainFixture.saved.match_lineup.join(', ')}</p>
                            : <p className="text-base text-[#ffb7c3]">Lineup missing</p>}
                    </div>
                </section>
                <MatchPlanningFooter>
                    <button type="button" className="min-h-11 rounded-lg bg-[#4b5563] px-4 py-3 text-base font-bold text-main-text shadow-md hover:bg-[#374151] focus-visible:outline-2 focus-visible:outline-offset-2"
                        onClick={() => { open({ kind: 'overview' }); }}>Done</button>
                    <Button fullWidth disabled={!canWrite} onClick={() => { open({ kind: 'lineup', key: captainFixture.key }); }}>
                        {captainFixture.saved?.match_lineup?.length ? 'Edit lineup' : 'Pick lineup'}
                    </Button>
                </MatchPlanningFooter>
            </>}
            {screen.kind === 'lineup' && fixture && <LineupForm fixture={fixture} roster={roster} disabled={!canWrite}
                onCancel={() => { open({ kind: 'fixture', key: fixture.key }); }}
                onSave={async names => {
                    const report = await session.saveLineup(fixture, names);
                    if (!report || !live.current) return;
                    showReport(report, names.length ? 'Lineup published' : 'Lineup removed', { kind: 'fixture', key: fixture.key });
                    return report;
                }} />}
            {('key' in screen && !fixture) && <button type="button" className={detailButton}
                onClick={() => { open({ kind: 'overview' }); }}>Back to upcoming fixtures</button>}
        </>}
        {showRequestAvailabilityNotice && <InfoModal guid={requestAvailabilityModalId} testId={requestAvailabilityModalId}
            title="Request availability"
            body={<div className="space-y-2 text-left">
                <p>Invite your teammates (click the related menu item) so that they can reply to your request.</p>
                <br/>
                <p>Let them know via the usual team communication channel.</p>
            </div>}
            onOk={() => {
                setShowRequestAvailabilityNotice(false);
                open({ kind: 'requests' });
            }} />}
        {removal?.saved && <InfoModal key={removal.key} guid="match-planning-removal" testId="match-planning-removal"
            title="Remove saved match plan?" suppressible={false} okLabel="Remove"
            body={<div className="space-y-2"><p>{removal.address.home_team} vs {removal.address.away_team}</p>
                <p>Saved kickoff {datedKickoff(removal.saved.stored_match_date_time)}</p>
                <p>{removal.schedule ? 'The league kickoff changed by more than two hours.' :
                    'This dated fixture is missing from the league schedule.'}</p>
                <p>Removing deletes this team’s requests, replies and lineup for the saved fixture.</p></div>}
            onOk={() => { void removePlan(removal); }}
            onCancel={() => { setRetained(previous => new Set(previous).add(removal.key)); }} />}
        {kickoffNotice?.saved && <InfoModal guid="match-planning-kickoff" testId="match-planning-kickoff"
            title="Fixture kickoff changed" suppressible={false}
            body={<div className="space-y-2"><p>{kickoffNotice.address.home_team} vs {kickoffNotice.address.away_team}</p>
                <p>Previous kickoff {datedKickoff(kickoffNotice.saved.stored_match_date_time)}</p>
                <p>New kickoff {datedKickoff(kickoffNotice.kickoff)}</p></div>}
            onOk={() => { setKickoffNotice(undefined); }} />}
    </div>;
    return <PageContainer title="Match Planning" showTitle={showOverviewControls}>
        {showOverviewControls && teamSelector && <div className="mb-4">{teamSelector}</div>}
        {content}
    </PageContainer>;
}

function CaptainAvailability({ fixture, roster, counts }: {
    fixture: PlanningFixture; roster: string[]; counts: ReturnType<typeof countPublishedLineups>;
}) {
    const available = roster.filter(name => ownAvailability(fixture.saved, name) === true).length;
    return <>
        <AvailabilityCoverage available={available} />
        <table className="mt-3 w-full text-sm tabular-nums">
            <caption className="mb-2 text-left text-[#d3def3]">Published lineup selections this season</caption>
            <thead className="text-[#d3def3]"><tr>{['Player', 'Availability', 'Tot', 'Home', 'Away'].map((label, index) =>
                <th key={label} scope="col" className={`px-1 py-2 ${index < 2 ? 'text-left' : 'text-center'} first:pl-0 last:pr-0`}>{label}</th>)}</tr></thead>
            <tbody>{roster.map(name => {
                const { home, away } = counts.get(name) ?? { home: 0, away: 0 };
                const reply = ownAvailability(fixture.saved, name);
                const tone = fixture.saved?.match_lineup?.includes(name)
                    ? reply === true ? 'text-[#a9ebc6]' : reply === false ? 'text-[#ffb7c3]' : 'text-[#ffe0a0]'
                    : '';
                return <tr key={name} className="border-t border-[#48669c]">
                    <th scope="row" className={`py-2 pr-1 text-left font-bold [overflow-wrap:anywhere] ${tone}`}>{name}</th>
                    <td className={`px-1 py-2 ${tone}`}>{replyLabel(reply)}</td>
                    <td className="px-1 py-2 text-center font-bold">{home + away}</td>
                    <td className="px-1 py-2 text-center">{home}</td>
                    <td className="py-2 pl-1 text-center">{away}</td>
                </tr>;
            })}</tbody>
        </table>
    </>;
}

function SelectedPlanningTeam({ team, pendingWrites, teamSelector }: {
    team: EligibleTeam; pendingWrites: Map<string, Promise<unknown>>; teamSelector?: ReactNode;
}) {
    const [processor] = useState(() => {
        const { source, scope } = team;
        try {
            return createActiveSeasonProcessor(source.custom_processor, source, scope.division, scope.team_name, true);
        } catch {
            return;
        }
    });
    return processor ? <TeamPlanningSession team={team} processor={processor} pendingWrites={pendingWrites} teamSelector={teamSelector} /> :
        <PageContainer title="Match Planning">
            {teamSelector}
            <MatchPlanningError messages={['This team’s fixture source could not be opened.']} />
        </PageContainer>;
}

function TeamPlanningSelection({ teams, pendingWrites }: { teams: EligibleTeam[]; pendingWrites: Map<string, Promise<unknown>> }) {
    const [selection, setSelection] = useState<{ key: string; chooserOpen: boolean }>();
    const focusPreviousTeam = useCallback((button: HTMLButtonElement | null) => { button?.focus(); }, []);
    if (!teams.length) return <PageContainer title="Match Planning">
        <p>You have no active team memberships for Match Planning.</p>
    </PageContainer>;

    const selectedKey = selection?.chooserOpen ? undefined : selection?.key;
    const soleTeam = teams.length === 1;
    const active = soleTeam ? teams[0] : teams.find(({ scope }) => planningScopeKey(scope) === selectedKey);
    const needsDivision = (scope: PlanningScope) => teams.some(({ scope: other }) =>
        other !== scope && other.league === scope.league && other.season === scope.season && other.team_name === scope.team_name);
    if (active) {
        const { membership, scope } = active;
        const teamSelector = soleTeam ? undefined :
            <StandingsTeamButton teamName={scope.team_name} league={scope.league} season={scope.season}
                division={needsDivision(scope) ? scope.division : undefined}
                selected onClick={() => { setSelection({ key: planningScopeKey(scope), chooserOpen: true }); }} />;
        return <SelectedPlanningTeam key={JSON.stringify([planningScopeKey(scope), membership.role, membership.person_name])}
            team={active} pendingWrites={pendingWrites} teamSelector={teamSelector} />;
    }

    return <PageContainer title="Match Planning">
        <div className="space-y-4">
            {teams.map(({ scope }) => {
                const key = planningScopeKey(scope);
                return <StandingsTeamButton key={key}
                    ref={selection?.key === key ? focusPreviousTeam : undefined}
                    teamName={scope.team_name} league={scope.league} season={scope.season}
                    division={needsDivision(scope) ? scope.division : undefined}
                    onClick={() => { setSelection({ key, chooserOpen: false }); }} />;
            })}
        </div>
    </PageContainer>;
}

export function MatchPlanning() {
    const { activeSeasons, userId, username } = useAuth();
    const [pendingWrites] = useState(() => new Map<string, Promise<unknown>>());
    const now = getClockTimeInEpochSeconds();
    const teams = useMemo(() => eligibleTeams(activeSeasons, getConfig().active_seasons_data_source, now), [activeSeasons, now]);
    return <MobileLayout>
        <TeamPlanningSelection key={userId ?? username ?? ''} teams={teams} pendingWrites={pendingWrites} />
    </MobileLayout>;
}
