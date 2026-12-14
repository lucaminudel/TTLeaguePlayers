import { StrictMode, type ReactNode } from 'react';
import { act, renderHook, waitFor } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { GeneralApiError } from '../../../src/api/api';
import type { PlanningScope, SavedPlan } from '../../../src/api/matchPlanningApi';
import type { Fixture } from '../../../src/service/league-season-processors/ActiveSeasonProcessor';
import { joinPlanningFixtures } from '../../../src/service/match-planning/matchPlanningFixtures';
import { useMatchPlanning } from '../../../src/hooks/useMatchPlanning';

const mocks = vi.hoisted(() => ({
    listPlans: vi.fn(), setRequests: vi.fn(), setReplies: vi.fn(), setLineup: vi.fn(),
    updateKickoff: vi.fn(), deletePlan: vi.fn(),
    submitFrontendEvent: vi.fn().mockResolvedValue(undefined),
}));
vi.mock('../../../src/api/matchPlanningApi', async (importOriginal) => ({
    ...await importOriginal<typeof import('../../../src/api/matchPlanningApi')>(),
    matchPlanningApi: { listPlans: mocks.listPlans, setRequests: mocks.setRequests,
        setReplies: mocks.setReplies, setLineup: mocks.setLineup,
        updateKickoff: mocks.updateKickoff, deletePlan: mocks.deletePlan },
}));
vi.mock('../../../src/service/frontend-diagnostics/FrontendEventQueue', () => ({
    submitFrontendEvent: mocks.submitFrontendEvent,
}));

const scope: PlanningScope = { league: 'League', season: '2026', division: 'Division', team_name: 'Team' };
const otherScope = { ...scope, team_name: 'Other' };
const fixture = (day: number): Fixture => ({
    homeTeam: 'Team', awayTeam: `Opponent ${String(day)}`, startDateTime: new Date(`2026-12-${String(day).padStart(2, '0')}T19:00:00Z`),
    venue: 'Hall', googleMapsUrl: null,
});
const fixtures = [fixture(10), fixture(11), fixture(12), fixture(13)];
const rows = joinPlanningFixtures(fixtures, new Map());
const plan = (index: number, values: Partial<SavedPlan> = {}): SavedPlan => ({
    ...rows[index].address, stored_match_date_time: rows[index].kickoff, version: 1,
    availability_requested: false, players_availability: { Another: false }, match_lineup: ['Another'], ...values,
});
const processor = () => ({
    getTeamFixtures: vi.fn().mockResolvedValue(fixtures),
    getTeamPlayers: vi.fn().mockResolvedValue(['Actor', 'Another']),
});
function deferred<T>() {
    let resolve!: (value: T) => void;
    let reject!: (reason: unknown) => void;
    const promise = new Promise<T>((yes, no) => { resolve = yes; reject = no; });
    return { promise, resolve, reject };
}
const ready = async (result: { current: { loading: boolean } }) => {
    await waitFor(() => { expect(result.current.loading).toBe(false); });
};

async function loadedPlanning() {
    const instance = processor();
    const pending = new Map<string, Promise<unknown>>();
    const hook = renderHook(({ team }) => useMatchPlanning(team, 'Actor', instance, pending), { initialProps: { team: scope } });
    await ready(hook.result);
    return { ...hook, pending };
}

