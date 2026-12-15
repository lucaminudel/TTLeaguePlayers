import type { ReactNode } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { MatchPlanning } from '../../../src/pages/MatchPlanning';
import { fixtureAddressKey } from '../../../src/api/matchPlanningApi';
import type { FixtureAddress, PlanningScope, SavedPlan } from '../../../src/api/matchPlanningApi';
import { setUnitFixedClockTime } from '../TestClockUtils';

const mocks = vi.hoisted(() => ({
    useAuth: vi.fn(), getConfig: vi.fn(), createProcessor: vi.fn(),
    listPlans: vi.fn(), setRequests: vi.fn(), setReplies: vi.fn(), setLineup: vi.fn(),
    updateKickoff: vi.fn(), deletePlan: vi.fn(), submitFrontendEvent: vi.fn().mockResolvedValue(undefined),
}));
vi.mock('../../../src/hooks/useAuth', () => ({ useAuth: mocks.useAuth }));
vi.mock('../../../src/config/environment', () => ({ getConfig: mocks.getConfig }));
vi.mock('../../../src/service/league-season-processors/ActiveSeasonProcessorFactory', () => ({ createActiveSeasonProcessor: mocks.createProcessor }));
vi.mock('../../../src/service/frontend-diagnostics/FrontendEventQueue', () => ({ submitFrontendEvent: mocks.submitFrontendEvent }));
vi.mock('../../../src/api/matchPlanningApi', async importOriginal => ({
    ...await importOriginal<typeof import('../../../src/api/matchPlanningApi')>(),
    matchPlanningApi: {
        listPlans: mocks.listPlans, setRequests: mocks.setRequests, setReplies: mocks.setReplies,
        setLineup: mocks.setLineup, updateKickoff: mocks.updateKickoff, deletePlan: mocks.deletePlan,
    },
}));
vi.mock('../../../src/components/layout/MobileLayout', () => ({ MobileLayout: ({ children }: { children: ReactNode }) => <main>{children}</main> }));

const source = { league: 'CLTTL', season: '2026-27', custom_processor: 'CLTTLActiveSeason2026Processor',
    custom_club_processor: 'CLTTLManagedClub2026Processor', registrations_start_date: Date.parse('2026-09-01T00:00:00Z') / 1000,
    ratings_end_date: Date.parse('2027-05-01T00:00:00Z') / 1000, division_fixtures: [], division_players: [], club_teams: [] };
const membership = { league: 'CLTTL', season: '2026-27', team_name: 'Team A', team_division: 'Division 1',
    person_name: 'Alex', role: 'CAPTAIN', latest_kudos: [] };
const scope: PlanningScope = { league: 'CLTTL', season: '2026-27', division: 'Division 1', team_name: 'Team A' };
const address: FixtureAddress = { home_team: 'Team A', away_team: 'Opponent', fixture_date: '20261210' };
const otherAddress: FixtureAddress = { home_team: 'Team A', away_team: 'Other', fixture_date: '20261212' };
const kickoff = Date.parse('2026-12-10T19:00:00Z') / 1000;
const otherKickoff = Date.parse('2026-12-12T19:00:00Z') / 1000;
const plan = (overrides: Partial<SavedPlan> = {}): SavedPlan => ({ ...address, stored_match_date_time: kickoff, version: 4,
    availability_requested: true, players_availability: { Alex: true }, match_lineup: ['Alex'], ...overrides });
const match = (date: number, awayTeam = 'Opponent') => ({ homeTeam: 'Team A', awayTeam, venue: 'Sports Hall',
    googleMapsUrl: null, startDateTime: new Date(date * 1000) });
const processor = { getTeamPlayers: vi.fn(), getTeamFixtures: vi.fn() };
let plans: Map<string, SavedPlan>;
const renderPage = () => render(<MemoryRouter><MatchPlanning /></MemoryRouter>);
function setPlans(...items: SavedPlan[]) { plans = new Map(items.map(item => [fixtureAddressKey(item), item])); }
function schedule(...fixtures: ReturnType<typeof match>[]) {
    processor.getTeamFixtures.mockResolvedValue(fixtures);
}

