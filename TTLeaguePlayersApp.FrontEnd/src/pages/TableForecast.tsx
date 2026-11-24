import { useEffect, useState } from 'react';
import { useLocation, useNavigate } from 'react-router-dom';
import { strategyApi, type StrategyResponse, type StrategyTeam, type TeamComparisonSelection } from '../api/strategyApi';
import { Button } from '../components/common/Button';
import { ErrorMessage } from '../components/common/ErrorMessage';
import { StrategyInfo } from '../components/common/StrategyInfo';
import { MobileLayout } from '../components/layout/MobileLayout';
import { PageContainer } from '../components/layout/PageContainer';
import { useAuth } from '../hooks/useAuth';
import { hasTeamCaptaincy, readTeamComparisonSelection } from '../utils/strategyNavigation';
import './TableForecast.css';

type ForecastState = { status: 'calculating' } | { status: 'error' } | { status: 'ready'; data: StrategyResponse };

function compareValue(left: number | null, right: number | null): number {
    if (left === right) return 0;
    if (left === null) return 1;
    if (right === null) return -1;
    return right - left;
}

function ForecastTable({ data }: { data: StrategyResponse }) {
    const division = Object.values(data.divisions)[0];
    const teams = Object.entries(division.teams).sort(([leftName, left], [rightName, right]) =>
        compareValue(left.finalPointsForecast, right.finalPointsForecast) ||
        compareValue(left.recentWinsPercentage, right.recentWinsPercentage) ||
        compareValue(left.recentStrength, right.recentStrength) || leftName.localeCompare(rightName)
    );
    const display = (value: number | null) => value === null ? '–' : String(Math.round(value));
    const cells = (team: StrategyTeam) => [
        ['group', team.recentStrengthGroup], ['wins', team.recentWinsPercentage],
        ['strength', team.recentStrength], ['forecast', team.finalPointsForecast],
    ] as const;

    return <>
        <p className="forecast-subtitle">{division.name}</p>
        <div className="forecast-table">
            <table aria-label="Forecast tournament table">
                <colgroup><col className="forecast-position" /><col className="forecast-team" /><col className="forecast-sg" /><col className="forecast-rw" /><col className="forecast-rs" /><col className="forecast-fpf" /></colgroup>
                <thead><tr>{['#', 'Team', 'SG', 'RW%', 'RS', 'FPF'].map(label => <th scope="col" key={label}>{label}</th>)}</tr></thead>
                <tbody>{teams.map(([name, team], index) => <tr key={name}>
                    <td>{index + 1}</td><td>{name}</td>
                    {cells(team).map(([column, value]) => <td key={column}>{display(value)}</td>)}
                </tr>)}</tbody>
            </table>
            {teams.length === 0 && <p className="forecast-empty">No forecast data available.</p>}
        </div>
        <StrategyInfo>
            <p><strong>SG</strong> Strength group (higher number means stronger)</p>
            <p><strong>RW%</strong> Recent wins percentage</p>
            <p><strong>RS</strong> Recent strength (0–100)</p>
            <p><strong>FPF</strong> Final points forecast</p>
            <p><strong>Strength:</strong> Player strength blends historical ranking with this season’s results.
                Team strength blends the weighted player baseline with recent team results. Results carry more
                weight as more matches are played within the lookback. Strength is expressed from 0 to 100,
                and a higher strength group means a stronger team.</p>
            <p><strong>Recent:</strong> The team lookback is the number of teams minus one.
                The player lookback is half the team lookback, rounded down.</p>
        </StrategyInfo>
    </>;
}

function RequestForecast({ selection, userId }: { selection: TeamComparisonSelection; userId: string }) {
    const [state, setState] = useState<ForecastState>({ status: 'calculating' });
    const { league, season, team_division } = selection;
    useEffect(() => {
        const controller = new AbortController();
        void strategyApi.getTableProjections({ league, season, team_division }, userId, controller.signal)
            .then(data => { if (!controller.signal.aborted) setState({ status: 'ready', data }); })
            .catch(() => { if (!controller.signal.aborted) setState({ status: 'error' }); });
        return () => { controller.abort(); };
    }, [league, season, team_division, userId]);
    if (state.status === 'error') return <ErrorMessage>Unable to calculate the table forecast. Please try again later.</ErrorMessage>;
    if (state.status === 'ready') return <ForecastTable data={state.data} />;
    return <div role="status" className="py-4"><div className="spinner mx-auto" aria-hidden="true" /><p className="mt-3">Calculating...</p></div>;
}

export function TableForecast() {
    const { userId, activeSeasons, isAuthenticated, isLoading } = useAuth();
    const selection = readTeamComparisonSelection(useLocation().state);
    const navigate = useNavigate();
    const account = !isLoading && isAuthenticated && userId?.trim() ? userId : null;
    const allowed = account && selection && hasTeamCaptaincy(selection, activeSeasons);
    return <MobileLayout><PageContainer title="Table forecast">
        {allowed ? <RequestForecast key={JSON.stringify([account, selection])} selection={selection} userId={account} /> : <>
            <p>Table forecast is unavailable for this selection.</p>
            <Button className="mx-auto mt-4" onClick={() => { void navigate('/kudos'); }}>Back to Matches</Button>
        </>}
    </PageContainer></MobileLayout>;
}
