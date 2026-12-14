import { apiFetch, GeneralApiError } from './api';
import { getConfig } from '../config/environment';

export interface PlanningScope {
    league: string;
    season: string;
    division: string;
    team_name: string;
}

export interface FixtureAddress {
    home_team: string;
    away_team: string;
    fixture_date: string;
}

export interface PlanningLock {
    stored_match_date_time: number;
    version: number;
}

export interface SavedPlan extends FixtureAddress, PlanningLock {
    availability_requested: boolean;
    players_availability: Record<string, boolean>;
    match_lineup: string[] | null;
}

interface WriteLock {
    match_date_time: number;
    expected_version: number | null;
}

export interface RequestChange extends FixtureAddress, WriteLock {
    requested: boolean;
}

export interface ReplyChange extends FixtureAddress, WriteLock {
    availability: boolean;
}

export interface Conflict {
    kind: 'conflict';
    current: SavedPlan | null;
}

interface Saved {
    kind: 'saved';
    lock: PlanningLock;
}
type BatchResult = Saved | Conflict | { kind: 'no-op'; lock: PlanningLock | null };

export function fixtureAddressKey({ home_team, away_team, fixture_date }: FixtureAddress): string {
    return JSON.stringify([home_team, away_team, fixture_date]);
}

function collectionPath({ league, season, division, team_name }: PlanningScope): string {
    return `/match-planning/${[league, season, division, team_name].map(encodeURIComponent).join('/')}/fixtures`;
}

function fixturePath(scope: PlanningScope, { home_team, away_team, fixture_date }: FixtureAddress): string {
    return `${collectionPath(scope)}/${[home_team, away_team, fixture_date].map(encodeURIComponent).join('/')}`;
}

function isRecord(value: unknown): value is Record<string, unknown> {
    return value !== null && typeof value === 'object' && !Array.isArray(value);
}

function isAddress(value: unknown): value is FixtureAddress {
    return isRecord(value) && typeof value.home_team === 'string' && value.home_team.length > 0 &&
        typeof value.away_team === 'string' && value.away_team.length > 0 &&
        typeof value.fixture_date === 'string' && /^\d{8}$/.test(value.fixture_date);
}

function isLock(value: unknown): value is PlanningLock {
    return isRecord(value) && Number.isSafeInteger(value.stored_match_date_time) &&
        typeof value.version === 'number' && Number.isSafeInteger(value.version) && value.version > 0;
}

function isSavedPlan(value: unknown): value is SavedPlan {
    return isRecord(value) && typeof value.availability_requested === 'boolean' &&
        isRecord(value.players_availability) && Object.values(value.players_availability).every(reply => typeof reply === 'boolean') &&
        (value.match_lineup === null || (Array.isArray(value.match_lineup) && value.match_lineup.every(name => typeof name === 'string'))) &&
        isAddress(value) && isLock(value);
}

function invalidResponse(): GeneralApiError {
    return new GeneralApiError('The match planning response could not be verified.');
}

function readConflict(value: Record<string, unknown>, key: string): Conflict | undefined {
    if (value.code !== 'optimistic_lock_conflict' || !isAddress(value) || fixtureAddressKey(value) !== key) return;
    const current = value.current_fixture;
    if (current === null || (isSavedPlan(current) && fixtureAddressKey(current) === key)) {
        return { kind: 'conflict', current };
    }
}

function readBatchResult(value: Record<string, unknown>, key: string): BatchResult | undefined {
    if (value.code === 'optimistic_lock_conflict') return readConflict(value, key);
    if (value.code === 'no_op') {
        if (isLock(value)) return { kind: 'no-op', lock: value };
        if (value.version === null && value.stored_match_date_time === null) return { kind: 'no-op', lock: null };
    }
    if (value.code === undefined && isLock(value)) return { kind: 'saved', lock: value };
}

