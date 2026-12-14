import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { setAuthTokenProvider, telemetry } from '../../../src/api/api';
import { fixtureAddressKey, matchPlanningApi } from '../../../src/api/matchPlanningApi';

vi.mock('../../../src/config/environment', () => ({ getConfig: () => ({ ApiGateWay: { ApiBaseUrl: 'https://api.test' } }) }));

const scope = { league: 'London +', season: '26%20', division: 'D#4', team_name: 'É 1' };
const address = { home_team: 'É 1', away_team: 'A+B%', fixture_date: '20261208' };
const other = { ...address, fixture_date: '20261215' };
const lock = { stored_match_date_time: 1796756400, version: 2 };
const first = { match_date_time: lock.stored_match_date_time, expected_version: null };
const snapshot = { ...address, ...lock, availability_requested: true, players_availability: { Jo: false }, match_lineup: ['Jo'] };
const base = 'https://api.test/match-planning/London%20%2B/26%2520/D%234/%C3%89%201/fixtures';
const dated = `${base}/%C3%89%201/A%2BB%25/20261208`;
const json = (body: unknown, status = 200) => Response.json(body, { status });
const fetchMock = vi.fn<typeof fetch>();
const token = vi.fn<() => Promise<string | null>>();

beforeEach(() => {
    fetchMock.mockReset();
    token.mockReset().mockResolvedValue('initial');
    setAuthTokenProvider(token);
    vi.stubGlobal('fetch', fetchMock);
    vi.spyOn(telemetry, 'log').mockImplementation(() => undefined);
});

afterEach(() => {
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
});

function expectCall(call: number, url: string, method?: string, body?: unknown) {
    expect(fetchMock).toHaveBeenNthCalledWith(call, url, expect.objectContaining({
        headers: { 'Content-Type': 'application/json', Authorization: 'Bearer initial' },
        ...(method ? { method, body: body === undefined ? undefined : JSON.stringify(body) } : {}),
    }));
}

