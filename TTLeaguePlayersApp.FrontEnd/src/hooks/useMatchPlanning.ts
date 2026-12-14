import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react';
import { GeneralApiError } from '../api/api';
import { fixtureAddressKey, matchPlanningApi } from '../api/matchPlanningApi';
import type { PlanningLock, PlanningScope, SavedPlan } from '../api/matchPlanningApi';
import type { ActiveSeasonProcessor, Fixture } from '../service/league-season-processors/ActiveSeasonProcessor';
import type { PlanningFixture } from '../service/match-planning/matchPlanningFixtures';
import { submitFrontendEvent } from '../service/frontend-diagnostics/FrontendEventQueue';

export interface AvailabilityChange {
    fixture: PlanningFixture;
    value: boolean;
}

export interface PlanningSaveReport {
    saved: string[];
    settled: string[];
    conflicted: string[];
    failed: string[];
    unresolved: string[];
    message?: string;
}

type MaintenanceResult = { kind: 'saved' | 'deleted' } | { kind: 'failed'; message: string };

interface PlanChange {
    fixture: PlanningFixture;
    apply: (plan: SavedPlan) => SavedPlan;
    matches: (plan: SavedPlan | undefined) => boolean;
}

interface SessionData {
    schedule?: Fixture[];
    roster?: string[];
    plans?: Map<string, SavedPlan>;
    scheduleError?: string;
    rosterError?: string;
    planError?: string;
    saveVerificationFailed?: boolean;
}

export function planningScopeKey({ league, season, division, team_name }: PlanningScope): string {
    return JSON.stringify([league, season, division, team_name]);
}

function indexPlans(plans: SavedPlan[]): Map<string, SavedPlan> {
    return new Map(plans.map(plan => [fixtureAddressKey(plan), plan]));
}

function errorMessage(error: unknown): string {
    if (error instanceof GeneralApiError && error.errors?.length) return error.errors.join(' ');
    return error instanceof Error ? error.message : 'Match Planning could not complete the operation.';
}

function isDefiniteFailure(error: unknown): boolean {
    return error instanceof GeneralApiError && error.status !== undefined &&
        [400, 401, 403, 404, 415, 422].includes(error.status);
}

function writeLock(fixture: PlanningFixture, plan: SavedPlan | undefined) {
    return {
        match_date_time: plan?.stored_match_date_time ?? fixture.kickoff,
        expected_version: plan?.version ?? null,
    };
}

export function ownAvailability(plan: SavedPlan | undefined, name: string): boolean | undefined {
    const replies = plan?.players_availability;
    return replies && Object.hasOwn(replies, name) ? replies[name] : undefined;
}

function applySaved(fixture: PlanningFixture, lock: PlanningLock, current: SavedPlan | undefined, change: PlanChange): SavedPlan {
    return change.apply({
        availability_requested: false, players_availability: {}, match_lineup: null,
        ...current, ...fixture.address,
        stored_match_date_time: lock.stored_match_date_time, version: lock.version,
    });
}

function applyConflict(next: Map<string, SavedPlan>, key: string, current: SavedPlan | null): void {
    if (current) next.set(key, current);
    else next.delete(key);
}

