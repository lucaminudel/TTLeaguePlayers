import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter, Route, Routes, useNavigate } from 'react-router-dom';
import { TeamCompare } from '../../../src/pages/TeamCompare';
import type { strategyApi, StrategyResponse, StrategyTeam } from '../../../src/api/strategyApi';
import type { AuthContextType } from '../../../src/contexts/AuthContextDefinition';

const auth = vi.fn<() => Pick<AuthContextType, 'isAuthenticated' | 'isLoading' | 'userId' | 'activeSeasons'>>();
const request = vi.fn<typeof strategyApi.getTeamComparisons>();
vi.mock('../../../src/hooks/useAuth', () => ({ useAuth: () => auth() }));
vi.mock('../../../src/api/strategyApi', () => ({ strategyApi: { getTeamComparisons: (...args: Parameters<typeof request>) => request(...args) } }));
vi.mock('../../../src/components/layout/MobileLayout', () => ({ MobileLayout: ({ children }: { children: React.ReactNode }) => <div>{children}</div> }));

const selection = { league: 'L', season: 'S', team_division: 'D', team_name: 'Ours', opponent_team_name: 'Theirs' };
const activeSeason = { league: 'L', season: 'S', team_division: 'D', team_name: 'Ours', person_name: 'Captain', role: 'CAPTAIN', latest_kudos: [] };
const team = (values: Partial<StrategyTeam> = {}): StrategyTeam => ({ name: 'Team', players: {}, played: 0, points: 0, winPercentage: 0, recentWinsPercentage: 0, weightedAveragePlayersRecentStrength: 0, playersRecentStrengthCoefficientOfVariation: 0.5, averagePlayersRecentStrength: 0, averagePlayersRecentStrengthCoefficientOfVariation: 0.25, recentStrength: 0, recentStrengthGroup: 1, playersWithUnknownStrengthCount: 0, finalPointsForecast: 0, ...values });
const response: StrategyResponse = { league: 'L', season: 'S', cache_expires_in_hours: 1, divisions: { D: { name: 'D', strengthGroupsCount: 5, teams: { Theirs: team({ averagePlayersRecentStrengthCoefficientOfVariation: 0.2501, playersRecentStrengthCoefficientOfVariation: 0.5001 }), Ours: team({ players: { A: { name: 'Alex', currentRanking: null, normalisedRanking: null, recentWinsPercentage: null, recentSetsPlayed: 0, recentStrength: null } } }) }, teamsLookbackPeriod: null, playersLookbackPeriod: null, strengthGroupsGaps: null, payOffMatrix: null, bonusPointsPerMatchPlayed: null } } };
function renderPage(state: unknown = selection) {
  return render(<MemoryRouter initialEntries={[{ pathname: '/team-compare', state }]}><Routes><Route path="/team-compare" element={<TeamCompare />} /><Route path="/kudos" element={<p>Matches page</p>} /></Routes></MemoryRouter>);
}