describe('useMatchPlanning', () => {
    beforeEach(() => {
        vi.clearAllMocks();
        mocks.listPlans.mockReset().mockResolvedValue([]);
        mocks.setRequests.mockReset();
        mocks.setReplies.mockReset();
        mocks.setLineup.mockReset();
        mocks.updateKickoff.mockReset();
        mocks.deletePlan.mockReset();
    });

    it('applies saved and no-op locks while replacing full and null conflicts independently', async () => {
        const old = rows.map((_, i) => plan(i, i === 1 ? { availability_requested: true } : {}));
        mocks.listPlans.mockResolvedValue(old);
        const newer = plan(2, { version: 8, availability_requested: true, players_availability: { Actor: false } });
        mocks.setRequests.mockResolvedValue(new Map([
            [rows[0].key, { kind: 'saved', lock: { stored_match_date_time: rows[0].kickoff, version: 2 } }],
            [rows[1].key, { kind: 'no-op', lock: { stored_match_date_time: rows[1].kickoff, version: 3 } }],
            [rows[2].key, { kind: 'conflict', current: newer }],
            [rows[3].key, { kind: 'conflict', current: null }],
        ]));
        const processorInstance = processor();
        const pending = new Map<string, Promise<unknown>>();
        const { result } = renderHook(() => useMatchPlanning(scope, 'Actor', processorInstance, pending));
        await ready(result);
        let outcome: Awaited<ReturnType<typeof result.current.saveRequests>>;
        await act(async () => { outcome = await result.current.saveRequests(rows.map(row => ({ fixture: row, value: true }))); });
        expect(outcome?.saved).toEqual([rows[0].key]);
        expect(outcome?.settled).toContain(rows[1].key);
        expect(outcome?.conflicted).toEqual([rows[2].key, rows[3].key]);
        expect(outcome?.failed).toEqual([rows[2].key, rows[3].key]);
        expect(outcome?.message).toMatch(/Another update changed a saved plan/);
        expect(result.current.plans?.get(rows[0].key)).toEqual({ ...old[0], availability_requested: true, version: 2 });
        expect(result.current.plans?.get(rows[1].key)).toEqual({ ...old[1], version: 3 });
        expect(result.current.plans?.get(rows[2].key)).toEqual(newer);
        expect(result.current.plans?.has(rows[3].key)).toBe(false);
        expect(mocks.setRequests).toHaveBeenCalledTimes(1);
    });

    it('reconciles an uncertain write with a fresh read without replaying it', async () => {
        mocks.listPlans.mockResolvedValueOnce([plan(0)]).mockResolvedValueOnce([plan(0, { version: 2, availability_requested: true })]);
        mocks.setRequests.mockRejectedValueOnce(new GeneralApiError('Server unavailable', 503));
        const instance = processor();
        const pending = new Map<string, Promise<unknown>>();
        const { result } = renderHook(() => useMatchPlanning(scope, 'Actor', instance, pending));
        await ready(result);
        let outcome: Awaited<ReturnType<typeof result.current.saveRequests>>;
        await act(async () => { outcome = await result.current.saveRequests([{ fixture: rows[0], value: true }]); });
        expect(mocks.setRequests).toHaveBeenCalledTimes(1);
        expect(mocks.listPlans).toHaveBeenCalledTimes(2);
        expect(result.current.plans?.get(rows[0].key)?.availability_requested).toBe(true);
        expect(outcome?.saved).toEqual([]);
        expect(outcome?.settled).toContain(rows[0].key);
        expect(outcome?.message).toBe('Saved plans were reloaded and contain your changes.');
    });

    it('settles an already-withdrawn request without a saved plan and verifies a mismatched no-op without replaying it', async () => {
        const existing = plan(1, { availability_requested: true });
        mocks.listPlans.mockResolvedValue([existing]);
        mocks.setRequests.mockResolvedValue(new Map(rows.slice(0, 2).map(row => [row.key, { kind: 'no-op', lock: null }])));
        const { result } = await loadedPlanning();

        await act(async () => {
            const report = await result.current.saveRequests(rows.slice(0, 2).map(row => ({ fixture: row, value: false })));
            expect(report).toMatchObject({ saved: [], settled: [rows[0].key], unresolved: [rows[1].key], failed: [],
                message: 'Saved plans were reloaded. Check the outstanding changes before retrying.' });
        });
        expect(mocks.setRequests).toHaveBeenCalledOnce();
        expect(mocks.listPlans).toHaveBeenCalledTimes(2);
        expect(result.current.plans?.has(rows[0].key)).toBe(false);
        expect(result.current.plans?.get(rows[1].key)).toEqual(existing);
    });

    it('settles a planless withdrawal without a recovery read', async () => {
        const row = rows[0];
        mocks.setRequests.mockResolvedValueOnce(new Map([[row.key, { kind: 'no-op', lock: null }]]));
        const { result } = await loadedPlanning();
        await act(async () => {
            expect(await result.current.saveRequests([{ fixture: row, value: false }])).toMatchObject({
                settled: [row.key], saved: [], failed: [], unresolved: [],
            });
        });
        expect(mocks.listPlans).toHaveBeenCalledOnce();
        expect(result.current.plans?.has(row.key)).toBe(false);
    });

    it('confirms a recovered reply and keeps confirmed batch results when an earlier result is missing', async () => {
        const earlier = rows[0];
        const later = rows[1];
        const recoveredReply = plan(0, { version: 2, players_availability: { Actor: false } });
        const savedReply = plan(1, { version: 2, players_availability: { Actor: true } });
        mocks.listPlans.mockResolvedValueOnce([plan(0), plan(1)]).mockResolvedValueOnce([recoveredReply, savedReply]);
        mocks.setReplies.mockResolvedValueOnce(new Map([[later.key, { kind: 'saved', lock: {
            stored_match_date_time: savedReply.stored_match_date_time, version: savedReply.version,
        } }]]));
        const { result } = await loadedPlanning();
        await act(async () => {
            expect(await result.current.saveReplies([{ fixture: earlier, value: false }, { fixture: later, value: true }])).toMatchObject({
                saved: [later.key], settled: [later.key, earlier.key], failed: [], unresolved: [],
            });
        });
        expect(mocks.setReplies).toHaveBeenCalledOnce();
        expect(result.current.plans?.get(earlier.key)).toEqual(recoveredReply);
        expect(result.current.plans?.get(later.key)).toEqual(savedReply);
    });

    it('blocks an empty batch and preserves the saved reply if the server rejects a change', async () => {
        const existing = plan(0, { players_availability: { Actor: true, Another: false } });
        mocks.listPlans.mockResolvedValue([existing]);
        mocks.setReplies.mockRejectedValueOnce(new GeneralApiError('Invalid reply', 400));
        const { result } = await loadedPlanning();

        await act(async () => { expect(await result.current.saveReplies([])).toBeUndefined(); });
        expect(mocks.setReplies).not.toHaveBeenCalled();
        await act(async () => {
            expect(await result.current.saveReplies([{ fixture: rows[0], value: false }])).toMatchObject({
                failed: [rows[0].key], unresolved: [], message: 'Invalid reply',
            });
        });
        expect(result.current.plans?.get(rows[0].key)).toEqual(existing);
        expect(mocks.listPlans).toHaveBeenCalledOnce();
    });

    it('blocks another write while a save is pending and updates only the submitting player’s reply', async () => {
        const existing = plan(0, { availability_requested: true });
        const lock = { stored_match_date_time: existing.stored_match_date_time, version: 2 };
        const write = deferred<Map<string, { kind: 'saved'; lock: typeof lock }>>();
        mocks.listPlans.mockResolvedValue([existing]);
        mocks.setReplies.mockReturnValueOnce(write.promise);
        const { result, pending } = await loadedPlanning();
        const reply = { fixture: rows[0], value: false };
        let operation: ReturnType<typeof result.current.saveReplies> | undefined;
        act(() => { operation = result.current.saveReplies([reply]); });
        await waitFor(() => { expect(mocks.setReplies).toHaveBeenCalledOnce(); });
        expect(result.current.busy).toBe(true);

        await act(async () => { expect(await result.current.saveRequests([{ fixture: rows[1], value: true }])).toBeUndefined(); });
        expect(mocks.setRequests).not.toHaveBeenCalled();
        await act(async () => {
            write.resolve(new Map([[rows[0].key, { kind: 'saved', lock }]]));
            expect(await operation).toMatchObject({ saved: [rows[0].key], settled: [rows[0].key] });
        });
        expect(result.current.busy).toBe(false);
        expect(pending.size).toBe(0);
        expect(result.current.plans?.get(rows[0].key)).toEqual({ ...existing, ...lock, players_availability: { Another: false, Actor: false } });
    });

    it('pauses writes during a refresh and uses the refreshed lock afterward', async () => {
        const initial = plan(0);
        const refreshed = plan(0, { version: 5 });
        const read = deferred<SavedPlan[]>();
        mocks.listPlans.mockResolvedValueOnce([initial]).mockReturnValueOnce(read.promise);
        const { result } = await loadedPlanning();
        const change = { fixture: rows[0], value: true };
        let refresh: Promise<void> | undefined;
        act(() => { refresh = result.current.reload(); });

        await act(async () => { expect(await result.current.saveRequests([change])).toBeUndefined(); });
        expect(mocks.setRequests).not.toHaveBeenCalled();
        await act(async () => { read.resolve([refreshed]); await refresh; });

        mocks.setRequests.mockResolvedValueOnce(new Map([[rows[0].key, { kind: 'saved', lock: {
            stored_match_date_time: refreshed.stored_match_date_time, version: 6,
        } }]]));
        await act(async () => { await result.current.saveRequests([change]); });
        expect(mocks.setRequests).toHaveBeenCalledExactlyOnceWith(scope, [{
            ...rows[0].address, match_date_time: refreshed.stored_match_date_time, expected_version: 5, requested: true,
        }]);
    });

    it('pauses writes when recovery fails, and allows them after a successful reload', async () => {
        mocks.listPlans.mockResolvedValueOnce([plan(0)]).mockRejectedValueOnce(new Error('offline')).mockResolvedValueOnce([plan(0)]);
        mocks.setReplies.mockRejectedValueOnce(new GeneralApiError('Server unavailable', 503));
        const instance = processor();
        const pending = new Map<string, Promise<unknown>>();
        const { result } = renderHook(() => useMatchPlanning(scope, 'Actor', instance, pending));
        await ready(result);
        await act(async () => { await result.current.saveReplies([{ fixture: rows[0], value: false }]); });
        expect(result.current.saveVerificationFailed).toBe(true);
        await act(async () => { await result.current.saveReplies([{ fixture: rows[0], value: false }]); });
        expect(mocks.setReplies).toHaveBeenCalledTimes(1);
        await act(async () => { await result.current.reload(); });
        expect(result.current.saveVerificationFailed).toBeFalsy();
        expect(result.current.plans?.get(rows[0].key)).toEqual(plan(0));
    });

    it('publishes an ordered lineup with the saved lock while preserving requests and replies', async () => {
        const saved = plan(0, { version: 4, availability_requested: true });
        mocks.listPlans.mockResolvedValue([saved]);
        mocks.setLineup.mockResolvedValue({ kind: 'saved', lock: { stored_match_date_time: rows[0].kickoff, version: 5 } });
        const instance = processor();
        const pending = new Map<string, Promise<unknown>>();
        const { result } = renderHook(() => useMatchPlanning(scope, 'Actor', instance, pending));
        await ready(result);
        await act(async () => { await result.current.saveLineup(rows[0], ['Another', 'Actor']); });
        expect(mocks.setLineup).toHaveBeenCalledWith(scope, rows[0].address,
            { match_date_time: saved.stored_match_date_time, expected_version: 4 }, ['Another', 'Actor']);
        expect(result.current.plans?.get(rows[0].key)).toEqual({ ...saved, version: 5, match_lineup: ['Another', 'Actor'] });
    });

    it.each([
        { names: ['Another', 'Actor'], observed: ['Another', 'Actor'], confirmed: true },
        { names: ['Another', 'Actor'], observed: ['Actor', 'Another'], confirmed: false },
        { names: [], observed: null, confirmed: true },
        { names: [], observed: ['Another'], confirmed: false },
        { names: [], observed: undefined, confirmed: false },
    ])('reconciles an uncertain lineup write against the ordered saved lineup ($names, $observed)', async ({ names, observed, confirmed }) => {
        const initial = plan(0, { availability_requested: true });
        const current = observed === undefined ? undefined : { ...initial, version: 2, match_lineup: observed };
        mocks.listPlans.mockResolvedValueOnce([initial]).mockResolvedValueOnce(current ? [current] : []);
        mocks.setLineup.mockRejectedValueOnce(new GeneralApiError('Connection error'));
        const instance = processor();
        const pending = new Map<string, Promise<unknown>>();
        const { result } = renderHook(() => useMatchPlanning(scope, 'Actor', instance, pending));
        await ready(result);
        const row = { ...rows[0], saved: initial };

        await act(async () => {
            const report = await result.current.saveLineup(row, names);
            expect(report?.saved).toEqual([]);
            expect(report?.settled).toEqual(confirmed ? [row.key] : []);
            expect(report?.unresolved).toEqual(confirmed ? [] : [row.key]);
        });

        expect(mocks.setLineup).toHaveBeenCalledOnce();
        expect(result.current.plans?.get(row.key)).toEqual(current);
    });

    it('keeps the saved lineup and skips recovery after a definite validation failure', async () => {
        const initial = plan(0);
        mocks.listPlans.mockResolvedValueOnce([initial]);
        mocks.setLineup.mockRejectedValueOnce(new GeneralApiError('Invalid lineup', 400));
        const instance = processor();
        const pending = new Map<string, Promise<unknown>>();
        const { result } = renderHook(() => useMatchPlanning(scope, 'Actor', instance, pending));
        await ready(result);
        await act(async () => {
            const report = await result.current.saveLineup(rows[0], ['Actor']);
            expect(report?.failed).toEqual([rows[0].key]);
            expect(report?.unresolved).toEqual([]);
            expect(report?.message).toBe('Invalid lineup');
        });
        expect(mocks.listPlans).toHaveBeenCalledOnce();
        expect(result.current.plans?.get(rows[0].key)).toEqual(initial);
    });

    it('allows three roster members and blocks empty, duplicate, unknown, or oversized new lineups', async () => {
        const instance = processor();
        instance.getTeamPlayers.mockResolvedValue(['Actor', 'Another', 'Third', 'Fourth']);
        const pending = new Map<string, Promise<unknown>>();
        const { result } = renderHook(() => useMatchPlanning(scope, 'Actor', instance, pending));
        await ready(result);

        for (const names of [[], ['Actor', 'Actor'], ['Unknown'], ['Actor', 'Another', 'Third', 'Fourth']]) {
            await act(async () => { await result.current.saveLineup(rows[0], names); });
        }
        expect(mocks.setLineup).not.toHaveBeenCalled();
        await act(async () => {
            expect(await result.current.saveLineup({ ...rows[0], saved: plan(0, { match_lineup: null }) }, [])).toBeUndefined();
        });
        expect(mocks.setLineup).not.toHaveBeenCalled();

        mocks.setLineup.mockResolvedValueOnce({ kind: 'saved', lock: { stored_match_date_time: rows[0].kickoff, version: 1 } });
        const names = ['Third', 'Actor', 'Another'];
        await act(async () => { await result.current.saveLineup(rows[0], names); });
        expect(mocks.setLineup).toHaveBeenCalledExactlyOnceWith(scope, rows[0].address,
            { match_date_time: rows[0].kickoff, expected_version: null }, names);
        expect(result.current.plans?.get(rows[0].key)?.match_lineup).toEqual(names);
    });

    it('uses the current lineup and lock from a conflict for the next explicit save', async () => {
        const initial = plan(0);
        const current = plan(0, { version: 2, match_lineup: ['Actor'] });
        mocks.listPlans.mockResolvedValueOnce([initial]);
        mocks.setLineup.mockResolvedValueOnce({ kind: 'conflict', current });
        const instance = processor();
        const pending = new Map<string, Promise<unknown>>();
        const { result } = renderHook(() => useMatchPlanning(scope, 'Actor', instance, pending));
        await ready(result);

        await act(async () => {
            const report = await result.current.saveLineup({ ...rows[0], saved: initial }, []);
            expect(report?.conflicted).toEqual([rows[0].key]);
            expect(report?.message).toMatch(/Another update changed this lineup/);
        });
        expect(result.current.plans?.get(rows[0].key)).toEqual(current);
        expect(mocks.listPlans).toHaveBeenCalledOnce();

        mocks.setLineup.mockResolvedValueOnce({ kind: 'saved', lock: { stored_match_date_time: rows[0].kickoff, version: 3 } });
        await act(async () => { await result.current.saveLineup({ ...rows[0], saved: current }, []); });
        expect(mocks.setLineup).toHaveBeenLastCalledWith(scope, rows[0].address,
            { match_date_time: rows[0].kickoff, expected_version: 2 }, []);
        expect(result.current.plans?.get(rows[0].key)).toEqual({ ...current, version: 3, match_lineup: null });
    });

    it.each([
        ['batch', true], ['batch', false], ['lineup', true], ['lineup', false], ['maintenance', true], ['maintenance', false],
    ] as const)('discards a delayed %s result after switching teams (success: %s)', async (kind, success) => {
        const initial = plan(0);
        const other = plan(1, { version: 9 });
        const delayed = deferred<unknown>();
        const apiWrite = kind === 'batch' ? mocks.setRequests : kind === 'lineup' ? mocks.setLineup : mocks.deletePlan;
        mocks.listPlans.mockResolvedValueOnce([initial]).mockResolvedValueOnce([other]);
        apiWrite.mockReturnValueOnce(delayed.promise);
        const { result, rerender, pending } = await loadedPlanning();
        const row = { ...rows[0], saved: initial };
        let operation: Promise<unknown> | undefined;
        act(() => {
            operation = kind === 'batch' ? result.current.saveRequests([{ fixture: row, value: true }])
                : kind === 'lineup' ? result.current.saveLineup(row, ['Actor'])
                    : result.current.maintain(row, 'remove');
        });
        await waitFor(() => { expect(apiWrite).toHaveBeenCalledOnce(); });
        rerender({ team: otherScope });
        await ready(result);
        await act(async () => {
            if (!success) {
                delayed.reject(new GeneralApiError('Connection lost', 503));
            } else {
                const saved = { kind: 'saved', lock: { stored_match_date_time: row.kickoff, version: 2 } };
                const outcome = kind === 'batch' ? new Map([[row.key, saved]]) : kind === 'lineup' ? saved : { kind: 'deleted' };
                delayed.resolve(outcome);
            }
            expect(await operation).toBeUndefined();
        });
        expect(result.current.plans?.get(rows[1].key)).toEqual(other);
        expect(result.current.plans?.has(row.key)).toBe(false);
        expect(mocks.listPlans).toHaveBeenCalledTimes(2);
        expect(pending.size).toBe(0);
    });

    it.each([
        ['batch', true], ['batch', false], ['maintenance', true], ['maintenance', false],
    ] as const)('discards a delayed %s recovery read after switching teams (success: %s)', async (kind, success) => {
        const initial = plan(0);
        const other = plan(1, { version: 9 });
        const read = deferred<SavedPlan[]>();
        mocks.listPlans.mockResolvedValueOnce([initial]).mockReturnValueOnce(read.promise).mockResolvedValueOnce([other]);
        const apiWrite = kind === 'batch' ? mocks.setRequests : mocks.deletePlan;
        apiWrite.mockRejectedValueOnce(new GeneralApiError('Response lost', 503));
        const { result, rerender, pending } = await loadedPlanning();
        const row = { ...rows[0], saved: initial };
        let operation: Promise<unknown> | undefined;
        act(() => {
            operation = kind === 'batch' ? result.current.saveRequests([{ fixture: row, value: true }]) : result.current.maintain(row, 'remove');
        });
        await waitFor(() => { expect(mocks.listPlans).toHaveBeenCalledTimes(2); });
        rerender({ team: otherScope });
        await ready(result);

        await act(async () => {
            if (success) read.resolve([plan(0, { version: 2, availability_requested: true })]);
            else read.reject(new Error('Still offline'));
            expect(await operation).toBeUndefined();
        });
        expect(result.current.planError).toBeUndefined();
        expect(result.current.plans?.get(rows[1].key)).toEqual(other);
        expect(result.current.plans?.has(row.key)).toBe(false);
        expect(apiWrite).toHaveBeenCalledOnce();
        expect(pending.size).toBe(0);
    });

    it.each([
        { name: 'version changed', current: plan(0, { version: 2 }) },
        { name: 'kickoff changed', current: plan(0, { stored_match_date_time: rows[0].kickoff + 60 }) },
        { name: 'plan removed', current: undefined },
    ])('rejects maintenance against a captured plan when the $name', async ({ current }) => {
        mocks.listPlans.mockResolvedValue(current ? [current] : []);
        const { result } = await loadedPlanning();
        await act(async () => {
            expect(await result.current.maintain(rows[0], 'remove')).toBeUndefined();
            expect(await result.current.maintain({ ...rows[0], saved: plan(0) }, 'remove')).toEqual({
                kind: 'failed', message: 'The saved fixture changed. Review the current plan.',
            });
        });
        expect(mocks.deletePlan).not.toHaveBeenCalled();
        expect(mocks.updateKickoff).not.toHaveBeenCalled();
        expect(mocks.listPlans).toHaveBeenCalledOnce();
    });

    it.each(['conflict', 'definite rejection', 'different kickoff', 'lost response'] as const)(
        'preserves or refreshes the stored plan after a maintenance %s without replaying the write', async failure => {
            const initial = plan(0, { availability_requested: true });
            const refreshed = plan(0, { version: 3, stored_match_date_time: rows[0].kickoff + 900 });
            const row = { ...rows[0], kickoff: rows[0].kickoff + 600, saved: initial };
            mocks.listPlans.mockResolvedValueOnce([initial]).mockResolvedValueOnce([refreshed]);
            const update = mocks.updateKickoff;
            let message: string;
            if (failure === 'conflict') {
                update.mockResolvedValueOnce({ kind: 'conflict', current: null });
                message = 'Someone else changed this fixture. Review the current plan.';
            } else if (failure === 'definite rejection') {
                update.mockRejectedValueOnce(new GeneralApiError('Invalid kickoff', 400));
                message = 'Invalid kickoff';
            } else if (failure === 'different kickoff') {
                update.mockResolvedValueOnce({ kind: 'saved', lock: { stored_match_date_time: refreshed.stored_match_date_time, version: 2 } });
                message = 'The response did not confirm the new kickoff.';
            } else {
                update.mockRejectedValueOnce(new GeneralApiError('Response lost', 503));
                message = 'Response lost';
            }
            const { result } = await loadedPlanning();
            await act(async () => { expect(await result.current.maintain(row, 'kickoff')).toEqual({ kind: 'failed', message }); });

            const recovered = failure === 'different kickoff' || failure === 'lost response';
            expect(result.current.plans?.get(row.key)).toEqual(recovered ? refreshed : failure === 'conflict' ? undefined : initial);
            expect(mocks.listPlans).toHaveBeenCalledTimes(recovered ? 2 : 1);
            expect(update).toHaveBeenCalledExactlyOnceWith(scope, row.address,
                { stored_match_date_time: initial.stored_match_date_time, version: initial.version }, row.kickoff);
            expect(mocks.deletePlan).not.toHaveBeenCalled();
        },
    );

    it('pauses maintenance when an uncertain removal cannot be verified', async () => {
        const initial = plan(0);
        const row = { ...rows[0], saved: initial };
        mocks.listPlans.mockResolvedValueOnce([initial]).mockRejectedValueOnce(new Error('Still offline'));
        mocks.deletePlan.mockRejectedValueOnce(new GeneralApiError('Response lost', 503));
        const { result } = await loadedPlanning();
        await act(async () => {
            expect(await result.current.maintain(row, 'remove')).toEqual({ kind: 'failed', message: 'Response lost' });
        });
        expect(result.current.saveVerificationFailed).toBe(true);
        expect(result.current.plans?.get(row.key)).toEqual(initial);
        await act(async () => { expect(await result.current.maintain(row, 'remove')).toBeUndefined(); });
        expect(mocks.deletePlan).toHaveBeenCalledExactlyOnceWith(scope, row.address,
            { stored_match_date_time: initial.stored_match_date_time, version: initial.version });
        expect(mocks.listPlans).toHaveBeenCalledTimes(2);
    });

    it('updates only the moved fixture and uses its confirmed kickoff and version on the next write', async () => {
        const initial = plan(0, { availability_requested: true });
        const other = plan(1);
        const row = { ...rows[0], kickoff: rows[0].kickoff + 600, saved: initial };
        const updated = { ...initial, stored_match_date_time: row.kickoff, version: 2 };
        mocks.listPlans.mockResolvedValueOnce([initial, other]);
        mocks.updateKickoff.mockResolvedValueOnce({ kind: 'saved', lock: { stored_match_date_time: row.kickoff, version: 2 } });
        const { result } = await loadedPlanning();
        await act(async () => { expect(await result.current.maintain(row, 'kickoff')).toEqual({ kind: 'saved' }); });
        expect(result.current.plans?.get(row.key)).toEqual(updated);
        expect(result.current.plans?.get(rows[1].key)).toEqual(other);
        expect(mocks.listPlans).toHaveBeenCalledOnce();

        mocks.setLineup.mockResolvedValueOnce({ kind: 'saved', lock: { stored_match_date_time: row.kickoff, version: 3 } });
        await act(async () => { await result.current.saveLineup({ ...row, saved: updated }, ['Actor']); });
        expect(mocks.setLineup).toHaveBeenCalledExactlyOnceWith(scope, row.address,
            { match_date_time: row.kickoff, expected_version: 2 }, ['Actor']);
    });

    it('drops only the confirmed deleted plan without reloading or changing the other fixture', async () => {
        const initial = plan(0);
        const other = plan(1);
        const row = { ...rows[0], saved: initial };
        mocks.listPlans.mockResolvedValueOnce([initial, other]);
        mocks.deletePlan.mockResolvedValueOnce({ kind: 'deleted' });
        const { result } = await loadedPlanning();
        await act(async () => { expect(await result.current.maintain(row, 'remove')).toEqual({ kind: 'deleted' }); });
        expect(result.current.plans?.has(row.key)).toBe(false);
        expect(result.current.plans?.get(rows[1].key)).toEqual(other);
        expect(mocks.listPlans).toHaveBeenCalledOnce();
    });

    it('suppresses actions and reports a scoped diagnostic when the actor is missing', async () => {
        const instance = processor();
        instance.getTeamPlayers.mockResolvedValue(['Another']);
        const pending = new Map<string, Promise<unknown>>();
        const { result } = renderHook(() => useMatchPlanning(scope, 'Actor', instance, pending));
        await ready(result);
        expect(result.current.actor).toBeUndefined();
        await act(async () => { await result.current.saveReplies([{ fixture: rows[0], value: true }]); });
        expect(mocks.setReplies).not.toHaveBeenCalled();
        expect(mocks.submitFrontendEvent).toHaveBeenCalledTimes(1);
        expect(JSON.stringify(mocks.submitFrontendEvent.mock.calls)).not.toContain('Actor');
    });

    it('resolves duplicate roster entries to one distinct exact actor name', async () => {
        const instance = processor();
        instance.getTeamPlayers.mockResolvedValue(['Actor', 'Actor']);
        const pending = new Map<string, Promise<unknown>>();
        const { result } = renderHook(() => useMatchPlanning(scope, 'Actor', instance, pending));
        await ready(result);
        expect(result.current.actor).toBe('Actor');
        expect(mocks.submitFrontendEvent).not.toHaveBeenCalled();
    });

    it('does not report a roster failure as a confirmed mismatch', async () => {
        const instance = processor();
        instance.getTeamPlayers.mockRejectedValue(new Error('roster offline'));
        const pending = new Map<string, Promise<unknown>>();
        const { result } = renderHook(() => useMatchPlanning(scope, 'Actor', instance, pending));
        await ready(result);
        expect(result.current.rosterError).toBeTruthy();
        expect(result.current.actor).toBeUndefined();
        await act(async () => { expect(await result.current.saveLineup(rows[0], ['Actor'])).toBeUndefined(); });
        expect(mocks.setLineup).not.toHaveBeenCalled();
        expect(mocks.submitFrontendEvent).not.toHaveBeenCalled();
    });

    it('ignores a delayed read from an unmounted session and survives Strict Mode restart', async () => {
        const delayed = deferred<SavedPlan[]>();
        mocks.listPlans.mockImplementation((s: PlanningScope) => s.team_name === 'Team' ? delayed.promise : Promise.resolve([plan(1)]));
        const instance = processor();
        const pending = new Map<string, Promise<unknown>>();
        const wrapper = ({ children }: { children: ReactNode }) => <StrictMode>{children}</StrictMode>;
        const old = renderHook(() => useMatchPlanning(scope, 'Actor', instance, pending), { wrapper });
        old.unmount();
        const current = renderHook(() => useMatchPlanning(otherScope, 'Actor', instance, pending), { wrapper });
        await ready(current.result);
        await act(async () => { delayed.resolve([plan(0)]); await delayed.promise; });
        expect(current.result.current.plans?.has(rows[1].key)).toBe(true);
        expect(current.result.current.plans?.has(rows[0].key)).toBe(false);
    });

    it('waits for an earlier write on returning to the same scope before reading plans', async () => {
        const write = deferred<Map<string, { kind: 'saved'; lock: { stored_match_date_time: number; version: number } }>>();
        mocks.setRequests.mockReturnValue(write.promise);
        const instance = processor();
        const pending = new Map<string, Promise<unknown>>();
        const first = renderHook(() => useMatchPlanning(scope, 'Actor', instance, pending));
        await ready(first.result);
        let operation: Promise<unknown> | undefined;
        act(() => { operation = first.result.current.saveRequests([{ fixture: rows[0], value: true }]); });
        await waitFor(() => { expect(mocks.setRequests).toHaveBeenCalledTimes(1); });
        first.unmount();
        const other = renderHook(() => useMatchPlanning(otherScope, 'Actor', instance, pending));
        await ready(other.result);
        other.unmount();
        const beforeReturn = mocks.listPlans.mock.calls.length;
        const returning = renderHook(() => useMatchPlanning(scope, 'Actor', instance, pending));
        expect(mocks.listPlans).toHaveBeenCalledTimes(beforeReturn);
        await act(async () => {
            write.resolve(new Map([[rows[0].key, { kind: 'saved', lock: { stored_match_date_time: rows[0].kickoff, version: 1 } }]]));
            await operation;
        });
        await ready(returning.result);
        expect(mocks.listPlans).toHaveBeenCalledTimes(beforeReturn + 1);
    });
});
