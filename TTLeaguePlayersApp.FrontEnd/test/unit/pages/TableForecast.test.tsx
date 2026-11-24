import { beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, within } from '@testing-library/react';
import { MemoryRouter, Route, Routes, useNavigate } from 'react-router-dom';
import { TableForecast } from '../../../src/pages/TableForecast';

const request = vi.fn();
const auth = vi.fn();
vi.mock('../../../src/hooks/useAuth', () => ({ useAuth: () => auth() as unknown }));
vi.mock('../../../src/api/strategyApi', () => ({ strategyApi: { getTableProjections: (...args: unknown[]) => request(...args) as unknown } }));
vi.mock('../../../src/components/layout/MobileLayout', () => ({ MobileLayout: ({ children }: { children: React.ReactNode }) => <div>{children}</div> }));

const selection = { league: 'L', season: 'S', team_division: 'D', team_name: 'Ours', opponent_team_name: 'Theirs' };
const captain = { ...selection, role: 'CAPTAIN', person_name: 'Captain', latest_kudos: [] };
const team = (fpf: number | null, rw: number | null, rs: number | null) => ({
    finalPointsForecast: fpf, recentWinsPercentage: rw, recentStrength: rs, recentStrengthGroup: 2,
});
const response = { divisions: { D: { name: 'Division D', teams: {
    Unknown: team(null, null, null), Alpha: team(100, 50.1, 60), Beta: team(100, 50.4, 40), Gamma: team(100, 50.4, 60),
    Zero: team(0, 0, 0),
} } } };

function open(state: unknown = selection) {
    return render(<MemoryRouter initialEntries={[{ pathname: '/table-forecast', state }]}><Routes>
        <Route path="/table-forecast" element={<TableForecast />} /><Route path="/kudos" element={<p>Matches page</p>} />
    </Routes></MemoryRouter>);
}

describe('Table forecast', () => {
    beforeEach(() => {
        vi.clearAllMocks();
        auth.mockReturnValue({ isAuthenticated: true, isLoading: false, userId: 'account', activeSeasons: [captain] });
    });
    it('orders by unrounded forecast, wins and strength and displays missing values', async () => {
        request.mockResolvedValue(response);
        open();
        expect(screen.getByRole('status')).toHaveTextContent('Calculating');
        const table = await screen.findByRole('table');
        expect(request).toHaveBeenCalledWith({ league: 'L', season: 'S', team_division: 'D' }, 'account', expect.any(AbortSignal));
        const rows = within(table).getAllByRole('row').slice(1);
        expect(rows.map(row => within(row).getAllByRole('cell')[1].textContent)).toEqual(['Gamma', 'Beta', 'Alpha', 'Zero', 'Unknown']);
        expect(rows[3]).toHaveTextContent('0');
        expect(rows[4]).toHaveTextContent('–');
        expect(screen.getByText('Division D')).toBeInTheDocument();
        vi.stubGlobal('matchMedia', () => ({ matches: false }));
        const info = screen.getByRole('button', { name: 'Info' });
        Object.defineProperty(info.parentElement, 'scrollIntoView', { value: vi.fn() });
        fireEvent.click(info);
        expect(screen.getByRole('button', { name: 'Close' })).toBeInTheDocument();
        fireEvent.click(screen.getByRole('button', { name: 'Close' }));
        vi.unstubAllGlobals();
    });
    it('blocks a user who is not captain of the selected team', () => {
        auth.mockReturnValue({ isAuthenticated: true, isLoading: false, userId: 'account', activeSeasons: [{ ...captain, role: 'PLAYER' }] });
        open();
        expect(request).not.toHaveBeenCalled();
        expect(screen.getByText(/unavailable/)).toBeInTheDocument();
        fireEvent.click(screen.getByRole('button', { name: 'Back to Matches' }));
        expect(screen.getByText('Matches page')).toBeInTheDocument();
    });
    it('sorts missing values after zero and applies tie breakers to missing forecasts', async () => {
        request.mockResolvedValue({ divisions: { D: { name: 'Division D', teams: {
            Zero: team(0, 0, 0),
            MissingLow: team(null, 10, 0),
            MissingHigh: team(null, 80, 0),
        } } } });
        open();
        const table = await screen.findByRole('table');
        const rows = within(table).getAllByRole('row').slice(1);
        expect(rows.map(row => within(row).getAllByRole('cell')[1].textContent))
            .toEqual(['Zero', 'MissingHigh', 'MissingLow']);
    });
    it.each([
        { userId: null }, { userId: '   ' }, { isLoading: true }, { isAuthenticated: false },
    ])('blocks a request while the account is unavailable %#', overrides => {
        auth.mockReturnValue({ isAuthenticated: true, isLoading: false, userId: 'account', activeSeasons: [captain], ...overrides });
        open();
        expect(request).not.toHaveBeenCalled();
    });
    it('blocks missing route state', () => {
        open(null);
        expect(request).not.toHaveBeenCalled();
    });
    it('shows errors and cancels pending requests on exit', async () => {
        request.mockRejectedValueOnce(new Error('failure'));
        const first = open();
        expect(await screen.findByText(/Unable to calculate/)).toBeInTheDocument();
        first.unmount();
        request.mockReturnValueOnce(new Promise(() => undefined));
        const second = open();
        const signal = request.mock.calls[1][2] as AbortSignal;
        second.unmount();
        expect(signal.aborted).toBe(true);
    });
    it('replaces a pending forecast when the selected division changes', () => {
        const other = { ...selection, team_division: 'Other' };
        auth.mockReturnValue({ isAuthenticated: true, isLoading: false, userId: 'account', activeSeasons: [captain, { ...captain, team_division: 'Other' }] });
        request.mockReturnValue(new Promise(() => undefined));
        function SwitchDivision() {
            const navigate = useNavigate();
            return <button onClick={() => { void navigate('/table-forecast', { state: other }); }}>Switch division</button>;
        }
        render(<MemoryRouter initialEntries={[{ pathname: '/table-forecast', state: selection }]}>
            <SwitchDivision /><TableForecast />
        </MemoryRouter>);
        const signal = request.mock.calls[0][2] as AbortSignal;
        fireEvent.click(screen.getByRole('button', { name: 'Switch division' }));
        expect(signal.aborted).toBe(true);
        expect(request).toHaveBeenLastCalledWith({ league: 'L', season: 'S', team_division: 'Other' }, 'account', expect.any(AbortSignal));
    });
});