describe('Team Compare', () => {
  beforeEach(() => { vi.clearAllMocks(); auth.mockReturnValue({ isAuthenticated: true, isLoading: false, userId: 'account', activeSeasons: [activeSeason] }); });
  afterEach(() => {
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
  });
  it('guards missing selection and offers a return to Matches', () => {
    renderPage(null);
    expect(request).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole('button', { name: 'Back to Matches' }));
    expect(screen.getByText('Matches page')).toBeInTheDocument();
  });
  it.each([
    ['another team', { activeSeasons: [{ ...activeSeason, team_name: 'Other' }] }],
    ['a missing account', { userId: null }],
    ['a blank account', { userId: '   ' }],
    ['auth still loading', { isLoading: true }],
    ['a signed-out user', { isAuthenticated: false }],
  ])('does not request for %s', (_, overrides) => {
    auth.mockReturnValue({ isAuthenticated: true, isLoading: false, userId: 'account', activeSeasons: [activeSeason], ...overrides });
    renderPage();
    expect(request).not.toHaveBeenCalled();
  });
  it('loads, shows selected team first, zero and null, CV boundaries and Info', async () => {
    vi.stubGlobal('matchMedia', () => ({ matches: false }));
    const scroll = vi.fn();
    request.mockResolvedValue(response);
    renderPage();
    expect(screen.getByRole('status')).toHaveTextContent('Calculating');
    await screen.findByText('Players’ aggregated strength');
    expect(request).toHaveBeenCalledWith(selection, 'account', expect.any(AbortSignal));
    const teamNames = document.querySelectorAll('.compare-teams div');
    expect(teamNames[0]).toHaveTextContent('Ours');
    expect(teamNames[1]).toHaveTextContent('Theirs');
    expect(screen.getAllByLabelText('0.0%')).toHaveLength(2);
    expect(screen.getByText('Alex')).toBeInTheDocument();
    expect(screen.getByText('No data')).toBeInTheDocument();
    expect(screen.getByText('Representative')).toBeInTheDocument();
    expect(screen.getAllByText('Moderately representative')).toHaveLength(2);
    expect(screen.getByText('Unrepresentative')).toBeInTheDocument();
    const info = screen.getByRole('button', { name: 'Info' });
    Object.defineProperty(info.parentElement, 'scrollIntoView', { value: scroll });
    fireEvent.click(info);
    expect(screen.getByText(/number of teams minus one/)).toBeInTheDocument();
    expect(scroll).toHaveBeenCalledWith({ behavior: 'smooth', block: 'start' });
    fireEvent.click(screen.getByRole('button', { name: 'Close' }));
    expect(screen.getByText(/number of teams minus one/)).not.toBeVisible();
  });
  it('orders each roster by recent strength with unavailable values last', async () => {
    const player = (name: string, recentStrength: number | null) => ({
      name, recentStrength, currentRanking: null, normalisedRanking: null, recentWinsPercentage: null, recentSetsPlayed: 0,
    });
    const teams = {
      Ours: team({ players: { A: player('Alex', null), B: player('Bea', 0), C: player('Charlie', 65), F: player('Finley', null) } }),
      Theirs: team({ players: { D: player('Dana', 49.1), G: player('Gray', 20), E: player('Ellis', 49.4) } }),
    };
    request.mockResolvedValue({ ...response, divisions: { D: { ...response.divisions.D, teams } } });
    const { container } = renderPage();
    await screen.findByText('Charlie');

    const rows = Array.from(container.querySelectorAll('.compare-player-row'));
    expect(rows.map(row => Array.from(row.children, cell => cell.querySelector('.compare-player-name')?.textContent)))
      .toEqual([['Charlie', 'Ellis'], ['Bea', 'Dana'], ['Alex', 'Gray'], ['Finley', undefined]]);
  });
  it('shows an error and aborts an in-flight request on exit', async () => {
    request.mockRejectedValueOnce(new Error('failed'));
    const { unmount } = renderPage();
    expect(await screen.findByText(/Unable to calculate/)).toBeInTheDocument();
    unmount();
    request.mockReturnValueOnce(new Promise<StrategyResponse>(() => undefined));
    const pending = renderPage();
    await waitFor(() => { expect(request).toHaveBeenCalledTimes(2); });
    const signal = request.mock.calls[1][2];
    pending.unmount();
    expect(signal?.aborted).toBe(true);
  });

  it('aborts the previous request when a different opponent is selected', async () => {
    const secondSelection = { ...selection, opponent_team_name: 'Another Opponent' };
    const pending = new Promise<StrategyResponse>(() => undefined);
    request.mockReturnValueOnce(pending).mockReturnValueOnce(pending);

    function CompareAnotherOpponent() {
      const navigate = useNavigate();
      return <button type="button" onClick={() => { void navigate('/team-compare', { state: secondSelection }); }}>
        Compare another opponent
      </button>;
    }

    render(
      <MemoryRouter initialEntries={[{ pathname: '/team-compare', state: selection }]}>
        <CompareAnotherOpponent />
        <TeamCompare />
      </MemoryRouter>,
    );
    const firstSignal = request.mock.calls[0][2];
    expect(firstSignal?.aborted).toBe(false);

    fireEvent.click(screen.getByRole('button', { name: 'Compare another opponent' }));
    await waitFor(() => { expect(request).toHaveBeenLastCalledWith(secondSelection, 'account', expect.any(AbortSignal)); });
    expect(firstSignal?.aborted).toBe(true);
    expect(request.mock.calls[1][2]?.aborted).toBe(false);
    expect(screen.getByRole('status')).toHaveTextContent('Calculating');
  });
  it('shows no description for an unavailable CV', async () => {
    request.mockResolvedValue({ ...response, divisions: { D: { ...response.divisions.D, teams: { Ours: team({ averagePlayersRecentStrengthCoefficientOfVariation: null, playersRecentStrengthCoefficientOfVariation: null }), Theirs: team({ averagePlayersRecentStrengthCoefficientOfVariation: null, playersRecentStrengthCoefficientOfVariation: null }) } } } });
    renderPage();
    await screen.findByText('Players’ aggregated strength');
    expect(screen.queryByText('Representative')).not.toBeInTheDocument();
    expect(screen.getAllByText('No data')).toHaveLength(4);
  });
});
