import { apiFetch, GeneralApiError } from './api';
import { getConfig } from '../config/environment';
import { getClockTime } from '../utils/DateUtils';

export interface StrategyPlayer {
    name: string;
    currentRanking: number | null;
    normalisedRanking: number | null;
    recentWinsPercentage: number | null;
    recentSetsPlayed: number;
    recentStrength: number | null;
}
export interface StrategyTeam {
    name: string | null;
    players: Record<string, StrategyPlayer> | null;
    played: number | null;
    points: number | null;
    winPercentage: number | null;
    recentWinsPercentage: number | null;
    weightedAveragePlayersRecentStrength: number | null;
    playersRecentStrengthCoefficientOfVariation: number | null;
    averagePlayersRecentStrength: number | null;
    averagePlayersRecentStrengthCoefficientOfVariation: number | null;
    recentStrength: number | null;
    recentStrengthGroup: number | null;
    playersWithUnknownStrengthCount: number | null;
    finalPointsForecast: number | null;
}
export interface StrategyDivision {
    name: string;
    strengthGroupsCount: number | null;
    teams: Record<string, StrategyTeam>;
    teamsLookbackPeriod: null;
    playersLookbackPeriod: null;
    strengthGroupsGaps: null;
    payOffMatrix: null;
    bonusPointsPerMatchPlayed: null;
}
export interface StrategyResponse {
    league: string;
    season: string;
    cache_expires_in_hours: number;
    divisions: Record<string, StrategyDivision>;
}
export interface StrategySelection { league: string; season: string; team_division: string; }
export interface TeamComparisonSelection extends StrategySelection { team_name: string; opponent_team_name: string; }

const divisionNullFields = ['teamsLookbackPeriod', 'playersLookbackPeriod', 'strengthGroupsGaps',
    'payOffMatrix', 'bonusPointsPerMatchPlayed'];
const comparisonTeamIntegers = ['played', 'points'];
const forecastTeamNumbers = ['recentWinsPercentage', 'recentStrength'];
const comparisonOnlyTeamNumbers = ['winPercentage', 'weightedAveragePlayersRecentStrength',
    'playersRecentStrengthCoefficientOfVariation', 'averagePlayersRecentStrength',
    'averagePlayersRecentStrengthCoefficientOfVariation'];
const projectionNullFields = ['name', 'players', 'playersWithUnknownStrengthCount',
    ...comparisonTeamIntegers, ...comparisonOnlyTeamNumbers];

function isRecord(value: unknown): value is Record<string, unknown> {
    return value !== null && typeof value === 'object' && !Array.isArray(value);
}

function nullableNumber(value: unknown): boolean {
    return value === null || (typeof value === 'number' && Number.isFinite(value));
}

function nullableInteger(value: unknown): boolean {
    return value === null || Number.isInteger(value);
}

function isStrategyPlayer(value: unknown): boolean {
    return isRecord(value) && typeof value.name === 'string' &&
        nullableInteger(value.currentRanking) && Number.isInteger(value.recentSetsPlayed) &&
        nullableNumber(value.normalisedRanking) && nullableNumber(value.recentWinsPercentage) &&
        nullableNumber(value.recentStrength);
}

function isStrategyTeam(value: unknown, isComparison: boolean): boolean {
    if (!isRecord(value) || !nullableInteger(value.recentStrengthGroup) || !nullableInteger(value.finalPointsForecast) ||
        !forecastTeamNumbers.every(field => nullableNumber(value[field]))) {
        return false;
    }
    if (!isComparison) return projectionNullFields.every(field => value[field] === null);

    return typeof value.name === 'string' && Number.isInteger(value.playersWithUnknownStrengthCount) &&
        comparisonTeamIntegers.every(field => nullableInteger(value[field])) &&
        comparisonOnlyTeamNumbers.every(field => nullableNumber(value[field])) &&
        isRecord(value.players) && Object.values(value.players).every(isStrategyPlayer);
}

