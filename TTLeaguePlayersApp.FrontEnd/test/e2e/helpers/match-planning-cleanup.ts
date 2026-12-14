import type { APIRequestContext } from '@playwright/test';
import type { FixtureAddress, PlanningLock } from '../../../src/api/matchPlanningApi';

type SavedFixture = FixtureAddress & PlanningLock;

export async function cleanupMatchPlanningPlans(
    request: Pick<APIRequestContext, 'get' | 'delete'>,
    { root, headers }: { root: string; headers: { Authorization: string } },
): Promise<void> {
    async function readPlans(): Promise<SavedFixture[]> {
        const response = await request.get(root, { headers });
        if (!response.ok()) throw new Error(`Could not list saved plans (HTTP ${String(response.status())})`);
        return (await response.json() as { fixtures: SavedFixture[] }).fixtures;
    }

    const fixtureUrl = ({ home_team, away_team, fixture_date }: FixtureAddress) =>
        `${root}/${[home_team, away_team, fixture_date].map(encodeURIComponent).join('/')}`;

    async function deletePlan(plan: SavedFixture): Promise<number> {
        const lock = new URLSearchParams({
            old_match_date_time: String(plan.stored_match_date_time), expected_version: String(plan.version),
        });
        return (await request.delete(`${fixtureUrl(plan)}?${lock.toString()}`, { headers })).status();
    }

    const failures: string[] = [];
    for (const plan of await readPlans()) {
        try {
            let status = await deletePlan(plan);
            if (status === 409) {
                const current = (await readPlans()).find(candidate => fixtureUrl(candidate) === fixtureUrl(plan));
                if (!current) continue;
                status = await deletePlan(current);
            }
            if (status !== 204) throw new Error(`Delete returned HTTP ${String(status)}`);
        } catch (error) {
            const detail = error instanceof Error ? error.message : String(error);
            failures.push(`${plan.home_team} vs ${plan.away_team} (${plan.fixture_date}). ${detail}`);
        }
    }
    if (failures.length) throw new Error(`Could not clean up Match Planning fixtures.\n${failures.join('\n')}`);
}
