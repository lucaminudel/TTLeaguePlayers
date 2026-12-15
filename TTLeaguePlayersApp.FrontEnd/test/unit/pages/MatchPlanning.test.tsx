import type { ReactNode } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import App from '../../../src/App';
import { MatchPlanning } from '../../../src/pages/MatchPlanning';
import { LineupForm } from '../../../src/components/ui/MatchPlanningForms';
import { joinPlanningFixtures } from '../../../src/service/match-planning/matchPlanningFixtures';
import { fixtureAddressKey } from '../../../src/api/matchPlanningApi';
import type { FixtureAddress, PlanningScope, ReplyChange, RequestChange, SavedPlan } from '../../../src/api/matchPlanningApi';
import { setUnitFixedClockTime } from '../TestClockUtils';

const mocks = vi.hoisted(() => ({
    useAuth: vi.fn(), getConfig: vi.fn(), createProcessor: vi.fn(),
    listPlans: vi.fn(), setRequests: vi.fn(), setReplies: vi.fn(), setLineup: vi.fn(),
    updateKickoff: vi.fn(), deletePlan: vi.fn(), submitFrontendEvent: vi.fn().mockResolvedValue(undefined),
}));
vi.mock('../../../src/hooks/useAuth', () => ({ useAuth: mocks.useAuth }));
vi.mock('../../../src/contexts/AuthContext', () => ({ AuthProvider: ({ children }: { children: ReactNode }) => children }));
vi.mock('../../../src/config/environment', () => ({ getConfig: mocks.getConfig }));
vi.mock('../../../src/service/league-season-processors/ActiveSeasonProcessorFactory', () => ({ createActiveSeasonProcessor: mocks.createProcessor }));
vi.mock('../../../src/service/frontend-diagnostics/FrontendEventQueue', () => ({ submitFrontendEvent: mocks.submitFrontendEvent }));
vi.mock('../../../src/api/matchPlanningApi', async (importOriginal) => ({
    ...await importOriginal<typeof import('../../../src/api/matchPlanningApi')>(),
    matchPlanningApi: {
        listPlans: mocks.listPlans, setRequests: mocks.setRequests, setReplies: mocks.setReplies,
        setLineup: mocks.setLineup, updateKickoff: mocks.updateKickoff, deletePlan: mocks.deletePlan,
    },
}));
vi.mock('../../../src/components/layout/MobileLayout', () => ({ MobileLayout: ({ children }: { children: ReactNode }) => <main>{children}</main> }));

const start = Date.parse('2026-09-01T00:00:00Z') / 1000;
const end = Date.parse('2027-05-01T00:00:00Z') / 1000;
const source = { league: 'CLTTL', season: '2026-27', custom_processor: 'CLTTLActiveSeason2026Processor',
    custom_club_processor: 'CLTTLManagedClub2026Processor', registrations_start_date: start, ratings_end_date: end,
    division_fixtures: [], division_players: [], club_teams: [] };
const membership = { league: 'CLTTL', season: '2026-27', team_name: 'Team A', team_division: 'Division 1',
    person_name: 'Alex', role: 'CAPTAIN', latest_kudos: [] };
const matches = [10, 12, 15].map(day => ({
    homeTeam: 'Team A', awayTeam: `Opponent ${String(day)}`, venue: 'Sports Hall',
    googleMapsUrl: day === 10 ? 'https://maps.example.test/sports-hall' : null,
    startDateTime: new Date(`2026-12-${String(day)}T19:00:00Z`),
}));
const processor = { getTeamPlayers: vi.fn().mockResolvedValue(['Alex', 'Blair', 'Casey']), getTeamFixtures: vi.fn().mockResolvedValue(matches) };
const scope: PlanningScope = { league: 'CLTTL', season: '2026-27', division: 'Division 1', team_name: 'Team A' };
const requestAvailabilityPreferenceKey = 'hide_modal_match-planning-request-availability_alex';
let plans: Map<string, SavedPlan>;
const clipboardDescriptor = Object.getOwnPropertyDescriptor(navigator, 'clipboard');
function stored(address: FixtureAddress, kickoff: number): SavedPlan {
    return plans.get(fixtureAddressKey(address)) ?? { home_team: address.home_team, away_team: address.away_team, fixture_date: address.fixture_date, stored_match_date_time: kickoff, version: 0,
        availability_requested: false, players_availability: {}, match_lineup: null };
}
function setupGateway() {
    plans = new Map();
    mocks.listPlans.mockImplementation(() => Promise.resolve([...plans.values()]));
    mocks.setRequests.mockImplementation((_scope: PlanningScope, entries: RequestChange[]) => Promise.resolve(new Map(entries.map(entry => {
        const prior = stored(entry, entry.match_date_time);
        const next = { ...prior, version: prior.version + 1, availability_requested: entry.requested };
        plans.set(fixtureAddressKey(entry), next);
        return [fixtureAddressKey(entry), { kind: 'saved', lock: { stored_match_date_time: next.stored_match_date_time, version: next.version } }];
    }))));
    mocks.setReplies.mockImplementation((_scope: PlanningScope, name: string, entries: ReplyChange[]) => Promise.resolve(new Map(entries.map(entry => {
        const prior = stored(entry, entry.match_date_time);
        const next = { ...prior, version: prior.version + 1, players_availability: { ...prior.players_availability, [name]: entry.availability } };
        plans.set(fixtureAddressKey(entry), next);
        return [fixtureAddressKey(entry), { kind: 'saved', lock: { stored_match_date_time: next.stored_match_date_time, version: next.version } }];
    }))));
    mocks.setLineup.mockImplementation((_scope: PlanningScope, address: FixtureAddress, lock: { match_date_time: number }, names: string[]) => {
        const prior = stored(address, lock.match_date_time);
        const next = { ...prior, version: prior.version + 1, match_lineup: names.length ? names : null };
        plans.set(fixtureAddressKey(address), next);
        return Promise.resolve({ kind: 'saved', lock: { stored_match_date_time: next.stored_match_date_time, version: next.version } });
    });
}
const renderPage = () => render(<MemoryRouter initialEntries={['/match-planning']}><MatchPlanning /></MemoryRouter>);