function isStrategyResponse(value: unknown, selection: StrategySelection | TeamComparisonSelection): value is StrategyResponse {
    if (!isRecord(value) || typeof value.league !== 'string' || value.league.toLowerCase() !== selection.league.toLowerCase() ||
        typeof value.season !== 'string' || value.season.toLowerCase() !== selection.season.toLowerCase() ||
        typeof value.cache_expires_in_hours !== 'number' || !Number.isFinite(value.cache_expires_in_hours) ||
        value.cache_expires_in_hours < 0 || !isRecord(value.divisions)) {
        return false;
    }

    const divisions = Object.entries(value.divisions);
    if (divisions.length !== 1) return false;
    const [divisionKey, division] = divisions[0];
    if (divisionKey.toLowerCase() !== selection.team_division.toLowerCase() || !isRecord(division) ||
        typeof division.name !== 'string' || !nullableInteger(division.strengthGroupsCount) ||
        !divisionNullFields.every(field => division[field] === null) || !isRecord(division.teams)) {
        return false;
    }

    const isComparison = 'team_name' in selection;
    if (isComparison) {
        const teamNames = Object.keys(division.teams).map(name => name.toLowerCase());
        const team = selection.team_name.toLowerCase();
        const opponent = selection.opponent_team_name.toLowerCase();
        if (teamNames.length !== 2 || team === opponent || !teamNames.includes(team) || !teamNames.includes(opponent)) {
            return false;
        }
    }
    return Object.values(division.teams).every(team => isStrategyTeam(team, isComparison));
}

function validateResponse(value: unknown, selection: StrategySelection | TeamComparisonSelection): StrategyResponse {
    if (!isStrategyResponse(value, selection)) {
        throw new GeneralApiError('Invalid Strategy response', 200, value);
    }
    return value;
}

const strategyCacheSchemaVersions = {
    'team-comparisons': 2,
    'table-projections': 3,
};

async function getStrategy(route: keyof typeof strategyCacheSchemaVersions, selection: StrategySelection | TeamComparisonSelection, accountId: string,
    signal?: AbortSignal): Promise<StrategyResponse> {
    if (signal?.aborted) throw new DOMException('Request aborted', 'AbortError');
    const params = new URLSearchParams({ league: selection.league, season: selection.season, team_division: selection.team_division });
    if ('team_name' in selection) {
        params.set('team_name', selection.team_name);
        params.set('opponent_team_name', selection.opponent_team_name);
    }
    const endpoint = `/strategy/${route}?${params.toString()}`;
    const key = `strategy_v1_${JSON.stringify([accountId, route, params.toString()])}`;
    const schemaVersion = strategyCacheSchemaVersions[route];
    try {
        const cached = localStorage.getItem(key);
        if (cached) {
            const entry = JSON.parse(cached) as { schemaVersion?: unknown; timestamp?: unknown; data?: unknown };
            if (entry.schemaVersion === schemaVersion && typeof entry.timestamp === 'number' && Number.isFinite(entry.timestamp)) {
                const data = validateResponse(entry.data, selection);
                const age = getClockTime().getTime() - entry.timestamp;
                if (age >= 0 && age < data.cache_expires_in_hours * 3_600_000) return data;
            }
        }
    } catch {
        // Unavailable storage and invalid cache entries fall through to the backend.
    }
    const response = await apiFetch<unknown>(getConfig().ApiGateWay.ApiBaseUrl, endpoint, { signal }, 35_000, 2, 'strategy');
    const data = validateResponse(response, selection);
    if (signal?.aborted) throw new DOMException('Request aborted', 'AbortError');
    try {
        localStorage.setItem(key, JSON.stringify({ schemaVersion, timestamp: getClockTime().getTime(), data }));
    } catch {
        console.warn('Failed to save Strategy response to cache');
    }
    return data;
}

export const strategyApi = {
    getTeamComparisons(selection: TeamComparisonSelection, accountId: string, signal?: AbortSignal): Promise<StrategyResponse> {
        return getStrategy('team-comparisons', selection, accountId, signal);
    },
    getTableProjections(selection: StrategySelection, accountId: string, signal?: AbortSignal): Promise<StrategyResponse> {
        return getStrategy('table-projections', selection, accountId, signal);
    },
};