export function useMatchPlanning(
    scope: PlanningScope,
    claimedName: string,
    processor: ActiveSeasonProcessor,
    pendingWrites: Map<string, Promise<unknown>>,
) {
    const key = planningScopeKey(scope);
    const [data, setData] = useState<SessionData>({});
    const [loading, setLoading] = useState(true);
    const [busy, setBusy] = useState(false);
    const generation = useRef<symbol | undefined>(undefined);
    const reading = useRef<symbol | undefined>(undefined);
    const busyWrite = useRef<symbol | undefined>(undefined);
    const latestPlans = useRef<Map<string, SavedPlan> | undefined>(undefined);
    const reportedMismatch = useRef(false);
    const roster = data.roster;
    const actor = roster?.includes(claimedName) && claimedName !== '' ? claimedName : undefined;

    useLayoutEffect(() => {
        const current = Symbol(key);
        generation.current = current;
        latestPlans.current = undefined;
        reportedMismatch.current = false;
        return () => {
            generation.current = undefined;
        };
    }, [key, claimedName, processor]);

    const reload = useCallback(async () => {
        const current = generation.current;
        if (!current || busyWrite.current === current) return;
        const read = Symbol('planning read');
        reading.current = read;
        const isCurrent = () => generation.current === current && reading.current === read;
        setLoading(true);
        const pending = pendingWrites.get(key);
        if (pending) await pending.catch(() => undefined);
        if (!isCurrent()) return;
        const [scheduleRead, rosterRead, planRead] = await Promise.allSettled([
            processor.getTeamFixtures(), processor.getTeamPlayers(), matchPlanningApi.listPlans(scope),
        ]);
        if (!isCurrent()) return;
        const names = rosterRead.status === 'fulfilled' ? [...new Set(rosterRead.value)] : undefined;
        latestPlans.current = planRead.status === 'fulfilled' ? indexPlans(planRead.value) : undefined;
        setData({
            schedule: scheduleRead.status === 'fulfilled' ? scheduleRead.value : undefined,
            scheduleError: scheduleRead.status === 'rejected' ? errorMessage(scheduleRead.reason) : undefined,
            roster: names,
            rosterError: rosterRead.status === 'rejected' ? errorMessage(rosterRead.reason) : undefined,
            plans: latestPlans.current,
            planError: planRead.status === 'rejected' ? errorMessage(planRead.reason) : undefined,
        });
        setLoading(false);
        reading.current = undefined;
        if (names && (claimedName === '' || !names.includes(claimedName)) && !reportedMismatch.current) {
            reportedMismatch.current = true;
            void submitFrontendEvent({
                event_category: 'FRONTEND_API_CALL_IRREGULAR',
                client_api_type: 'match-planning',
                event_name: 'actor_not_on_roster',
                page: '/match-planning',
                source: { ...scope },
            });
        }
    }, [claimedName, key, pendingWrites, processor, scope]);
    useEffect(() => {
        void reload();
    }, [reload]);

    function replacePlans(plans: Map<string, SavedPlan> | undefined) {
        latestPlans.current = plans;
        setData(previous => ({
            ...previous, plans: plans ?? previous.plans, planError: undefined, saveVerificationFailed: plans === undefined,
        }));
    }

    async function runWrite<T>(operation: (
        current: ReadonlyMap<string, SavedPlan>,
        isCurrent: () => boolean,
    ) => Promise<T>): Promise<T | undefined> {
        const current = generation.current;
        const plans = latestPlans.current;
        if (!current || reading.current || busyWrite.current === current || !plans || !actor || pendingWrites.has(key)) return;
        busyWrite.current = current;
        setBusy(true);
        const isCurrent = () => generation.current === current;
        const write = Promise.resolve().then(() => isCurrent() ? operation(plans, isCurrent) : undefined);
        pendingWrites.set(key, write);
        try {
            const value = await write;
            return isCurrent() ? value : undefined;
        } finally {
            if (pendingWrites.get(key) === write) pendingWrites.delete(key);
            if (isCurrent()) {
                busyWrite.current = undefined;
                setBusy(false);
            }
        }
    }

    async function recover(
        changes: PlanChange[],
        report: PlanningSaveReport,
        isCurrent: () => boolean,
    ): Promise<void> {
        const pending = new Set(report.unresolved);
        if (!pending.size) return;
        try {
            const refreshed = indexPlans(await matchPlanningApi.listPlans(scope));
            if (!isCurrent()) return;
            replacePlans(refreshed);
            for (const change of changes) {
                const key = change.fixture.key;
                if (pending.has(key) && change.matches(refreshed.get(key))) {
                    pending.delete(key);
                    report.settled.push(key);
                }
            }
            report.unresolved = [...pending];
            report.message = pending.size ? 'Saved plans were reloaded. Check the outstanding changes before retrying.' :
                'Saved plans were reloaded and contain your changes.';
        } catch {
            if (!isCurrent()) return;
            replacePlans(undefined);
        }
    }

    function saveBatch(entries: AvailabilityChange[], field: 'request' | 'reply') {
        const name = actor;
        if (!name || !entries.length) return Promise.resolve(undefined);
        const changes: PlanChange[] = entries.map(({ fixture, value }) => ({
            fixture,
            apply: plan => field === 'request' ? { ...plan, availability_requested: value } :
                { ...plan, players_availability: { ...plan.players_availability, [name]: value } },
            matches: plan => field === 'request' ? (plan?.availability_requested ?? false) === value : ownAvailability(plan, name) === value,
        }));
        return runWrite(async (plans, isCurrent) => {
            const report: PlanningSaveReport = { saved: [], settled: [], conflicted: [], failed: [], unresolved: [] };
            const rows = entries.map(({ fixture, value }) => ({
                ...fixture.address, ...writeLock(fixture, plans.get(fixture.key)), value,
            }));
            try {
                const outcomes = field === 'request'
                    ? await matchPlanningApi.setRequests(scope, rows.map(({ value, ...row }) => ({ ...row, requested: value })))
                    : await matchPlanningApi.setReplies(scope, name, rows.map(({ value, ...row }) => ({ ...row, availability: value })));
                if (!isCurrent()) return report;
                const next = new Map(plans);
                for (const change of changes) {
                    const { fixture } = change;
                    const key = fixture.key;
                    const result = outcomes.get(key);
                    if (!result) {
                        report.unresolved.push(key);
                    } else if (result.kind === 'conflict') {
                        applyConflict(next, key, result.current);
                        report.conflicted.push(key);
                        report.failed.push(key);
                        report.message = 'Another update changed a saved plan. Review the current details before retrying.';
                    } else if (result.kind === 'saved') {
                        next.set(key, applySaved(fixture, result.lock, next.get(key), change));
                        report.saved.push(key);
                        report.settled.push(key);
                    } else {
                        const old = next.get(key);
                        if (old && result.lock) next.set(key, {
                            ...old, stored_match_date_time: result.lock.stored_match_date_time, version: result.lock.version,
                        });
                        if (change.matches(next.get(key))) report.settled.push(key);
                        else report.unresolved.push(key);
                    }
                }
                replacePlans(next);
            } catch (error) {
                if (!isCurrent()) return report;
                for (const { fixture } of changes) {
                    (isDefiniteFailure(error) ? report.failed : report.unresolved).push(fixture.key);
                }
                report.message = errorMessage(error);
            }
            await recover(changes, report, isCurrent);
            return report;
        });
    }

    function saveLineup(fixture: PlanningFixture, names: string[]) {
        if ((names.length === 0 && !fixture.saved?.match_lineup?.length) || names.length > 3 || new Set(names).size !== names.length ||
            names.some(name => !roster?.includes(name))) return Promise.resolve(undefined);
        const key = fixture.key;
        const change: PlanChange = {
            fixture,
            apply: plan => ({ ...plan, match_lineup: names.length ? names : null }),
            matches: plan => Boolean(plan) && (plan?.match_lineup?.length ?? 0) === names.length &&
                names.every((name, index) => name === plan?.match_lineup?.[index]),
        };
        return runWrite(async (plans, isCurrent) => {
            const report: PlanningSaveReport = { saved: [], settled: [], conflicted: [], failed: [], unresolved: [] };
            try {
                const outcome = await matchPlanningApi.setLineup(scope, fixture.address, writeLock(fixture, plans.get(key)), names);
                if (!isCurrent()) return report;
                const next = new Map(plans);
                if (outcome.kind === 'conflict') {
                    applyConflict(next, key, outcome.current);
                    report.conflicted.push(key);
                    report.failed.push(key);
                    report.message = 'Another update changed this lineup. Review the current details before retrying.';
                } else {
                    next.set(key, applySaved(fixture, outcome.lock, next.get(key), change));
                    report.saved.push(key);
                    report.settled.push(key);
                }
                replacePlans(next);
            } catch (error) {
                if (!isCurrent()) return report;
                (isDefiniteFailure(error) ? report.failed : report.unresolved).push(key);
                report.message = errorMessage(error);
            }
            await recover([change], report, isCurrent);
            return report;
        });
    }

    function maintain(fixture: PlanningFixture, operation: 'kickoff' | 'remove') {
        const captured = fixture.saved;
        if (!captured) return Promise.resolve(undefined);
        const lock = { stored_match_date_time: captured.stored_match_date_time, version: captured.version };
        return runWrite<MaintenanceResult>(async (plans, isCurrent) => {
            const current = plans.get(fixture.key);
            if (current?.version !== captured.version || current.stored_match_date_time !== captured.stored_match_date_time) {
                return { kind: 'failed', message: 'The saved fixture changed. Review the current plan.' };
            }
            try {
                const outcome = operation === 'kickoff'
                    ? await matchPlanningApi.updateKickoff(scope, fixture.address, lock, fixture.kickoff)
                    : await matchPlanningApi.deletePlan(scope, fixture.address, lock);
                if (!isCurrent()) return { kind: 'failed', message: 'Team selection changed.' };
                const next = new Map(plans);
                if (outcome.kind === 'conflict') {
                    applyConflict(next, fixture.key, outcome.current);
                    replacePlans(next);
                    return { kind: 'failed', message: 'Someone else changed this fixture. Review the current plan.' };
                }
                if (outcome.kind === 'saved') {
                    if (outcome.lock.stored_match_date_time !== fixture.kickoff) {
                        throw new GeneralApiError('The response did not confirm the new kickoff.');
                    }
                    next.set(fixture.key, {
                        ...current, stored_match_date_time: outcome.lock.stored_match_date_time, version: outcome.lock.version,
                    });
                } else {
                    next.delete(fixture.key);
                }
                replacePlans(next);
                return { kind: outcome.kind };
            } catch (error) {
                if (isCurrent() && !isDefiniteFailure(error)) {
                    try {
                        const refreshed = indexPlans(await matchPlanningApi.listPlans(scope));
                        if (isCurrent()) replacePlans(refreshed);
                    } catch {
                        if (isCurrent()) replacePlans(undefined);
                    }
                }
                return { kind: 'failed', message: errorMessage(error) };
            }
        });
    }

    return {
        ...data, actor, busy, loading, reload,
        saveRequests: (entries: AvailabilityChange[]) => saveBatch(entries, 'request'),
        saveReplies: (entries: AvailabilityChange[]) => saveBatch(entries, 'reply'),
        saveLineup,
        maintain,
    };
}