describe('Match Planning gateway client', () => {
    it('reads an exact encoded team partition and rejects duplicate snapshots', async () => {
        fetchMock.mockResolvedValueOnce(json({ fixtures: [] }))
            .mockResolvedValueOnce(json({ fixtures: [snapshot] }))
            .mockResolvedValueOnce(json({ fixtures: [snapshot, snapshot] }));
        await expect(matchPlanningApi.listPlans(scope)).resolves.toEqual([]);
        await expect(matchPlanningApi.listPlans(scope)).resolves.toEqual([snapshot]);
        await expect(matchPlanningApi.listPlans(scope)).rejects.toThrow('could not be verified');
        expectCall(1, base);
    });

    it.each([
        null, [], {}, { fixtures: null }, { fixtures: [null] },
        ...[
            { home_team: 1 }, { home_team: '' }, { away_team: 1 }, { away_team: '' },
            { fixture_date: 20261208 }, { fixture_date: '2026120' }, { fixture_date: 'a20261208' }, { fixture_date: '20261208a' },
            { stored_match_date_time: 1.5 }, { version: '2' }, { version: 1.5 }, { version: 0 },
            { availability_requested: 'false' }, { players_availability: null },
            { players_availability: [true] }, { players_availability: { Jo: false, Pat: 'false' } },
            { match_lineup: {} }, { match_lineup: ['Jo', 1] },
        ].map(fields => ({ fixtures: [{ ...snapshot, ...fields }] })),
    ])('rejects malformed saved plans %j', async invalid => {
        fetchMock.mockResolvedValueOnce(json(invalid));
        await expect(matchPlanningApi.listPlans(scope)).rejects.toThrow('could not be verified');
    });

    it('accepts a null lineup when reading a saved fixture', async () => {
        const unpublished = { ...snapshot, match_lineup: null };
        fetchMock.mockResolvedValueOnce(json({ fixtures: [unpublished] }));
        await expect(matchPlanningApi.listPlans(scope)).resolves.toEqual([unpublished]);
    });

    it('sends first and saved locks in request and reply batches and ignores duplicate result addresses', async () => {
        const request = { ...address, ...first, requested: true };
        const saved = { ...address, ...lock };
        fetchMock.mockResolvedValueOnce(json({ results: [saved] }));
        const reply = { ...address, match_date_time: lock.stored_match_date_time, expected_version: 2, availability: false };
        const otherReply = { ...reply, ...other };
        fetchMock.mockResolvedValueOnce(json({
            results: [saved, saved, { ...other, code: 'no_op', version: null, stored_match_date_time: null }],
        }));
        const requested = await matchPlanningApi.setRequests(scope, [request]);
        expect(requested.get(fixtureAddressKey(address))).toMatchObject({ kind: 'saved', lock });
        const replied = await matchPlanningApi.setReplies(scope, 'É Jo', [reply, otherReply]);
        expect([...replied]).toEqual([[fixtureAddressKey(other), { kind: 'no-op', lock: null }]]);
        expectCall(1, `${base}/requests`, 'POST', { fixtures: [request] });
        expectCall(2, `${base}/replies`, 'POST', { player_name: 'É Jo', fixtures: [reply, otherReply] });
    });

    it('sends ordered names, moves kickoff using the old lock, and requires 204 for removal', async () => {
        fetchMock.mockResolvedValueOnce(json(lock)).mockResolvedValueOnce(json({ ...lock, version: 3 }))
            .mockResolvedValueOnce(new Response(null, { status: 204 })).mockResolvedValueOnce(json({}));
        await expect(matchPlanningApi.setLineup(scope, address, first, ['Jo', 'É Ana'])).resolves.toEqual({ kind: 'saved', lock });
        await expect(matchPlanningApi.updateKickoff(scope, address, lock, 1796760000)).resolves.toMatchObject({ kind: 'saved', lock: { version: 3 } });
        await expect(matchPlanningApi.deletePlan(scope, address, lock)).resolves.toEqual({ kind: 'deleted' });
        await expect(matchPlanningApi.deletePlan(scope, address, lock)).rejects.toThrow('Unexpected match planning response');
        expectCall(1, `${dated}/lineup`, 'PUT', { ...first, player_names: ['Jo', 'É Ana'] });
        expectCall(2, `${dated}/match-date-time`, 'PATCH', {
            old_match_date_time: lock.stored_match_date_time, new_match_date_time: 1796760000, expected_version: 2,
        });
        expectCall(3, `${dated}?old_match_date_time=1796756400&expected_version=2`, 'DELETE');
    });

    it('applies a matching conflict snapshot and rejects an inconsistent conflict as uncertain', async () => {
        const conflict = { ...address, code: 'optimistic_lock_conflict', current_fixture: snapshot };
        fetchMock.mockResolvedValueOnce(json(conflict, 409)).mockResolvedValueOnce(json({ ...conflict, ...other }, 409));
        await expect(matchPlanningApi.setLineup(scope, address, first, ['Jo'])).resolves.toEqual({ kind: 'conflict', current: snapshot });
        await expect(matchPlanningApi.deletePlan(scope, address, lock)).rejects.toThrow('could not be verified');
        expect(fetchMock).toHaveBeenCalledTimes(2);
    });

    it('keeps only submitted, well-formed results and accepts no-op locks and deleted conflicts', async () => {
        const requested = { ...address, ...first, requested: false };
        fetchMock.mockResolvedValueOnce(json({ results: [null, {}, { ...other, ...lock }, { ...address, ...lock, code: 'no_op' }] }))
            .mockResolvedValueOnce(json({ results: [{ ...address, code: 'no_op', version: null, stored_match_date_time: lock.stored_match_date_time }] }))
            .mockResolvedValueOnce(json({ results: [{ ...address, code: 'no_op', version: lock.version, stored_match_date_time: null }] }))
            .mockResolvedValueOnce(json({ results: [{ ...address, ...lock, code: 'unknown' }] }))
            .mockResolvedValueOnce(json({ ...address, code: 'optimistic_lock_conflict', current_fixture: null }, 409))
            .mockResolvedValueOnce(json({ ...address, code: 'optimistic_lock_conflict', current_fixture: { ...snapshot, ...other } }, 409))
            .mockResolvedValueOnce(json({ ...address, code: 'unknown', current_fixture: snapshot }, 409))
            .mockResolvedValueOnce(new Response('{invalid', { status: 409 }));
        await expect(matchPlanningApi.setRequests(scope, [requested])).resolves.toEqual(new Map([
            [fixtureAddressKey(address), { kind: 'no-op', lock: { ...address, ...lock, code: 'no_op' } }],
        ]));
        await expect(matchPlanningApi.setRequests(scope, [requested])).resolves.toEqual(new Map());
        await expect(matchPlanningApi.setRequests(scope, [requested])).resolves.toEqual(new Map());
        await expect(matchPlanningApi.setRequests(scope, [requested])).resolves.toEqual(new Map());
        await expect(matchPlanningApi.setLineup(scope, address, first, [])).resolves.toEqual({ kind: 'conflict', current: null });
        await expect(matchPlanningApi.setLineup(scope, address, first, [])).rejects.toThrow('could not be verified');
        await expect(matchPlanningApi.setLineup(scope, address, first, [])).rejects.toThrow('could not be verified');
        await expect(matchPlanningApi.setLineup(scope, address, first, [])).rejects.toThrow('could not be verified');
    });

    it('reacquires a token once and surfaces the second unauthorized response', async () => {
        token.mockResolvedValueOnce('old').mockResolvedValueOnce('new');
        fetchMock.mockResolvedValueOnce(json({ message: 'Expired' }, 401))
            .mockResolvedValueOnce(json({ message: 'Still unauthorized' }, 401));
        await expect(matchPlanningApi.setLineup(scope, address, first, ['Jo'])).rejects.toMatchObject({
            status: 401, message: 'Still unauthorized',
        });
        expect(fetchMock).toHaveBeenCalledTimes(2);
        expect(token).toHaveBeenCalledTimes(2);
        expect(fetchMock).toHaveBeenLastCalledWith(`${dated}/lineup`, expect.objectContaining({
            headers: { 'Content-Type': 'application/json', Authorization: 'Bearer new' },
        }));
    });

    it('sends a write only once on service failure or connection loss', async () => {
        fetchMock.mockResolvedValueOnce(json({ message: 'Unavailable' }, 503)).mockRejectedValueOnce(new TypeError('lost'));
        await expect(matchPlanningApi.setLineup(scope, address, first, ['Jo'])).rejects.toMatchObject({ status: 503 });
        expect(fetchMock).toHaveBeenCalledTimes(1);
        await expect(matchPlanningApi.setLineup(scope, address, first, ['Jo'])).rejects.toThrow('Connection error');
        expect(fetchMock).toHaveBeenCalledTimes(2);
    });
});
