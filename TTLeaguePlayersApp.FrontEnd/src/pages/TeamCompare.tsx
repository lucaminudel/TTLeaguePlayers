import { useEffect, useState } from 'react';
import { useLocation, useNavigate } from 'react-router-dom';
import { strategyApi, type StrategyPlayer, type StrategyResponse, type TeamComparisonSelection } from '../api/strategyApi';
import { Button } from '../components/common/Button';
import { ErrorMessage } from '../components/common/ErrorMessage';
import { StrategyInfo } from '../components/common/StrategyInfo';
import { MobileLayout } from '../components/layout/MobileLayout';
import { PageContainer } from '../components/layout/PageContainer';
import { useAuth } from '../hooks/useAuth';
import { hasTeamCaptaincy, readTeamComparisonSelection } from '../utils/strategyNavigation';
import './TeamCompare.css';

const segmentCount = 60;
const bounded = (value: number) => Math.max(0, Math.min(100, value));
const percentage = (value: number | null, decimals = 0) => value === null ? 'No data' : `${value.toFixed(decimals)}%`;

function Ring({ value, innerRadius, outerRadius = 88, color }: {
    value: number | null; innerRadius: number; outerRadius?: number; color: string;
}) {
    const filled = value === null ? 0 : bounded(value) / 100 * segmentCount;

    return Array.from({ length: segmentCount }, (_, index) => {
        const angle = Math.PI - (index + 0.5) * Math.PI / segmentCount;
        return (
            <line
                key={index}
                x1={100 + innerRadius * Math.cos(angle)}
                y1={95 - innerRadius * Math.sin(angle)}
                x2={100 + outerRadius * Math.cos(angle)}
                y2={95 - outerRadius * Math.sin(angle)}
                stroke={index + 0.5 <= filled ? color : '#555'}
                strokeWidth="3.6"
            />
        );
    });
}

function Gauge({ value, weighted }: { value: number | null; weighted?: number | null }) {
    if (weighted === undefined) {
        const label = percentage(value, 1);
        return (
            <svg className="compare-gauge" viewBox="0 0 200 105" role="img" aria-label={label}>
                <Ring value={value} innerRadius={64} color="#49c52d" />
                <text x="100" y="92">{label}</text>
            </svg>
        );
    }

    const averageLabel = percentage(value);
    const weightedLabel = percentage(weighted);
    return (
        <svg
            className="compare-gauge"
            viewBox="0 0 200 105"
            role="img"
            aria-label={`Average ${averageLabel}, weighted average ${weightedLabel}`}
        >
            <Ring value={value} innerRadius={72} color="#49c52d" />
            <Ring value={weighted} innerRadius={50} outerRadius={66} color="#ffa629" />
            <text x="78" y="96" className="compare-gauge-small">{value === null ? '—' : averageLabel}</text>
            <text x="122" y="96" className="compare-gauge-small compare-weighted-value">
                {weighted === null ? '—' : weightedLabel}
            </text>
        </svg>
    );
}

function Cv({ value, weighted = false }: { value: number | null; weighted?: boolean }) {
    let description;
    if (value !== null) {
        description = value <= 0.25 ? 'Representative'
            : value <= 0.5 ? 'Moderately representative'
                : 'Unrepresentative';
    }

    return (
        <p className="compare-cv">
            CV <span className={weighted ? 'compare-weighted-label' : 'compare-average-label'}>
                {value === null ? 'No data' : value.toFixed(2)}
            </span>
            {description && <strong>{description}</strong>}
        </p>
    );
}

function Battery({ group, count, left }: { group: number | null; count: number | null; left: boolean }) {
    if (group === null || count === null || count <= 0) return <div className="compare-no-data">No data</div>;

    const label = `${String(group)} of ${String(count)}`;
    return (
        <>
            <div className={`compare-battery${left ? ' left' : ''}`} role="img" aria-label={label}>
                {Array.from({ length: count }, (_, index) => <span key={index} className={index < group ? 'on' : ''} />)}
            </div>
            <div className="compare-metric" aria-hidden="true">{label}</div>
        </>
    );
}

function PlayerStrength({ player, left }: { player: StrategyPlayer; left: boolean }) {
    const { name, recentStrength } = player;
    const label = percentage(recentStrength);

    return (
        <>
            <div className="compare-player-name">{name}</div>
            {recentStrength === null ? (
                <div className="compare-no-data">No data</div>
            ) : (
                <div className={`compare-bar-line${left ? ' left' : ''}`} role="img" aria-label={`${name}: ${label}`}>
                    <div className="compare-track">
                        <div className="compare-fill" style={{ width: `${String(bounded(recentStrength))}%` }} />
                    </div>
                    <span className="compare-bar-value">{label}</span>
                </div>
            )}
        </>
    );
}

