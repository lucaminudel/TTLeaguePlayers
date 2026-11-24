import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { strategyApi } from '../../../src/api/strategyApi';
import { apiFetch } from '../../../src/api/api';
import { setUnitFixedClockTime } from '../TestClockUtils';

vi.mock('../../../src/config/environment', () => ({ getConfig: () => ({ ApiGateWay: { ApiBaseUrl: 'https://api.test' } }) }));

vi.mock('../../../src/api/api', async () => {
    const actual = await vi.importActual<typeof import('../../../src/api/api')>('../../../src/api/api');
    return { ...actual, apiFetch: vi.fn() };
});

const selection = { league: 'League A', season: '2026', team_division: 'Division 1' };
const comparison = { ...selection, team_name: 'Team A', opponent_team_name: 'Team B' };
const player = { name: 'Ada', currentRanking: 120, normalisedRanking: 0.5, recentWinsPercentage: 40, recentSetsPlayed: 10, recentStrength: null };
const team = { name: 'Team A', players: { Ada: player }, played: null, points: null, winPercentage: null, recentWinsPercentage: null, weightedAveragePlayersRecentStrength: null, playersRecentStrengthCoefficientOfVariation: null, averagePlayersRecentStrength: null, averagePlayersRecentStrengthCoefficientOfVariation: null, recentStrength: null, playersWithUnknownStrengthCount: 0, recentStrengthGroup: 1, finalPointsForecast: 5 };
const projectedTeam = { ...team, name: null, players: null, playersWithUnknownStrengthCount: null };
const division = {
    name: 'Division 1', strengthGroupsCount: 2, teamsLookbackPeriod: null, playersLookbackPeriod: null,
    strengthGroupsGaps: null, payOffMatrix: null, bonusPointsPerMatchPlayed: null,
};
const response = { league: 'League A', season: '2026', cache_expires_in_hours: 0.5,
    divisions: { 'Division 1': { ...division, teams: { 'Team A': projectedTeam, 'Team B': { ...projectedTeam, recentStrengthGroup: null, finalPointsForecast: null } } } } };
const forecastMetricsResponse = {
    ...response,
    divisions: {
        'Division 1': {
            ...division,
            teams: {
                'Team A': { ...projectedTeam, recentWinsPercentage: 62.5, recentStrength: 0 },
                'Team B': { ...projectedTeam, recentWinsPercentage: 0, recentStrength: 51.25 },
                'Team C': projectedTeam,
            },
        },
    },
};
const comparisonResponse = { ...response,
    divisions: { 'Division 1': { ...division, teams: { 'Team A': team, 'Team B': { ...team, name: 'Team B', recentStrengthGroup: null, finalPointsForecast: null } } } } };