describe('Match Planning', () => {
    const scrollIntoView = vi.fn();
    const originalScrollIntoView = Object.getOwnPropertyDescriptor(Element.prototype, 'scrollIntoView');

    beforeEach(() => {
        vi.clearAllMocks();
        Object.defineProperty(Element.prototype, 'scrollIntoView', { configurable: true, value: scrollIntoView });
        setUnitFixedClockTime('2026-12-08T12:00:00Z');
        mocks.getConfig.mockReturnValue({ active_seasons_data_source: [source] });
        mocks.useAuth.mockReturnValue({ isAuthenticated: true, activeSeasons: [membership], username: 'alex', userId: 'alex' });
        mocks.createProcessor.mockReturnValue(processor);
        setupGateway();
    });
    afterEach(() => {
        localStorage.removeItem(requestAvailabilityPreferenceKey);
        setUnitFixedClockTime(undefined);
        if (originalScrollIntoView) Object.defineProperty(Element.prototype, 'scrollIntoView', originalScrollIntoView);
        else Reflect.deleteProperty(Element.prototype, 'scrollIntoView');
        if (clipboardDescriptor) Object.defineProperty(navigator, 'clipboard', clipboardDescriptor);
        else Reflect.deleteProperty(navigator, 'clipboard');
        vi.restoreAllMocks();
        vi.unstubAllGlobals();
    });

    it('does not read team data when there is no eligible membership', () => {
        mocks.useAuth.mockReturnValue({ isAuthenticated: true, activeSeasons: [], username: 'alex', userId: 'alex' });
        renderPage();
        expect(screen.getByText(/no active team memberships/i)).toBeInTheDocument();
        expect(mocks.createProcessor).not.toHaveBeenCalled();
        expect(mocks.listPlans).not.toHaveBeenCalled();
    });

    it('shows the shared error message and retry guidance when saved plans cannot be loaded', async () => {
        mocks.listPlans.mockRejectedValueOnce(new Error('Connection error'));
        renderPage();

        const alert = await screen.findByRole('alert');
        const message = within(alert).getByText('Couldn’t load the saved match plans. Connection error. Please try again later.');
        expect(message.closest('.error-message')).toBeInTheDocument();
        expect(within(alert).queryByRole('link', { name: 'contact us' })).not.toBeInTheDocument();
        expect(screen.queryByRole('button', { name: 'Reload team planning' })).not.toBeInTheDocument();
        expect(screen.getByRole('button', { name: 'Request availability' })).toBeDisabled();
    });

    it('asks the user to refresh when the automatic save verification fails', async () => {
        renderPage();
        fireEvent.click(await screen.findByRole('button', { name: 'Request availability' }));
        fireEvent.click(within(screen.getByRole('dialog', { name: 'Request availability' })).getByRole('button', { name: 'OK' }));
        fireEvent.click(screen.getByRole('button', { name: 'Next match' }));
        mocks.setRequests.mockRejectedValueOnce(new Error('Response lost'));
        mocks.listPlans.mockRejectedValueOnce(new Error('Connection error'));
        const saveRequest = screen.getByRole('button', { name: 'Save request' });
        fireEvent.click(saveRequest);

        const alert = await screen.findByRole('alert');
        const message = within(alert).getByText(/Refresh the page to check what was saved\. Any unsaved changes will be lost\./);
        await waitFor(() => { expect(message).toHaveFocus(); });
        expect(within(alert).queryByRole('button')).not.toBeInTheDocument();
        expect(saveRequest).toBeDisabled();
        expect(mocks.listPlans).toHaveBeenCalledTimes(2);
    });

    it('returns to the protected hash route after signing in', async () => {
        const clearAuthError = vi.fn();
        const signedIn = { isAuthenticated: true, activeSeasons: [membership], username: 'alex', userId: 'alex', clearAuthError };
        const signIn = vi.fn(() => {
            mocks.useAuth.mockReturnValue(signedIn);
            return Promise.resolve({ seasons: [membership], clubs: [] });
        });
        mocks.useAuth.mockReturnValue({ isAuthenticated: false, activeSeasons: [], clearAuthError, signIn });
        window.history.replaceState(null, '', '/#/match-planning');
        const view = render(<App />);
        try {
            await screen.findByRole('heading', { name: 'Log In' });
            expect(new URLSearchParams(window.location.hash.split('?')[1]).get('returnUrl')).toBe('/match-planning');
            expect(mocks.listPlans).not.toHaveBeenCalled();
            fireEvent.change(screen.getByLabelText('Email'), { target: { value: 'alex@example.test' } });
            fireEvent.change(screen.getByLabelText('Password'), { target: { value: 'password' } });
            fireEvent.click(screen.getByRole('button', { name: 'Sign In' }));
            await screen.findByRole('button', { name: 'As Captain' });
            expect(window.location.hash).toBe('#/match-planning');
        } finally {
            view.unmount();
            window.history.replaceState(null, '', '/');
        }
    });

    it.each([start, end])('includes an eligible membership at window boundary %s', async boundary => {
        setUnitFixedClockTime(new Date(boundary * 1000).toISOString());
        renderPage();
        await waitFor(() => { expect(mocks.listPlans).toHaveBeenCalledWith(scope); });
        expect(await screen.findByRole('heading', { name: 'Team A' })).toBeInTheDocument();
        expect(mocks.createProcessor).toHaveBeenCalledWith(source.custom_processor, source, 'Division 1', 'Team A', expect.anything());
    });

    it('chooses a team and returns to the team list using the Kudos Standings buttons', async () => {
        mocks.useAuth.mockReturnValue({ isAuthenticated: true, activeSeasons: [membership,
            { ...membership, team_name: 'Team B', team_division: 'Division 2' }], username: 'alex', userId: 'alex' });
        renderPage();
        const first = screen.getByRole('button', { name: 'Team A CLTTL - 2026-27' });
        const second = screen.getByRole('button', { name: 'Team B CLTTL - 2026-27' });
        expect(first).toHaveAttribute('aria-expanded', 'false');
        expect(second).toHaveAttribute('aria-expanded', 'false');
        expect(mocks.listPlans).not.toHaveBeenCalled();
        expect(mocks.createProcessor).not.toHaveBeenCalled();
        fireEvent.click(second);
        await waitFor(() => { expect(mocks.listPlans).toHaveBeenCalledWith({ ...scope, team_name: 'Team B', division: 'Division 2' }); });
        const selectedSecond = screen.getByRole('button', { name: 'Team B CLTTL - 2026-27' });
        expect(selectedSecond).toHaveAttribute('aria-expanded', 'true');
        expect(screen.queryByRole('button', { name: 'Team A CLTTL - 2026-27' })).not.toBeInTheDocument();
        fireEvent.click(selectedSecond);
        expect(screen.getByRole('button', { name: 'Team B CLTTL - 2026-27' })).toHaveFocus();
        expect(screen.queryByRole('button', { name: 'As Captain' })).not.toBeInTheDocument();
        fireEvent.click(screen.getByRole('button', { name: 'Team A CLTTL - 2026-27' }));
        await waitFor(() => { expect(mocks.listPlans).toHaveBeenCalledWith(scope); });
        const availability = await screen.findByRole('heading', { name: 'Availability' });
        expect(screen.getAllByText('Team A', { exact: true })).toHaveLength(1);
        expect(availability).toHaveFocus();
        fireEvent.click(screen.getByRole('button', { name: /Opponent 10/ }));
        expect(screen.queryByRole('heading', { name: 'Match Planning' })).not.toBeInTheDocument();
        expect(screen.queryByRole('button', { name: 'Team A CLTTL - 2026-27' })).not.toBeInTheDocument();
        expect(screen.getByRole('heading', { name: 'Team availability' })).toBeInTheDocument();
        expect(document.title).toBe('Match Planning');
        const pickLineup = screen.getByRole('button', { name: 'Pick lineup' });
        const teamAvailabilityFooter = pickLineup.closest('.sticky');
        expect(teamAvailabilityFooter).toHaveClass('bottom-0');
        expect(teamAvailabilityFooter).toContainElement(screen.getByRole('button', { name: 'Done' }));
        fireEvent.click(pickLineup);
        expect(screen.getByRole('heading', { name: 'Pick lineup' })).toBeInTheDocument();
        expect(screen.queryByRole('heading', { name: 'Match Planning' })).not.toBeInTheDocument();
        expect(screen.queryByRole('button', { name: 'Team A CLTTL - 2026-27' })).not.toBeInTheDocument();
        expect(screen.queryByRole('group', { name: 'Planning view' })).not.toBeInTheDocument();
        fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));
        fireEvent.click(screen.getByRole('button', { name: 'Done' }));
        expect(screen.getByRole('heading', { name: 'Match Planning' })).toBeInTheDocument();
        expect(availability).not.toBeInTheDocument();
        expect(screen.getByRole('heading', { name: 'Availability' })).toHaveFocus();
        fireEvent.click(screen.getByRole('button', { name: 'Request availability' }));
        fireEvent.click(within(screen.getByRole('dialog', { name: 'Request availability' })).getByRole('button', { name: 'OK' }));
        expect(screen.getByRole('heading', { name: 'Request availability' })).toHaveFocus();
        expect(screen.queryByRole('heading', { name: 'Match Planning' })).not.toBeInTheDocument();
        expect(screen.queryByRole('button', { name: 'Team A CLTTL - 2026-27' })).not.toBeInTheDocument();
        expect(screen.queryByRole('group', { name: 'Planning view' })).not.toBeInTheDocument();
        expect(screen.getByText('Team A', { exact: true })).toBeInTheDocument();
        fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));
        const selectedFirst = screen.getByRole('button', { name: 'Team A CLTTL - 2026-27' });
        expect(selectedFirst).toHaveAttribute('aria-expanded', 'true');
        fireEvent.click(selectedFirst);
        expect(screen.getByRole('button', { name: 'Team A CLTTL - 2026-27' })).toHaveFocus();
        expect(screen.getByRole('button', { name: 'Team A CLTTL - 2026-27' })).toHaveAttribute('aria-expanded', 'false');
        expect(screen.queryByRole('button', { name: 'As Captain' })).not.toBeInTheDocument();
    });

    it('shows the availability guidance until the captain opts out, then remembers the choice on reopen', async () => {
        const page = renderPage();
        const request = await screen.findByRole('button', { name: 'Request availability' });
        expect(screen.queryByRole('dialog', { name: 'Request availability' })).not.toBeInTheDocument();
        fireEvent.click(request);
        const dialog = within(screen.getByRole('dialog', { name: 'Request availability' }));
        expect(dialog.getByText('Invite your teammates (click the related menu item) so that they can reply to your request.')).toBeVisible();
        expect(dialog.getByText('Let them know via the usual team communication channel.')).toBeVisible();
        expect(screen.queryByRole('button', { name: 'Save request' })).not.toBeInTheDocument();
        expect(dialog.getByRole('checkbox', { name: "Don't show this message again" })).not.toBeChecked();
        const ok = dialog.getByRole('button', { name: 'OK' });
        expect(ok).toHaveFocus();
        fireEvent.click(ok);
        expect(screen.queryByRole('dialog', { name: 'Request availability' })).not.toBeInTheDocument();
        expect(screen.getByRole('button', { name: 'Save request' })).toBeVisible();

        fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));
        fireEvent.click(screen.getByRole('button', { name: 'Request availability' }));
        const repeated = within(screen.getByRole('dialog', { name: 'Request availability' }));
        fireEvent.click(repeated.getByRole('checkbox', { name: "Don't show this message again" }));
        fireEvent.click(repeated.getByRole('button', { name: 'OK' }));
        expect(screen.getByRole('button', { name: 'Save request' })).toBeVisible();
        expect(localStorage.getItem(requestAvailabilityPreferenceKey)).toBe('true');

        page.unmount();
        renderPage();
        fireEvent.click(await screen.findByRole('button', { name: 'Request availability' }));
        expect(screen.queryByRole('dialog', { name: 'Request availability' })).not.toBeInTheDocument();
        expect(screen.getByRole('button', { name: 'Save request' })).toBeVisible();
    });

    it('carries requests, replies and an ordered lineup through captain and player views', async () => {
        const writeText = vi.fn().mockRejectedValue(new Error('clipboard unavailable'));
        Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText } });
        renderPage();
        const request = await screen.findByRole('button', { name: 'Request availability' });
        expect(request).toHaveClass('w-full', 'justify-center');
        fireEvent.click(request);
        fireEvent.click(within(screen.getByRole('dialog', { name: 'Request availability' })).getByRole('button', { name: 'OK' }));
        expect(screen.getByRole('heading', { name: 'Request availability' })).toHaveFocus();
        const fixtureChoices = screen.getByRole('group', { name: 'Choose fixtures' });
        expect(within(fixtureChoices).getByText('Thu 10 Dec · 19:00 · Home · Sports Hall')).toBeInTheDocument();
        expect(within(fixtureChoices).getByText('vs Opponent 10')).toBeInTheDocument();
        const copyRequest = screen.getByRole('checkbox', { name: /copy request message/i });
        const requestFooter = copyRequest.closest('.sticky');
        expect(requestFooter).toContainElement(screen.getByRole('button', { name: 'Cancel' }));
        expect(requestFooter).toContainElement(screen.getByRole('button', { name: 'Save request' }));
        expect(copyRequest).toBeDisabled();
        fireEvent.click(screen.getByRole('button', { name: 'Next 3' }));
        expect(copyRequest).toBeEnabled();
        fireEvent.click(copyRequest);
        fireEvent.click(screen.getByRole('button', { name: 'Save request' }));
        const copy = await screen.findByLabelText('Message to copy');
        expect(copy).toHaveFocus();
        expect((copy as HTMLTextAreaElement).value).toContain('/#/match-planning');
        expect(writeText).toHaveBeenCalledTimes(1);
        expect(mocks.setRequests).toHaveBeenCalledWith(scope, expect.arrayContaining([
            expect.objectContaining({ away_team: 'Opponent 10', expected_version: null, requested: true }),
        ]));
        fireEvent.click(screen.getByRole('button', { name: 'Done' }));

        fireEvent.click(screen.getByRole('button', { name: 'Request availability' }));
        fireEvent.click(within(screen.getByRole('dialog', { name: 'Request availability' })).getByRole('button', { name: 'OK' }));
        fireEvent.click(screen.getByRole('button', { name: 'Next match' }));
        fireEvent.click(screen.getByRole('button', { name: 'Save request' }));
        await waitFor(() => { expect(mocks.setRequests).toHaveBeenCalledTimes(2); });
        expect(mocks.setRequests.mock.calls[1][1]).toEqual(expect.arrayContaining([
            expect.objectContaining({ away_team: 'Opponent 12', expected_version: 1, requested: false }),
            expect.objectContaining({ away_team: 'Opponent 15', expected_version: 1, requested: false }),
        ]));
        await screen.findByRole('button', { name: 'Request availability' });
        fireEvent.click(screen.getByRole('button', { name: 'Request availability' }));
        fireEvent.click(within(screen.getByRole('dialog', { name: 'Request availability' })).getByRole('button', { name: 'OK' }));
        fireEvent.click(screen.getByRole('button', { name: 'All' }));
        fireEvent.click(screen.getByRole('button', { name: 'Save request' }));
        await screen.findByRole('button', { name: 'Request availability' });
        const roles = screen.getByRole('group', { name: 'Planning view' });
        expect(roles).toHaveClass('grid', 'grid-cols-2');
        const captain = within(roles).getByRole('button', { name: 'As Captain', pressed: true });
        const player = within(roles).getByRole('button', { name: 'As Player', pressed: false });
        expect(captain).toHaveClass('font-bold', 'aria-pressed:border-white');
        expect(player).toHaveClass('font-bold', 'aria-pressed:border-white');
        fireEvent.click(player);
        expect(player).toHaveAttribute('aria-pressed', 'true');
        expect(captain).toHaveAttribute('aria-pressed', 'false');
        const reply = await screen.findByRole('button', { name: 'Reply to 3 fixtures' });
        expect(reply).toHaveClass('w-full', 'justify-center');
        fireEvent.click(reply);
        expect(screen.getByRole('heading', { name: 'Your availability' })).toHaveFocus();
        const first = screen.getByRole('group', { name: /Your availability.*Opponent 10/i });
        const second = screen.getByRole('group', { name: /Your availability.*Opponent 12/i });
        fireEvent.click(within(first).getByRole('radio', { name: 'Available' }));
        fireEvent.click(within(second).getByRole('radio', { name: 'Can’t play' }));
        fireEvent.click(screen.getByRole('button', { name: 'Confirm' }));
        await screen.findByRole('button', { name: 'Reply to 1 fixture' });
        expect(mocks.setReplies).toHaveBeenCalledWith(scope, 'Alex', expect.arrayContaining([
            expect.objectContaining({ away_team: 'Opponent 10', expected_version: 1, availability: true }),
            expect.objectContaining({ away_team: 'Opponent 12', expected_version: 3, availability: false }),
        ]));
        fireEvent.click(screen.getByRole('button', { name: /Opponent 15/ }));
        fireEvent.click(screen.getByRole('radio', { name: 'Available' }));
        fireEvent.click(screen.getByRole('button', { name: 'Confirm' }));
        await screen.findByRole('button', { name: 'No replies due' });
        fireEvent.click(screen.getByRole('button', { name: 'As Captain' }));
        fireEvent.click(screen.getByRole('button', { name: /Opponent 10/ }));
        const fixtureHeading = screen.getByRole('heading', { name: 'Thu 10 Dec · 19:00 · Home · Sports Hall' });
        expect(fixtureHeading).toHaveFocus();
        expect(screen.queryByRole('link', { name: 'Venue map' })).not.toBeInTheDocument();
        expect(screen.getByText('vs Opponent 10', { exact: true })).toBeInTheDocument();
        expect(screen.getByText('1 available · 2 short')).toBeInTheDocument();
        expect(screen.queryByRole('group', { name: 'Planning view' })).not.toBeInTheDocument();
        const table = screen.getByRole('table', { name: 'Published lineup selections this season' });
        expect(within(table).getByRole('columnheader', { name: 'Home' })).toBeInTheDocument();
        expect(within(table).getAllByRole('cell', { name: 'No reply' })).toHaveLength(2);
        expect(within(table).getByRole('rowheader', { name: 'Alex' })).not.toHaveClass('text-[#a9ebc6]');
        fireEvent.click(screen.getByRole('button', { name: 'Pick lineup' }));
        expect(screen.getByRole('heading', { name: 'Thu 10 Dec · 19:00 · Home · Sports Hall' })).toHaveFocus();
        expect(screen.getByRole('group', { name: '0 selected · 3 needed' })).toBeInTheDocument();
        expect(screen.getByRole('button', { name: 'Publish lineup' })).toBeDisabled();
        fireEvent.click(screen.getByRole('checkbox', { name: /Blair/ }));
        fireEvent.click(screen.getByRole('checkbox', { name: /Alex/ }));
        expect(screen.getByRole('group', { name: '2 selected · 3 needed' })).toBeInTheDocument();
        expect(screen.getByText('Blair', { exact: true })).toHaveClass('text-[#ffe0a0]');
        expect(screen.getByText('Alex', { exact: true })).toHaveClass('text-[#a9ebc6]');
        fireEvent.click(screen.getByRole('button', { name: 'Publish lineup' }));
        const editLineup = await screen.findByRole('button', { name: 'Edit lineup' });
        expect(editLineup).toHaveClass('w-full');
        expect(screen.getByText('Blair, Alex', { exact: true })).toBeInTheDocument();
        const publishedTable = within(screen.getByRole('table'));
        expect(publishedTable.getByRole('rowheader', { name: 'Alex' })).toHaveClass('text-[#a9ebc6]');
        for (const name of ['Alex', 'Blair', 'Casey']) {
            const row = within(publishedTable.getByRole('row', { name: new RegExp(`^${name} `) }));
            expect(row.getAllByRole('cell').slice(1).map(cell => cell.textContent))
                .toEqual(name === 'Casey' ? ['0', '0', '0'] : ['1', '1', '0']);
        }
        expect(mocks.setLineup).toHaveBeenCalledWith(scope, expect.objectContaining({ away_team: 'Opponent 10' }),
            expect.objectContaining({ expected_version: 2 }), ['Blair', 'Alex']);
        fireEvent.click(screen.getByRole('button', { name: 'Done' }));
        fireEvent.click(screen.getByRole('button', { name: 'As Player' }));
        const published = screen.getByRole('button', { name: /Opponent 10/ });
        expect(published).toHaveTextContent('Blair');
        expect(published).toHaveTextContent('1 available (you) · 2 short');
        const pendingMarker = within(published).getByRole('img', { name: 'No reply' });
        expect(pendingMarker).toHaveTextContent('*');
        expect(pendingMarker).toHaveClass('text-[#ffe0a0]');
        expect(within(published).getAllByRole('img')).toHaveLength(1);
        fireEvent.click(published);
        expect(screen.getByRole('heading', { name: 'Your availability' })).toHaveFocus();
        expect(screen.getByRole('heading', { name: 'Thu 10 Dec · 19:00 · Home · Sports Hall' })).toBeInTheDocument();
        expect(screen.queryByRole('heading', { name: 'Match Planning' })).not.toBeInTheDocument();
        expect(screen.queryByRole('group', { name: 'Planning view' })).not.toBeInTheDocument();
        expect(screen.getByText('Available players')).toBeInTheDocument();
        expect(screen.getByText('Blair, Alex', { exact: true })).toBeInTheDocument();
        expect(screen.getByRole('radio', { name: 'Available' })).toBeChecked();
        expect(screen.getByRole('button', { name: 'Confirm' })).toBeDisabled();
        fireEvent.click(screen.getByRole('radio', { name: 'Can’t play' }));
        expect(screen.getByRole('alert')).toHaveTextContent(/inform the captain/i);
        fireEvent.click(screen.getByRole('button', { name: 'Confirm' }));
        const updated = await screen.findByRole('button', { name: /Opponent 10/ });
        expect(writeText).toHaveBeenCalledTimes(1);
        const declinedMarker = within(updated).getByRole('img', { name: 'Can’t play' });
        expect(declinedMarker).toHaveTextContent('*');
        expect(declinedMarker).toHaveClass('text-[#ff5667]');
        expect(updated).not.toHaveTextContent(/No reply|Can’t play/);
        fireEvent.click(screen.getByRole('button', { name: 'As Captain' }));
        fireEvent.click(screen.getByRole('button', { name: /Opponent 10/ }));
        fireEvent.click(screen.getByRole('button', { name: 'Edit lineup' }));
        expect(screen.getByRole('heading', { name: 'Edit lineup' })).toBeInTheDocument();
        expect(screen.getByRole('checkbox', { name: /Alex/ })).toBeChecked();
        expect(screen.getByText('Alex', { exact: true })).toHaveClass('text-[#ffb7c3]');
        expect(screen.getByText(/Marked Can’t play: Alex/)).toBeInTheDocument();
        fireEvent.click(screen.getByRole('checkbox', { name: /Alex/ }));
        fireEvent.click(screen.getByRole('checkbox', { name: /Blair/ }));
        fireEvent.click(screen.getByRole('button', { name: 'Remove lineup' }));
        await screen.findByRole('button', { name: 'Pick lineup' });
        expect(screen.getByText('Lineup missing', { exact: true })).toBeInTheDocument();
        const alexRow = within(screen.getByRole('row', { name: /^Alex / }));
        expect(alexRow.getAllByRole('cell').map(cell => cell.textContent)).toEqual(['Can’t play', '0', '0', '0']);
        expect(mocks.setLineup).toHaveBeenLastCalledWith(scope, expect.objectContaining({ away_team: 'Opponent 10' }),
            expect.objectContaining({ expected_version: 4 }), []);
        const savedFixture = [...plans.values()].find(plan => plan.away_team === 'Opponent 10');
        expect(savedFixture).toMatchObject({ availability_requested: true, players_availability: { Alex: false }, match_lineup: null });
    });

    it.each([true, false])('copies an availability request only if a new request was saved (%s)', async created => {
        const oldRequest = { home_team: 'Team A', away_team: 'Opponent 10', fixture_date: '20261210' };
        plans.set(fixtureAddressKey(oldRequest), { ...stored(oldRequest, matches[0].startDateTime.getTime() / 1000),
            version: 1, availability_requested: true });
        let rejectCopy: (reason: Error) => void = () => undefined;
        const clipboardWrite = new Promise<void>((_resolve, reject) => { rejectCopy = reject; });
        const writeText = vi.fn().mockReturnValue(clipboardWrite);
        Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText } });
        mocks.setRequests.mockImplementationOnce((_scope: PlanningScope, entries: RequestChange[]) => Promise.resolve(new Map(
            entries.map(entry => [fixtureAddressKey(entry), entry.requested === created
                ? { kind: 'saved', lock: { stored_match_date_time: entry.match_date_time, version: 2 } }
                : { kind: 'conflict', current: plans.get(fixtureAddressKey(entry)) ?? null }]),
        )));
        renderPage();
        fireEvent.click(await screen.findByRole('button', { name: 'Request availability' }));
        fireEvent.click(within(screen.getByRole('dialog', { name: 'Request availability' })).getByRole('button', { name: 'OK' }));
        fireEvent.click(screen.getByRole('checkbox', { name: /Opponent 10/ }));
        fireEvent.click(screen.getByRole('checkbox', { name: /Opponent 12/ }));
        fireEvent.click(screen.getByRole('checkbox', { name: /copy request message/i }));
        fireEvent.click(screen.getByRole('button', { name: 'Save request' }));

        const error = await screen.findByText(/Availability requests updated · 1 saved\. 1 failed\./);
        expect(error).toHaveFocus();
        expect(writeText).toHaveBeenCalledTimes(created ? 1 : 0);
        if (created) {
            rejectCopy(new Error('clipboard unavailable'));
            expect(await screen.findByLabelText('Message to copy')).toBeVisible();
            expect(error).toHaveFocus();
        }
        expect(screen.getByRole('heading', { name: 'Request availability' })).toBeVisible();
    });

    it.each(['success', 'failure'] as const)('ignores a late clipboard %s after opening a new request form', async outcome => {
        let finishCopy: () => void = () => undefined;
        const clipboardWrite = new Promise<void>((resolve, reject) => {
            finishCopy = () => {
                if (outcome === 'success') resolve();
                else reject(new Error('clipboard unavailable'));
            };
        });
        const writeText = vi.fn().mockReturnValue(clipboardWrite);
        Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText } });
        renderPage();
        fireEvent.click(await screen.findByRole('button', { name: 'Request availability' }));
        fireEvent.click(within(screen.getByRole('dialog', { name: 'Request availability' })).getByRole('button', { name: 'OK' }));
        fireEvent.click(screen.getByRole('button', { name: 'Next match' }));
        fireEvent.click(screen.getByRole('checkbox', { name: /copy request message/i }));
        fireEvent.click(screen.getByRole('button', { name: 'Save request' }));

        const reopen = await screen.findByRole('button', { name: 'Request availability' });
        expect(writeText).toHaveBeenCalledOnce();
        fireEvent.click(reopen);
        fireEvent.click(within(screen.getByRole('dialog', { name: 'Request availability' })).getByRole('button', { name: 'OK' }));
        expect(screen.getByRole('heading', { name: 'Request availability' })).toBeVisible();
        await act(async () => {
            finishCopy();
            await clipboardWrite.catch(() => undefined);
        });

        expect(screen.queryByText(/Message copied|Copy the selected message manually/)).not.toBeInTheDocument();
        expect(screen.queryByLabelText('Message to copy')).not.toBeInTheDocument();
    });

    it.each(['request', 'reply'] as const)('ignores a pending %s result after leaving Match Planning', async kind => {
        const apiWrite = kind === 'request' ? mocks.setRequests : mocks.setReplies;
        let finishSave: () => void = () => undefined;
        const pendingSave = new Promise<Map<string, never>>(resolve => { finishSave = () => { resolve(new Map<string, never>()); }; });
        apiWrite.mockReturnValueOnce(pendingSave);
        const writeText = vi.fn().mockResolvedValue(undefined);
        Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText } });
        const view = renderPage();
        await screen.findByRole('button', { name: 'Request availability' });
        if (kind === 'request') {
            fireEvent.click(screen.getByRole('button', { name: 'Request availability' }));
            fireEvent.click(within(screen.getByRole('dialog', { name: 'Request availability' })).getByRole('button', { name: 'OK' }));
            fireEvent.click(screen.getByRole('checkbox', { name: /Opponent 10/ }));
            fireEvent.click(screen.getByRole('checkbox', { name: /copy request message/i }));
            fireEvent.click(screen.getByRole('button', { name: 'Save request' }));
        } else {
            fireEvent.click(screen.getByRole('button', { name: 'As Player' }));
            fireEvent.click(screen.getByRole('button', { name: /Opponent 10/ }));
            fireEvent.click(screen.getByRole('radio', { name: 'Available' }));
            fireEvent.click(screen.getByRole('button', { name: 'Confirm' }));
        }
        await waitFor(() => { expect(apiWrite).toHaveBeenCalledOnce(); });
        view.unmount();
        await act(async () => { finishSave(); await pendingSave; });

        expect(writeText).not.toHaveBeenCalled();
        expect(mocks.listPlans).toHaveBeenCalledOnce();
    });

    it.each(['request', 'reply'] as const)('refreshes a conflicted %s and retains the other fixture draft', async (field) => {
        for (const [index, fixture] of matches.slice(0, 2).entries()) {
            const address = { home_team: fixture.homeTeam, away_team: fixture.awayTeam, fixture_date: index === 0 ? '20261210' : '20261212' };
            plans.set(fixtureAddressKey(address), {
                ...stored(address, fixture.startDateTime.getTime() / 1000), version: 1, availability_requested: true,
            });
        }
        const current = { ...[...plans.values()][0], version: 2, players_availability: { Alex: false } };
        const conflict = () => {
            const key = fixtureAddressKey(current);
            plans.set(key, current);
            return Promise.resolve(new Map([[key, { kind: 'conflict', current }]]));
        };
        renderPage();
        await screen.findByRole('button', { name: 'Request availability' });
        if (field === 'request') {
            mocks.setRequests.mockImplementationOnce(conflict);
            fireEvent.click(screen.getByRole('button', { name: 'Request availability' }));
            fireEvent.click(within(screen.getByRole('dialog', { name: 'Request availability' })).getByRole('button', { name: 'OK' }));
            fireEvent.click(screen.getByRole('checkbox', { name: /Opponent 10/ }));
            fireEvent.click(screen.getByRole('checkbox', { name: /Opponent 12/ }));
            fireEvent.click(screen.getByRole('button', { name: 'Save request' }));
            expect(await screen.findByText(/1 failed/)).toHaveFocus();
            expect(screen.getByRole('checkbox', { name: /Opponent 10/ })).toBeChecked();
            expect(screen.getByRole('checkbox', { name: /Opponent 12/ })).not.toBeChecked();
            fireEvent.click(screen.getByRole('button', { name: 'Save request' }));
            await screen.findByRole('button', { name: 'Request availability' });
            expect(mocks.setRequests).toHaveBeenLastCalledWith(scope, [expect.objectContaining({ away_team: 'Opponent 12', requested: false })]);
        } else {
            mocks.setReplies.mockImplementationOnce(conflict);
            fireEvent.click(screen.getByRole('button', { name: 'As Player' }));
            fireEvent.click(screen.getByRole('button', { name: 'Reply to 2 fixtures' }));
            const first = within(screen.getByRole('group', { name: /Your availability.*Opponent 10/i }));
            const second = within(screen.getByRole('group', { name: /Your availability.*Opponent 12/i }));
            fireEvent.click(first.getByRole('radio', { name: 'Available' }));
            fireEvent.click(second.getByRole('radio', { name: 'Available' }));
            fireEvent.click(screen.getByRole('button', { name: 'Confirm' }));
            expect(await screen.findByText(/1 failed/)).toHaveFocus();
            expect(first.getByRole('radio', { name: 'Can’t play' })).toBeChecked();
            expect(second.getByRole('radio', { name: 'Available' })).toBeChecked();
            fireEvent.click(screen.getByRole('button', { name: 'Confirm' }));
            await screen.findByRole('button', { name: 'No replies due' });
            expect(mocks.setReplies).toHaveBeenLastCalledWith(scope, 'Alex', [expect.objectContaining({ away_team: 'Opponent 12', availability: true })]);
        }
    });

    it('shows warnings only for selected players without a reply and allows one to three selections', async () => {
        const address = { home_team: 'Team A', away_team: 'Opponent 10', fixture_date: '20261210' };
        plans.set(fixtureAddressKey(address), { ...stored(address, matches[0].startDateTime.getTime() / 1000),
            version: 1, players_availability: { Alex: true, Blair: false } });
        processor.getTeamPlayers.mockResolvedValueOnce(['Alex', 'Blair', 'Casey', 'Drew']);
        renderPage();
        fireEvent.click(await screen.findByRole('button', { name: /Opponent 10/ }));
        fireEvent.click(screen.getByRole('button', { name: 'Pick lineup' }));
        const publish = screen.getByRole('button', { name: 'Publish lineup' });
        expect(publish).toBeDisabled();
        fireEvent.click(screen.getByRole('checkbox', { name: /Alex/ }));
        expect(publish).toBeEnabled();
        expect(screen.queryByText(/No reply yet:/)).not.toBeInTheDocument();
        fireEvent.click(screen.getByRole('checkbox', { name: /Blair/ }));
        fireEvent.click(screen.getByRole('checkbox', { name: /Casey/ }));
        expect(publish).toBeEnabled();
        expect(screen.getByText(/No reply yet: Casey\./)).toBeVisible();
        fireEvent.click(screen.getByRole('checkbox', { name: /Drew/ }));
        expect(publish).toBeDisabled();
    });

    it('locks lineup submission while disabled or saving and keeps the draft when no save report is returned', async () => {
        const [fixture] = joinPlanningFixtures(matches.slice(0, 1), new Map());
        const roster = ['Alex'];
        let finishSave: () => void = () => undefined;
        const pendingSave = new Promise<undefined>(resolve => { finishSave = () => { resolve(undefined); }; });
        const onSave = vi.fn().mockReturnValue(pendingSave);
        const onCancel = vi.fn();
        const view = render(<LineupForm fixture={fixture} roster={roster} disabled onCancel={onCancel} onSave={onSave} />);
        const publish = screen.getByRole('button', { name: 'Publish lineup' });
        const form = publish.closest('form');
        if (!form) throw new Error('The lineup submit button must be inside its form');
        fireEvent.click(screen.getByRole('checkbox', { name: /Alex/ }));
        expect(publish).toBeDisabled();
        fireEvent.submit(form);
        expect(onSave).not.toHaveBeenCalled();

        view.rerender(<LineupForm fixture={fixture} roster={roster} disabled={false} onCancel={onCancel} onSave={onSave} />);
        expect(publish).toBeEnabled();
        fireEvent.click(publish);
        expect(screen.getByRole('button', { name: 'Cancel' })).toBeDisabled();
        expect(publish).toBeDisabled();
        fireEvent.submit(form);
        expect(onSave).toHaveBeenCalledExactlyOnceWith(['Alex']);

        await act(async () => { finishSave(); await pendingSave; });
        expect(screen.getByRole('checkbox', { name: /Alex/ })).toBeChecked();
        expect(publish).toBeEnabled();
    });

    it('shows the returned lineup in the open editor and retries with the current version', async () => {
        const address = { home_team: 'Team A', away_team: 'Opponent 10', fixture_date: '20261210' };
        const key = fixtureAddressKey(address);
        const initial = { ...stored(address, matches[0].startDateTime.getTime() / 1000), version: 1, match_lineup: ['Alex'] };
        plans.set(key, initial);
        const current = { ...initial, version: 2, match_lineup: ['Casey'] };
        mocks.setLineup.mockImplementationOnce(() => {
            plans.set(key, current);
            return Promise.resolve({ kind: 'conflict', current });
        });
        renderPage();
        fireEvent.click(await screen.findByRole('button', { name: /Opponent 10/ }));
        fireEvent.click(screen.getByRole('button', { name: 'Edit lineup' }));
        fireEvent.click(screen.getByRole('checkbox', { name: /Blair/ }));
        fireEvent.click(screen.getByRole('button', { name: 'Publish lineup' }));
        await waitFor(() => { expect(screen.getByRole('checkbox', { name: /Casey/ })).toBeChecked(); });
        expect(screen.getByRole('checkbox', { name: /Alex/ })).not.toBeChecked();
        expect(screen.getByRole('checkbox', { name: /Blair/ })).not.toBeChecked();
        expect(scrollIntoView).not.toHaveBeenCalled();
        fireEvent.click(screen.getByRole('checkbox', { name: /Blair/ }));
        fireEvent.click(screen.getByRole('button', { name: 'Publish lineup' }));
        await screen.findByRole('button', { name: 'Edit lineup' });
        expect(mocks.setLineup).toHaveBeenLastCalledWith(scope, address, expect.objectContaining({ expected_version: 2 }), ['Casey', 'Blair']);
    });

    it.each([false, true])('saves an unsolicited decline with no published lineup (saved plan: %s)', async hasPlan => {
        const address = { home_team: 'Team A', away_team: 'Opponent 10', fixture_date: '20261210' };
        const kickoff = matches[0].startDateTime.getTime() / 1000;
        if (hasPlan) plans.set(fixtureAddressKey(address), { ...stored(address, kickoff), version: 1 });
        renderPage();
        fireEvent.click(await screen.findByRole('button', { name: 'As Player' }));
        fireEvent.click(screen.getByRole('button', { name: /Opponent 10/ }));
        fireEvent.click(screen.getByRole('radio', { name: 'Can’t play' }));
        expect(screen.queryByRole('checkbox', { name: /copy can’t play message/i })).not.toBeInTheDocument();
        fireEvent.click(screen.getByRole('button', { name: 'Confirm' }));
        await screen.findByRole('button', { name: /Opponent 10/ });
        expect(screen.getByText(/Availability confirmed · 1 saved\./)).toBeInTheDocument();
        expect(mocks.setReplies).toHaveBeenCalledExactlyOnceWith(scope, 'Alex', [
            expect.objectContaining({ away_team: 'Opponent 10', expected_version: hasPlan ? 1 : null, availability: false }),
        ]);
        expect(stored(address, kickoff).players_availability).toEqual({ Alex: false });
    });

    it('hides completed replies, keeps pending fixtures, and copies only confirmed withdrawals', async () => {
        for (const fixture of matches) {
            const address = { home_team: fixture.homeTeam, away_team: fixture.awayTeam, fixture_date: fixture.startDateTime.toISOString().slice(0, 10).replaceAll('-', '') };
            plans.set(fixtureAddressKey(address), {
                ...stored(address, fixture.startDateTime.getTime() / 1000),
                version: 1, availability_requested: true, match_lineup: ['Alex'],
            });
        }
        const writeText = vi.fn().mockResolvedValue(undefined);
        Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText } });
        mocks.setReplies.mockImplementationOnce((_scope: PlanningScope, actor: string, [entry]: ReplyChange[]) => {
            const key = fixtureAddressKey(entry);
            const next = { ...stored(entry, entry.match_date_time), players_availability: { [actor]: false }, version: 2 };
            plans.set(key, next);
            return Promise.resolve(new Map([[key, { kind: 'saved', lock: { stored_match_date_time: entry.match_date_time, version: 2 } }]]));
        });
        renderPage();
        fireEvent.click(await screen.findByRole('button', { name: 'As Player' }));
        fireEvent.click(screen.getByRole('button', { name: 'Reply to 3 fixtures' }));
        expect(screen.queryByRole('checkbox', { name: /copy can’t play message/i })).not.toBeInTheDocument();
        for (const choice of screen.getAllByRole('radio', { name: 'Can’t play' }).slice(0, 2)) fireEvent.click(choice);
        const copyWithdrawal = screen.getByRole('checkbox', { name: /copy can’t play message/i });
        const replyFooter = copyWithdrawal.closest('.sticky');
        expect(replyFooter).toContainElement(screen.getByRole('button', { name: 'Cancel' }));
        expect(replyFooter).toContainElement(screen.getByRole('button', { name: 'Confirm' }));
        fireEvent.click(copyWithdrawal);
        fireEvent.click(screen.getByRole('button', { name: 'Confirm' }));
        await waitFor(() => { expect(writeText).toHaveBeenCalledOnce(); });
        expect(writeText).toHaveBeenCalledWith(expect.stringContaining('Opponent 10'));
        expect(writeText).not.toHaveBeenCalledWith(expect.stringContaining('Opponent 12'));
        expect(screen.getByText(/1 unresolved/)).toHaveFocus();
        expect(scrollIntoView).toHaveBeenCalledWith({ block: 'center', behavior: 'instant' });
        expect(screen.queryByRole('group', { name: /Your availability.*Opponent 10/i })).not.toBeInTheDocument();
        const unresolved = within(screen.getByRole('group', { name: /Your availability.*Opponent 12/i }));
        expect(unresolved.getByRole('radio', { name: 'Can’t play' })).toBeChecked();
        const untouched = within(screen.getByRole('group', { name: /Your availability.*Opponent 15/i }));
        expect(untouched.getByRole('radio', { name: 'Can’t play' })).not.toBeChecked();
        expect(untouched.getByRole('radio', { name: 'Available' })).not.toBeChecked();
        expect(mocks.setReplies).toHaveBeenCalledTimes(1);
        fireEvent.click(screen.getByRole('button', { name: 'Confirm' }));
        await waitFor(() => { expect(mocks.setReplies).toHaveBeenCalledTimes(2); });
        expect(mocks.setReplies).toHaveBeenLastCalledWith(scope, 'Alex', [
            expect.objectContaining({ away_team: 'Opponent 12', expected_version: 1, availability: false }),
        ]);
    });
});