function Comparison({ response, selection }: { response: StrategyResponse; selection: TeamComparisonSelection }) {
    const division = Object.values(response.divisions)[0];
    const entries = Object.entries(division.teams);
    const ownTeam = entries.find(([key]) => key.toLowerCase() === selection.team_name.toLowerCase());
    const opponent = entries.find(([key]) => key.toLowerCase() === selection.opponent_team_name.toLowerCase());
    if (!ownTeam || !opponent) return <ComparisonError />;

    const teams = [ownTeam, opponent];
    const rosters = teams.map(([name, team]) => ({
        name,
        players: Object.values(team.players ?? {}).sort((left, right) => {
            const leftStrength = left.recentStrength ?? Number.NEGATIVE_INFINITY;
            const rightStrength = right.recentStrength ?? Number.NEGATIVE_INFINITY;
            return leftStrength === rightStrength ? 0 : rightStrength - leftStrength;
        }),
    }));
    const rows = Math.max(...rosters.map(roster => roster.players.length));

    return (
        <>
            <div className="comparison">
                <div className="compare-teams">
                    {teams.map(([name]) => <div key={name}>{name}</div>)}
                </div>
                <section>
                    <h3>Team strength</h3>
                    <h4>Recent strength group</h4>
                    <div className="compare-pair">
                        {teams.map(([name, team], index) => (
                            <div key={name}>
                                <Battery group={team.recentStrengthGroup} count={division.strengthGroupsCount} left={index === 0} />
                            </div>
                        ))}
                    </div>
                    <h4>Recent strength</h4>
                    <div className="compare-pair">
                        {teams.map(([name, team]) => <div key={name}><Gauge value={team.recentStrength} /></div>)}
                    </div>
                </section>
                <section>
                    <h3>Players’ aggregated strength</h3>
                    <div className="compare-legend">
                        <div>Average recent strength</div>
                        <div>Average weighted by sets played</div>
                    </div>
                    <div className="compare-pair">
                        {teams.map(([name, team]) => (
                            <div key={name}>
                                <Gauge value={team.averagePlayersRecentStrength} weighted={team.weightedAveragePlayersRecentStrength} />
                                <Cv value={team.averagePlayersRecentStrengthCoefficientOfVariation} />
                                <Cv value={team.playersRecentStrengthCoefficientOfVariation} weighted />
                            </div>
                        ))}
                    </div>
                </section>
                <section>
                    <h3 className="compare-players-heading">Players’ individual strength</h3>
                    <p className="compare-players-note">Recent strength · all players</p>
                    {rows === 0 && <p className="compare-no-data">No player data</p>}
                    {Array.from({ length: rows }, (_, row) => (
                        <div className="compare-pair compare-player-row" key={row}>
                            {rosters.map(({ name, players }, side) => (
                                <div key={name}>
                                    {players[row] && <PlayerStrength player={players[row]} left={side === 0} />}
                                </div>
                            ))}
                        </div>
                    ))}
                </section>
            </div>
            <StrategyInfo>
                <p><strong>Strength:</strong> Strength is expressed from 0 to 100,
                    and a higher strength value means a stronger team. Player strength blends historical ranking with this season’s results.
                    Team strength blends the weighted player strength with recent team results. Results carry more
                    weight as more matches are played within the lookback window.</p>
                <p><strong>Recent strength:</strong> The team matches lookback window is calculated as the number of teams minus one.
                    The player lookback window is calculated as half the team lookback, rounded down.</p>
                <p><strong>Weighted strength:</strong> Players who played more recent sets have more weight in the average.
                    Players without recent sets have no weight. The orange inner ring shows the weighted strength average.</p>
                <p><strong>CV:</strong> The Coefficient of Variation describes how much player strengths vary relative
                    to the calculated average. Therefore the CV indicates how representative the average is, the comment below the 
                    numercal value provide the interpretation for that number.</p>
            </StrategyInfo>
        </>
    );
}

type ComparisonState =
    | { status: 'calculating' }
    | { status: 'error' }
    | { status: 'ready'; data: StrategyResponse };

function ComparisonError() {
    return <ErrorMessage>Unable to calculate the team comparison. Please try again later.</ErrorMessage>;
}

function RequestComparison({ selection, userId }: { selection: TeamComparisonSelection; userId: string }) {
    const [state, setState] = useState<ComparisonState>({ status: 'calculating' });
    const { league, season, team_division, team_name, opponent_team_name } = selection;

    useEffect(() => {
        const controller = new AbortController();
        void strategyApi.getTeamComparisons(
            { league, season, team_division, team_name, opponent_team_name }, userId, controller.signal
        ).then(data => {
            if (!controller.signal.aborted) setState({ status: 'ready', data });
        }).catch(() => {
            if (!controller.signal.aborted) setState({ status: 'error' });
        });

        return () => { controller.abort(); };
    }, [league, season, team_division, team_name, opponent_team_name, userId]);

    if (state.status === 'error') return <ComparisonError />;
    if (state.status === 'ready') return <Comparison response={state.data} selection={selection} />;
    return (
        <div role="status" className="py-4">
            <div className="spinner mx-auto" aria-hidden="true" />
            <p className="mt-3">Calculating...</p>
        </div>
    );
}

export function TeamCompare() {
    const { userId, activeSeasons, isAuthenticated, isLoading } = useAuth();
    const location = useLocation();
    const navigate = useNavigate();
    const selection = readTeamComparisonSelection(location.state);
    const account = !isLoading && isAuthenticated && userId?.trim() ? userId : null;
    const allowed = account && selection && hasTeamCaptaincy(selection, activeSeasons);

    return (
        <MobileLayout>
            <PageContainer title="Team Compare">
                {allowed ? (
                    <RequestComparison key={JSON.stringify([account, selection])} selection={selection} userId={account} />
                ) : (
                    <>
                        <p>Team comparison is unavailable for this selection.</p>
                        <Button className="mx-auto mt-4" onClick={() => { void navigate('/kudos'); }}>Back to Matches</Button>
                    </>
                )}
            </PageContainer>
        </MobileLayout>
    );
}