describe('Match Planning maintenance', () => {
    beforeEach(() => {
        vi.clearAllMocks();
        setUnitFixedClockTime('2026-12-08T12:00:00Z');
        mocks.getConfig.mockReturnValue({ active_seasons_data_source: [source] });
        mocks.useAuth.mockReturnValue({ isAuthenticated: true, activeSeasons: [membership], username: 'alex', userId: 'alex' });
        mocks.createProcessor.mockReturnValue(processor);
        processor.getTeamPlayers.mockResolvedValue(['Alex', 'Blair']);
        setPlans(plan());
        schedule(match(kickoff));
        mocks.listPlans.mockImplementation(() => Promise.resolve([...plans.values()]));
        mocks.deletePlan.mockImplementation((_scope: PlanningScope, target: FixtureAddress) => {
            plans.delete(fixtureAddressKey(target));
            return Promise.resolve({ kind: 'deleted' });
        });
    });
    afterEach(() => { setUnitFixedClockTime(undefined); });

    it('patches before showing an acknowledgement with only OK', async () => {
        schedule(match(kickoff + 3600));
        let resolvePatch: (value: { kind: 'saved'; lock: { stored_match_date_time: number; version: number } }) => void = () => undefined;
        const patch = new Promise(resolve => { resolvePatch = resolve; });
        mocks.updateKickoff.mockReturnValue(patch);
        renderPage();
        await waitFor(() => { expect(mocks.updateKickoff).toHaveBeenCalledWith(scope, address,
            { stored_match_date_time: kickoff, version: 4 }, kickoff + 3600); });
        expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
        await act(async () => {
            resolvePatch({ kind: 'saved', lock: { stored_match_date_time: kickoff + 3600, version: 5 } });
            await patch;
        });
        const dialog = await screen.findByRole('dialog', { name: 'Fixture kickoff changed' });
        expect(within(dialog).getAllByRole('button')).toHaveLength(1);
        expect(within(dialog).getByRole('button', { name: 'OK' })).toHaveFocus();
        expect(within(dialog).queryByRole('checkbox')).not.toBeInTheDocument();
    });

    it('reports a failed patch without a success notice', async () => {
        schedule(match(kickoff + 3600));
        mocks.updateKickoff.mockRejectedValue(new Error('network unavailable'));
        renderPage();
        expect(await screen.findByText(/Could not update kickoff\. network unavailable\./i)).toBeInTheDocument();
        expect(screen.queryByRole('dialog', { name: 'Fixture kickoff changed' })).not.toBeInTheDocument();
        expect(mocks.updateKickoff).toHaveBeenCalledTimes(1);
    });

    it.each([
        ['a small kickoff change', [match(kickoff + 3600)]],
        ['a large kickoff change', [match(kickoff + 7201)]],
        ['a missing schedule entry', []],
    ] as const)('skips a past fixture with %s', async (_reason, pastFixtures) => {
        setUnitFixedClockTime('2026-12-11T12:00:00Z');
        schedule(...pastFixtures, match(otherKickoff, 'Other'));
        mocks.updateKickoff.mockRejectedValue(new Error('A past kickoff should not be updated'));
        renderPage();

        expect(await screen.findByRole('button', { name: /Other/ })).toBeVisible();
        expect(screen.getByRole('button', { name: 'Request availability' })).toBeEnabled();
        expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
        expect(mocks.updateKickoff).not.toHaveBeenCalled();
        expect(mocks.deletePlan).not.toHaveBeenCalled();
    });

    it('accepts a conflict snapshot without replaying the kickoff change', async () => {
        schedule(match(kickoff + 3600));
        const fresher = plan({ stored_match_date_time: kickoff + 1800, version: 7 });
        mocks.updateKickoff.mockResolvedValue({ kind: 'conflict', current: fresher });
        renderPage();
        await waitFor(() => { expect(mocks.updateKickoff).toHaveBeenCalledTimes(1); });
        expect(await screen.findByText(/Could not update kickoff\. Someone else changed this fixture/i)).toBeInTheDocument();
        expect(screen.queryByRole('dialog', { name: 'Fixture kickoff changed' })).not.toBeInTheDocument();
        fireEvent.click(screen.getByRole('button', { name: 'Request availability' }));
        fireEvent.click(within(screen.getByRole('dialog', { name: 'Request availability' })).getByRole('button', { name: 'OK' }));
        fireEvent.click(screen.getByRole('checkbox', { name: /Opponent/ }));
        Object.defineProperty(screen.getByRole('status'), 'scrollIntoView', { value: vi.fn() });
        mocks.setRequests.mockResolvedValue(new Map());
        fireEvent.click(screen.getByRole('button', { name: 'Save request' }));
        await waitFor(() => { expect(mocks.setRequests).toHaveBeenCalledWith(scope, [expect.objectContaining({
            expected_version: 7, match_date_time: kickoff + 1800, requested: false,
        })]); });
        expect(mocks.updateKickoff).toHaveBeenCalledTimes(1);
    });

    it('offers removal on an empty successful schedule but not on a rejected schedule', async () => {
        schedule();
        const view = renderPage();
        expect(await screen.findByRole('dialog', { name: 'Remove saved match plan?' })).toBeInTheDocument();
        view.unmount();
        processor.getTeamFixtures.mockRejectedValue(new Error('schedule offline'));
        renderPage();
        expect(await screen.findByText(/league schedule unavailable/i)).toBeInTheDocument();
        expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
        expect(screen.getByRole('button', { name: /Opponent/ })).toBeInTheDocument();
        expect(mocks.deletePlan).not.toHaveBeenCalled();
    });

    it('never runs maintenance for a player', async () => {
        mocks.useAuth.mockReturnValue({ isAuthenticated: true, activeSeasons: [{ ...membership, role: 'PLAYER' }], username: 'alex', userId: 'alex' });
        schedule();
        renderPage();
        expect(await screen.findByRole('button', { name: /Opponent/ })).toBeInTheDocument();
        expect(mocks.updateKickoff).not.toHaveBeenCalled();
        expect(mocks.deletePlan).not.toHaveBeenCalled();
        expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    });

    it('deletes only the confirmed old plan and retains the current same-address schedule and other plan', async () => {
        setPlans(plan(), plan({ ...otherAddress, stored_match_date_time: otherKickoff, version: 9 }));
        schedule(match(kickoff + 7201), match(otherKickoff, 'Other'));
        renderPage();
        const dialog = await screen.findByRole('dialog', { name: 'Remove saved match plan?' });
        expect(within(dialog).getByRole('button', { name: 'Cancel' })).toHaveFocus();
        expect(mocks.deletePlan).not.toHaveBeenCalled();
        fireEvent.click(within(dialog).getByRole('button', { name: 'Remove' }));
        await waitFor(() => { expect(mocks.deletePlan).toHaveBeenCalledWith(scope, address, { stored_match_date_time: kickoff, version: 4 }); });
        await waitFor(() => { expect(screen.queryByRole('dialog')).not.toBeInTheDocument(); });
        expect(screen.getByRole('button', { name: /Opponent/ })).toBeInTheDocument();
        expect(screen.getByRole('button', { name: /Other/ })).toHaveTextContent('Alex');
        expect(plans.has(fixtureAddressKey(otherAddress))).toBe(true);
    });

    it('does not replay a conflicted removal and requires a new confirmation with the refreshed lock', async () => {
        schedule();
        const fresh = plan({ version: 8 });
        mocks.deletePlan.mockImplementationOnce(() => {
            setPlans(fresh);
            return Promise.resolve({ kind: 'conflict', current: fresh });
        });
        const view = renderPage();
        fireEvent.click(within(await screen.findByRole('dialog', { name: 'Remove saved match plan?' })).getByRole('button', { name: 'Remove' }));
        await waitFor(() => { expect(mocks.deletePlan).toHaveBeenCalledTimes(1); });
        await waitFor(() => { expect(screen.queryByRole('dialog')).not.toBeInTheDocument(); });
        expect(mocks.deletePlan).toHaveBeenCalledWith(scope, address, { stored_match_date_time: kickoff, version: 4 });
        view.unmount();
        renderPage();
        const freshDialog = await screen.findByRole('dialog', { name: 'Remove saved match plan?' });
        expect(mocks.deletePlan).toHaveBeenCalledTimes(1);
        fireEvent.click(within(freshDialog).getByRole('button', { name: 'Remove' }));
        await waitFor(() => { expect(mocks.deletePlan).toHaveBeenLastCalledWith(scope, address,
            { stored_match_date_time: kickoff, version: 8 }); });
    });

    it('keeps a cancelled missing plan actionable in both roles and offers it on reopening', async () => {
        schedule();
        const view = renderPage();
        fireEvent.click(within(await screen.findByRole('dialog', { name: 'Remove saved match plan?' })).getByRole('button', { name: 'Cancel' }));
        fireEvent.click(screen.getByRole('button', { name: 'Request availability' }));
        fireEvent.click(within(screen.getByRole('dialog', { name: 'Request availability' })).getByRole('button', { name: 'OK' }));
        expect(screen.getByRole('checkbox', { name: /Opponent/ })).toBeChecked();
        fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));
        fireEvent.click(screen.getByRole('button', { name: 'As Player' }));
        fireEvent.click(screen.getByRole('button', { name: /Opponent/ }));
        expect(screen.getByRole('radio', { name: 'Available' })).toBeChecked();
        fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));
        fireEvent.click(screen.getByRole('button', { name: 'As Captain' }));
        expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
        expect(mocks.deletePlan).not.toHaveBeenCalled();
        view.unmount();
        renderPage();
        expect(await screen.findByRole('dialog', { name: 'Remove saved match plan?' })).toBeInTheDocument();
    });

    it('removes the old dated address across midnight and stops offering if the original fixture returns', async () => {
        const oldTime = Date.parse('2026-12-10T23:30:00Z') / 1000;
        setPlans(plan({ stored_match_date_time: oldTime }));
        schedule(match(oldTime + 1800));
        const view = renderPage();
        fireEvent.click(within(await screen.findByRole('dialog', { name: 'Remove saved match plan?' })).getByRole('button', { name: 'Cancel' }));
        view.unmount();
        schedule(match(oldTime));
        const returned = renderPage();
        expect(await screen.findByRole('button', { name: /Opponent/ })).toBeInTheDocument();
        expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
        returned.unmount();
        schedule(match(oldTime + 1800));
        renderPage();
        fireEvent.click(within(await screen.findByRole('dialog', { name: 'Remove saved match plan?' })).getByRole('button', { name: 'Remove' }));
        await waitFor(() => { expect(mocks.deletePlan).toHaveBeenCalledWith(scope, address, { stored_match_date_time: oldTime, version: 4 }); });
        expect(screen.getByRole('button', { name: /Opponent/ })).toBeInTheDocument();
    });
});