async function write(path: string, method: 'POST' | 'PUT' | 'PATCH' | 'DELETE', body?: object): Promise<unknown> {
    return apiFetch(getConfig().ApiGateWay.ApiBaseUrl, path, {
        method,
        body: body === undefined ? undefined : JSON.stringify(body),
    }, undefined, undefined, 'planning-write');
}

async function writeBatch(path: string, entries: FixtureAddress[], body: object): Promise<Map<string, BatchResult>> {
    const response = await write(path, 'POST', body);
    if (!isRecord(response) || !Array.isArray(response.results)) throw invalidResponse();
    const submitted = new Set(entries.map(fixtureAddressKey));
    const seen = new Set<string>();
    const outcomes = new Map<string, BatchResult>();
    for (const entry of response.results as unknown[]) {
        if (!isRecord(entry) || !isAddress(entry)) continue;
        const key = fixtureAddressKey(entry);
        if (!submitted.has(key)) continue;
        if (seen.has(key)) {
            outcomes.delete(key);
            continue;
        }
        seen.add(key);
        const result = readBatchResult(entry, key);
        if (result) outcomes.set(key, result);
    }
    return outcomes;
}

async function withConflict<T>(address: FixtureAddress, operation: () => Promise<T>): Promise<T | Conflict> {
    try {
        return await operation();
    } catch (error) {
        if (!(error instanceof GeneralApiError) || error.status !== 409) throw error;
        let body: unknown;
        try {
            body = typeof error.response === 'string' ? JSON.parse(error.response) as unknown : error.response;
        } catch {
            throw invalidResponse();
        }
        const conflict = isRecord(body) && readConflict(body, fixtureAddressKey(address));
        if (!conflict) throw invalidResponse();
        return conflict;
    }
}

async function writeLock(path: string, method: 'PUT' | 'PATCH', body: object): Promise<Saved> {
    const value = await write(path, method, body);
    if (!isLock(value)) throw invalidResponse();
    return { kind: 'saved', lock: value };
}

export const matchPlanningApi = {
    async listPlans(scope: PlanningScope): Promise<SavedPlan[]> {
        const response = await apiFetch<unknown>(getConfig().ApiGateWay.ApiBaseUrl, collectionPath(scope));
        if (!isRecord(response) || !Array.isArray(response.fixtures) || !response.fixtures.every(isSavedPlan)) {
            throw invalidResponse();
        }
        const plans = response.fixtures;
        if (new Set(plans.map(fixtureAddressKey)).size !== plans.length) throw invalidResponse();
        return plans;
    },

    setRequests(scope: PlanningScope, entries: RequestChange[]) {
        return writeBatch(`${collectionPath(scope)}/requests`, entries, { fixtures: entries });
    },

    setReplies(scope: PlanningScope, actor: string, entries: ReplyChange[]) {
        return writeBatch(`${collectionPath(scope)}/replies`, entries, { player_name: actor, fixtures: entries });
    },

    setLineup(scope: PlanningScope, address: FixtureAddress, lock: WriteLock, names: string[]) {
        return withConflict(address, () => writeLock(`${fixturePath(scope, address)}/lineup`, 'PUT', {
            ...lock, player_names: names,
        }));
    },

    updateKickoff(scope: PlanningScope, address: FixtureAddress, saved: PlanningLock, kickoff: number) {
        return withConflict(address, () => writeLock(`${fixturePath(scope, address)}/match-date-time`, 'PATCH', {
            old_match_date_time: saved.stored_match_date_time, new_match_date_time: kickoff, expected_version: saved.version,
        }));
    },

    deletePlan(scope: PlanningScope, address: FixtureAddress, saved: PlanningLock) {
        return withConflict(address, async () => {
            const query = new URLSearchParams({
                old_match_date_time: String(saved.stored_match_date_time), expected_version: String(saved.version),
            });
            await write(`${fixturePath(scope, address)}?${query.toString()}`, 'DELETE');
            return { kind: 'deleted' } as const;
        });
    },
};