describe('Strategy API', () => {
    beforeEach(() => { localStorage.clear(); vi.clearAllMocks(); setUnitFixedClockTime('2026-01-01T00:00:00Z'); vi.mocked(apiFetch).mockResolvedValue(response); });
    afterEach(() => { setUnitFixedClockTime(undefined); vi.restoreAllMocks(); });

    it('encodes both routes and isolates cached results by account and selection', async () => {
        vi.mocked(apiFetch).mockResolvedValue(comparisonResponse);
        await strategyApi.getTeamComparisons(comparison, 'account1');
        await strategyApi.getTeamComparisons(comparison, 'account1');
        await strategyApi.getTeamComparisons(comparison, 'account2');
        vi.mocked(apiFetch).mockResolvedValue(response);
        await strategyApi.getTableProjections(selection, 'account1');
        expect(apiFetch).toHaveBeenCalledTimes(3);
        expect(vi.mocked(apiFetch).mock.calls[0][1]).toBe('/strategy/team-comparisons?league=League+A&season=2026&team_division=Division+1&team_name=Team+A&opponent_team_name=Team+B');
        expect(vi.mocked(apiFetch).mock.calls[2][1]).toBe('/strategy/table-projections?league=League+A&season=2026&team_division=Division+1');
        expect(vi.mocked(apiFetch).mock.calls[0][5]).toBe('strategy');
    });

    it('counts fractional freshness from the original write and revalidates at the boundary', async () => {
        await strategyApi.getTableProjections(selection, 'account1');
        setUnitFixedClockTime('2026-01-01T00:29:59Z');
        await strategyApi.getTableProjections(selection, 'account1');
        expect(apiFetch).toHaveBeenCalledTimes(1);
        setUnitFixedClockTime('2026-01-01T00:30:00Z');
        await strategyApi.getTableProjections(selection, 'account1');
        expect(apiFetch).toHaveBeenCalledTimes(2);
    });

    it('never serves expired data when a refresh fails', async () => {
        await strategyApi.getTableProjections(selection, 'account1');
        setUnitFixedClockTime('2026-02-12T00:00:00Z');
        vi.mocked(apiFetch).mockRejectedValue(new Error('offline'));
        await expect(strategyApi.getTableProjections(selection, 'account1')).rejects.toThrow('offline');
    });

    it('does not cache an invalid successful response', async () => {
        vi.mocked(apiFetch).mockResolvedValue({ cache_expires_in_hours: -1 });
        await expect(strategyApi.getTableProjections(selection, 'account1')).rejects.toThrow('Invalid Strategy response');
        expect(localStorage.length).toBe(0);
    });
    it('contacts the backend on every call when freshness is zero and never returns an expired response after failure', async () => {
        vi.mocked(apiFetch).mockResolvedValueOnce({ ...response, cache_expires_in_hours: 0 });
        await strategyApi.getTableProjections(selection, 'account1');
        vi.mocked(apiFetch).mockRejectedValue(new Error('offline'));
        await expect(strategyApi.getTableProjections(selection, 'account1')).rejects.toThrow('offline');
        await expect(strategyApi.getTableProjections(selection, 'account1')).rejects.toThrow('offline');
        expect(apiFetch).toHaveBeenCalledTimes(3);
    });

    it('replaces an old schema in the same cache entry after a successful fetch', async () => {
        const key = `strategy_v1_${JSON.stringify(['account1', 'table-projections', 'league=League+A&season=2026&team_division=Division+1'])}`;
        localStorage.setItem(key, JSON.stringify({ schemaVersion: 2, timestamp: Date.parse('2026-01-01T00:00:00Z'), data: response }));
        vi.mocked(apiFetch).mockResolvedValue(forecastMetricsResponse);

        await expect(strategyApi.getTableProjections(selection, 'account1')).resolves.toEqual(forecastMetricsResponse);

        expect(apiFetch).toHaveBeenCalledOnce();
        expect(localStorage.length).toBe(1);
        expect(JSON.parse(localStorage.getItem(key) ?? '{}')).toMatchObject({ schemaVersion: 3, data: forecastMetricsResponse });
        await expect(strategyApi.getTableProjections(selection, 'account1')).resolves.toEqual(forecastMetricsResponse);
        expect(apiFetch).toHaveBeenCalledOnce();
    });

    it('keeps a fresh version 2 comparison in the cache', async () => {
        const params = 'league=League+A&season=2026&team_division=Division+1&team_name=Team+A&opponent_team_name=Team+B';
        const key = `strategy_v1_${JSON.stringify(['account1', 'team-comparisons', params])}`;
        localStorage.setItem(key, JSON.stringify({ schemaVersion: 2, timestamp: Date.parse('2026-01-01T00:00:00Z'), data: comparisonResponse }));

        await expect(strategyApi.getTeamComparisons(comparison, 'account1')).resolves.toEqual(comparisonResponse);
        expect(apiFetch).not.toHaveBeenCalled();
    });

    it('waits for the backend after freshness expires and stores the returned response', async () => {
        await strategyApi.getTableProjections(selection, 'account1');
        setUnitFixedClockTime('2026-01-01T00:30:00Z');
        const refreshed = { ...response, cache_expires_in_hours: 1 };
        vi.mocked(apiFetch).mockResolvedValue(refreshed);
        await expect(strategyApi.getTableProjections(selection, 'account1')).resolves.toEqual(refreshed);
        await strategyApi.getTableProjections(selection, 'account1');
        expect(apiFetch).toHaveBeenCalledTimes(2);
    });

    it('accepts a division whose strength group count is null', async () => {
        const withoutGroups = { ...response, divisions: { 'Division 1': { ...response.divisions['Division 1'], strengthGroupsCount: null } } };
        vi.mocked(apiFetch).mockResolvedValue(withoutGroups);
        await expect(strategyApi.getTableProjections(selection, 'account1')).resolves.toEqual(withoutGroups);
    });

    it.each([
        { ...response.divisions['Division 1'], strengthGroupsCount: 2.5 },
        { ...response.divisions['Division 1'], teamsLookbackPeriod: undefined },
        { ...response.divisions['Division 1'], bonusPointsPerMatchPlayed: 1 },
        { ...division, teams: { 'Team A': { ...projectedTeam, players: undefined } } },
        { ...division, teams: { 'Team A': { ...projectedTeam, points: 2 } } },
        { ...division, teams: { 'Team A': { ...projectedTeam, winPercentage: 50 } } },
        { ...division, teams: { 'Team A': { ...projectedTeam, players: { Ada: player } } } },
        { ...division, teams: { 'Team A': { ...projectedTeam, recentStrengthGroup: 1.5 } } },
        { ...division, teams: { 'Team A': { ...projectedTeam, finalPointsForecast: Infinity } } },
    ])('rejects a projection outside the backend wire contract %#', async invalidDivision => {
        vi.mocked(apiFetch).mockResolvedValue({ ...response, divisions: { 'Division 1': invalidDivision } });
        await expect(strategyApi.getTableProjections(selection, 'account1')).rejects.toThrow('Invalid Strategy response');
        expect(localStorage.length).toBe(0);
    });

    it.each([
        null, 'text', {}, { ...response, league: null }, { ...response, season: null },
        { ...response, cache_expires_in_hours: -1 }, { ...response, cache_expires_in_hours: '1' }, { ...response, cache_expires_in_hours: Infinity },
        { ...response, divisions: null }, { ...response, divisions: [] },
        { ...response, divisions: {} },
        { ...response, divisions: { 'Division 1': { ...response.divisions['Division 1'], teams: { team: null } } } },
        { ...response, divisions: { 'Division 1': { ...response.divisions['Division 1'], teams: { team: {} } } } },
        { ...response, divisions: { 'Division 1': { ...response.divisions['Division 1'], teams: { team: { recentStrengthGroup: 1, finalPointsForecast: 'bad' } } } } },
        { ...response, divisions: { 'Division 1': null } }, { ...response, divisions: { 'Division 1': 'text' } },
        { ...response, divisions: { 'Division 1': { ...response.divisions['Division 1'], name: null } } },
        { ...response, divisions: { 'Division 1': { ...response.divisions['Division 1'], strengthGroupsCount: 'two' } } },
        { ...response, divisions: { 'Division 1': { ...response.divisions['Division 1'], teams: null } } },
        { ...response, divisions: { 'Division 1': { ...response.divisions['Division 1'], teams: 1 } } },
        { ...response, divisions: { 'Division 1': { ...response.divisions['Division 1'], teams: { 'Team A': { ...team, recentStrengthGroup: 'bad' } } } } },
        { ...response, divisions: { 'Division 1': { ...response.divisions['Division 1'], teams: [] } } },
    ])('rejects malformed response %# without caching it', async malformed => {
        vi.mocked(apiFetch).mockResolvedValue(malformed);
        await expect(strategyApi.getTableProjections(selection, 'account1')).rejects.toThrow('Invalid Strategy response');
        expect(localStorage.length).toBe(0);
    });

    it('does not start a fetch for an already cancelled request', async () => {
        const controller = new AbortController();
        controller.abort();
        await expect(strategyApi.getTableProjections(selection, 'account1', controller.signal)).rejects.toMatchObject({ name: 'AbortError' });
        expect(apiFetch).not.toHaveBeenCalled();
    });

    it('passes the caller signal to the Strategy fetch', async () => {
        const controller = new AbortController();
        await strategyApi.getTableProjections(selection, 'account1', controller.signal);
        expect(vi.mocked(apiFetch).mock.calls[0][2]).toEqual({ signal: controller.signal });
    });

    it('rejects a malformed division even when another division is valid', async () => {
        vi.mocked(apiFetch).mockResolvedValue({ ...response, divisions: { ...response.divisions, invalid: null } });
        await expect(strategyApi.getTableProjections(selection, 'account1')).rejects.toThrow('Invalid Strategy response');
        expect(localStorage.length).toBe(0);
    });

    it('accepts an empty team collection in a table projection', async () => {
        const empty = { ...response, divisions: { 'Division 1': { ...response.divisions['Division 1'], teams: {} } } };
        vi.mocked(apiFetch).mockResolvedValue(empty);
        await expect(strategyApi.getTableProjections(selection, 'account1')).resolves.toEqual(empty);
    });

    it.each([
        {},
        { 'Team A': team },
        { 'Team A': team, 'Wrong': { ...team, name: 'Wrong' } },
        { 'Team A': team, 'Team B': { ...team, name: 'Team B' }, 'Extra': { ...team, name: 'Extra' } },
        { 'Team A': { ...team, name: null }, 'Team B': { ...team, name: 'Team B' } },
        { 'Team A': { ...team, players: 1 }, 'Team B': { ...team, name: 'Team B' } },
        { 'Team A': { ...team, playersWithUnknownStrengthCount: Infinity }, 'Team B': { ...team, name: 'Team B' } },
        { 'Team A': { ...team, played: Infinity }, 'Team B': { ...team, name: 'Team B' } },
        { 'Team A': { ...team, players: { Ada: player, Bob: { ...player, name: 'Bob', recentStrength: 'bad' } } }, 'Team B': { ...team, name: 'Team B' } },
        { 'Team A': { ...team, players: null }, 'Team B': { ...team, name: 'Team B' } },
        { 'Team A': { recentStrengthGroup: 1, finalPointsForecast: 5 }, 'Team B': { ...team, name: 'Team B' } },
        { 'Team A': { ...team, players: { Ada: { name: 'Ada' } } }, 'Team B': { ...team, name: 'Team B' } },
    ])('does not cache incomplete comparisons %#', async teams => {
        vi.mocked(apiFetch).mockResolvedValue({ ...response, divisions: { 'Division 1': { ...response.divisions['Division 1'], teams } } });
        await expect(strategyApi.getTeamComparisons(comparison, 'account1')).rejects.toThrow('Invalid Strategy response');
        expect(localStorage.length).toBe(0);
    });

    it.each([
        { ...response, league: 'Other' },
        { ...response, season: 'Other' },
        { ...response, divisions: { Other: response.divisions['Division 1'] } },
    ])('rejects a response for a different selection %#', async mismatched => {
        vi.mocked(apiFetch).mockResolvedValue(mismatched);
        await expect(strategyApi.getTableProjections(selection, 'account1')).rejects.toThrow('Invalid Strategy response');
        expect(localStorage.length).toBe(0);
    });

    it.each([
        { ...team, played: {} },
        { ...team, played: 1.5 },
        { ...team, winPercentage: 'bad' },
        { ...team, playersWithUnknownStrengthCount: null },
        { ...team, playersWithUnknownStrengthCount: 1.5 },
        { ...team, players: { Ada: { ...player, recentSetsPlayed: 'bad' } } },
        { ...team, players: { Ada: { ...player, recentSetsPlayed: 1.5 } } },
        { ...team, players: { Ada: { ...player, currentRanking: 1.5 } } },
        { ...team, players: { Ada: { ...player, normalisedRanking: 'bad' } } },
        { ...team, players: { Ada: null } },
        { ...team, players: { Ada: { ...player, name: null } } },
    ])('rejects comparison fields with incorrect types %#', async invalidTeam => {
        vi.mocked(apiFetch).mockResolvedValue({ ...response, divisions: { 'Division 1': { ...response.divisions['Division 1'], teams: { 'Team A': invalidTeam, 'Team B': { ...team, name: 'Team B' } } } } });
        await expect(strategyApi.getTeamComparisons(comparison, 'account1')).rejects.toThrow('Invalid Strategy response');
        expect(localStorage.length).toBe(0);
    });

    it('accepts a case-insensitive alphabetic season identity', async () => {
        vi.mocked(apiFetch).mockResolvedValue({ ...response, season: '2026-Nov' });
        await expect(strategyApi.getTableProjections({ ...selection, season: '2026-nov' }, 'account1')).resolves.toMatchObject({ season: '2026-Nov' });
    });

    it('accepts a projection with null comparison fields', async () => {
        await expect(strategyApi.getTableProjections(selection, 'account1')).resolves.toEqual(response);
    });

    it.each(['recentWinsPercentage', 'recentStrength'])('rejects invalid %s in a fresh projection before caching it', async field => {
        for (const invalid of [undefined, '62.5', Infinity]) {
            vi.mocked(apiFetch).mockResolvedValueOnce({
                ...response,
                divisions: { 'Division 1': { ...division, teams: { 'Team A': { ...projectedTeam, [field]: invalid } } } },
            });

            await expect(strategyApi.getTableProjections(selection, 'account1')).rejects.toThrow('Invalid Strategy response');
            expect(localStorage.length).toBe(0);
        }
    });

    it('fetches rather than using a cache entry dated in the future', async () => {
        await strategyApi.getTableProjections(selection, 'account1');
        setUnitFixedClockTime('2025-12-31T23:59:59Z');
        await strategyApi.getTableProjections(selection, 'account1');
        expect(apiFetch).toHaveBeenCalledTimes(2);
    });

    it('does not store a response when the caller cancels during the fetch', async () => {
        const controller = new AbortController();
        vi.mocked(apiFetch).mockImplementation(() => { controller.abort(); return Promise.resolve(response); });
        await expect(strategyApi.getTableProjections(selection, 'account1', controller.signal)).rejects.toMatchObject({ name: 'AbortError' });
        expect(localStorage.length).toBe(0);
    });

    it('returns a valid backend response when saving to storage fails', async () => {
        vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => { throw new Error('quota'); });
        vi.spyOn(console, 'warn').mockImplementation(() => undefined);
        await expect(strategyApi.getTableProjections(selection, 'account1')).resolves.toEqual(response);
        expect(apiFetch).toHaveBeenCalledOnce();
    });

    it('fetches from the backend when browser storage cannot be read', async () => {
        vi.spyOn(Storage.prototype, 'getItem').mockImplementationOnce(() => {
            throw new DOMException('Storage blocked', 'SecurityError');
        });
        const remove = vi.spyOn(Storage.prototype, 'removeItem');
        await expect(strategyApi.getTableProjections(selection, 'account1')).resolves.toEqual(response);
        expect(apiFetch).toHaveBeenCalledOnce();
        expect(remove).not.toHaveBeenCalled();
        await expect(strategyApi.getTableProjections(selection, 'account1')).resolves.toEqual(response);
        expect(apiFetch).toHaveBeenCalledOnce();
    });

    it('replaces a fresh cached projection that does not match the backend wire shape', async () => {
        const key = `strategy_v1_${JSON.stringify(['account1', 'table-projections', 'league=League+A&season=2026&team_division=Division+1'])}`;
        localStorage.setItem(key, JSON.stringify({ schemaVersion: 3, timestamp: Date.parse('2026-01-01T00:00:00Z'), data: comparisonResponse }));
        await expect(strategyApi.getTableProjections(selection, 'account1')).resolves.toEqual(response);
        expect(apiFetch).toHaveBeenCalledOnce();
        expect(JSON.parse(localStorage.getItem(key) ?? '{}')).toMatchObject({ data: response });
    });

    it('refreshes a cache entry with an invalid timestamp', async () => {
        const key = `strategy_v1_${JSON.stringify(['account1', 'table-projections', 'league=League+A&season=2026&team_division=Division+1'])}`;
        localStorage.setItem(key, JSON.stringify({ schemaVersion: 3, timestamp: 'invalid', data: response }).replace('"invalid"', '1e400'));
        await expect(strategyApi.getTableProjections(selection, 'account1')).resolves.toEqual(response);
        expect(apiFetch).toHaveBeenCalledOnce();
    });

});
