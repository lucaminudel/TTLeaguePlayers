import { randomUUID } from 'node:crypto';
import type { APIRequestContext, Page } from '@playwright/test';
import { fileURLToPath } from 'node:url';
import { stubbedTest as test, expect } from './helpers/tabletennis365-test-setup';
import { cleanupMatchPlanningPlans } from './helpers/match-planning-cleanup';
import { User } from './page-objects/User';
import { loadManifest, TableTennis365Impersonator } from './helpers/tabletennis365-impersonator';
import type { FixtureAddress, ReplyChange, SavedPlan } from '../../src/api/matchPlanningApi';

const EXECUTE_LIVE_COGNITO_TESTS = process.env.EXECUTE_LIVE_COGNITO_TESTS === 'true';
const password = 'aA1!56789012';
const accounts = {
    CAPTAIN: 'test_kudos_highbury3@user.test',
    PLAYER: 'test_kudos_morpeth11jr@user.test',
};

const league = 'CLTTL';
const season = '2026-2027';
const division = 'Division 4';
const player = 'Fixture Player 1';
const otherPlayer = 'Fixture Player 2';
const opponent = 'Planning Test Opponent';
const fixtureDate = '20270108';

async function signInForPlanning(page: Page, team: string, role: keyof typeof accounts = 'CAPTAIN') {
    // Give the browser a disposable team while keeping the real account and signed token.
    await page.route('**/cognito-idp.*.amazonaws.com/', async route => {
        const request = route.request();
        if (request.method() !== 'POST' || !(await request.headerValue('x-amz-target'))?.endsWith('.GetUser')) {
            await route.continue();
            return;
        }
        const response = await route.fetch();
        if (!response.ok()) {
            await route.fulfill({ response });
            return;
        }
        const body = await response.json() as { UserAttributes: { Name: string; Value: string }[] };
        const attributes = body.UserAttributes.filter(({ Name }) => Name !== 'custom:active_seasons' && Name !== 'active_seasons');
        await route.fulfill({ response, json: {
            ...body,
            UserAttributes: [...attributes, {
                Name: 'custom:active_seasons',
                Value: JSON.stringify([{ league, season, team_division: division, team_name: team,
                    person_name: role === 'CAPTAIN' ? player : otherPlayer, role, latest_kudos: [] }]),
            }],
        } });
    });

    const user = new User(page);
    await user.setFixedClockTime('2026-12-13T12:00:00Z');
    await user.navigateToLoginAndSuccesfullyLogin(accounts[role], password);
}

async function openPlanning(page: Page, team: string) {
    const scope = [league, season, division, team].map(encodeURIComponent).join('/');
    const [response] = await Promise.all([
        page.waitForResponse(response => response.request().method() === 'GET'
            && new URL(response.url()).pathname.endsWith(`/match-planning/${scope}/fixtures`)),
        page.goto('/#/match-planning'),
    ]);
    expect(response.ok(), `Initial Match Planning GET returned ${String(response.status())}`).toBe(true);
    const request = response.request();
    const authorization = await request.headerValue('authorization');
    if (!authorization?.startsWith('Bearer ')) throw new Error('The Match Planning GET did not send a Cognito bearer token');
    return { root: request.url(), headers: { Authorization: authorization } };
}

test('signed-out visitors are sent to login from Match Planning', async ({ page }) => {
    await page.goto('/#/match-planning');
    await expect(page).toHaveURL(/#\/login\?/);
    await expect(page.getByRole('heading', { name: 'Log In' })).toBeVisible();
});

test('requests and replies, refreshes a conflicting lineup, and removes it without losing availability', async ({ page, request, tableTennis365Stub }) => {
    test.skip(!EXECUTE_LIVE_COGNITO_TESTS, 'Skipping Cognito integration test');
    test.setTimeout(60_000);
    const team = `Planning Test %20 ${randomUUID()}`;
    await signInForPlanning(page, team);
    tableTennis365Stub.setResponse('https://www.tabletennis365.com/CentralLondon/Team/Eligibility', {
        status: 200, contentType: 'text/html', body: `<select id="teamSelect"><option value="75706">${team}</option></select>`,
    });
    tableTennis365Stub.setResponse('https://www.tabletennis365.com/CentralLondon/Fixtures/calendar.ics?d=9761', {
        status: 200, contentType: 'text/calendar', body: [
            'BEGIN:VCALENDAR', 'BEGIN:VEVENT', 'DTSTART;TZID=Europe/London:20270108T184500',
            `SUMMARY:${team} v ${opponent} (${division})`, 'LOCATION:Planning Test Hall', 'END:VEVENT', 'END:VCALENDAR',
        ].join('\r\n'),
    });
    const { root, headers } = await openPlanning(page, team);
    const fixtureUrl = `${root}/${[team, opponent, fixtureDate].map(encodeURIComponent).join('/')}`;
    const planLock = async () => {
        const response = await request.get(root, { headers });
        await expect(response).toBeOK();
        const body = await response.json() as { fixtures: SavedPlan[] };
        return body.fixtures.at(0);
    };
    try {
        await page.getByRole('button', { name: 'Request availability' }).click();
        await page.getByRole('dialog', { name: 'Request availability' }).getByRole('button', { name: 'OK' }).click();
        await page.getByRole('checkbox', { name: new RegExp(opponent) }).check();
        await page.getByRole('button', { name: 'Save request' }).click();
        await page.getByRole('button', { name: 'As Player' }).click();
        await page.getByRole('button', { name: 'Reply to 1 fixture' }).click();
        await page.getByRole('radio', { name: 'Available', exact: true }).check();
        await page.getByRole('button', { name: 'Confirm' }).click();
        await expect(page.getByRole('button', { name: 'No replies due' })).toBeVisible();

        await page.getByRole('button', { name: 'As Captain' }).click();
        await page.getByRole('button', { name: new RegExp(opponent) }).click();
        await page.getByRole('button', { name: 'Pick lineup' }).click();
        await page.getByRole('checkbox', { name: new RegExp(player) }).check();
        await page.getByRole('button', { name: 'Publish lineup' }).click();
        await page.getByRole('button', { name: 'Edit lineup' }).click();
        await expect(page.getByRole('checkbox', { name: new RegExp(player) })).toBeChecked();

        const current = await planLock();
        if (!current) throw new Error('The published fixture was not returned by the planning API');
        const competingWrite = await request.put(`${fixtureUrl}/lineup`, { headers, data: {
            match_date_time: current.stored_match_date_time, expected_version: current.version, player_names: [otherPlayer],
        } });
        await expect(competingWrite).toBeOK();
        await page.getByRole('checkbox', { name: new RegExp(player) }).uncheck();
        await page.getByRole('button', { name: 'Remove lineup' }).click();
        await expect(page.getByText(/Another update changed this lineup/)).toBeVisible();
        const latestSelection = page.getByRole('checkbox', { name: new RegExp(otherPlayer) });
        await expect(latestSelection).toBeChecked();
        await latestSelection.uncheck();
        await page.getByRole('button', { name: 'Remove lineup' }).click();
        await expect(page.getByRole('button', { name: 'Pick lineup' })).toBeVisible();

        await page.reload();
        await page.getByRole('button', { name: 'Request availability' }).click();
        await page.getByRole('dialog', { name: 'Request availability' }).getByRole('button', { name: 'OK' }).click();
        await expect(page.getByRole('checkbox', { name: new RegExp(opponent) })).toBeChecked();
        await page.getByRole('button', { name: 'Cancel' }).click();
        await page.getByRole('button', { name: new RegExp(opponent) }).click();
        await expect(page.getByRole('button', { name: 'Pick lineup' })).toBeVisible();
        const playerRow = page.getByRole('row', { name: new RegExp(`^${player} Available`) });
        await expect(playerRow.getByRole('cell', { name: '0', exact: true })).toHaveCount(3);
    } finally {
        await cleanupMatchPlanningPlans(request, { root, headers });
    }
});

type ScheduledFixture = FixtureAddress & { kickoff: number };

function makeFixtures(team: string, count: number): ScheduledFixture[] {
    return Array.from({ length: count }, (_, index) => {
        const day = String(8 + index).padStart(2, '0');
        return { home_team: team, away_team: `Browser Opponent ${String(index + 1)}`, fixture_date: `202701${day}`,
            kickoff: Date.parse(`2027-01-${day}T18:45:00Z`) / 1000 };
    });
}

function planningScenario(request: APIRequestContext, { root, headers }: Awaited<ReturnType<typeof openPlanning>>, fixtures: ScheduledFixture[]) {
    const fixtureUrl = ({ home_team, away_team, fixture_date }: FixtureAddress) =>
        `${root}/${[home_team, away_team, fixture_date].map(encodeURIComponent).join('/')}`;
    async function readPlans() {
        const response = await request.get(root, { headers });
        await expect(response).toBeOK();
        return (await response.json() as { fixtures: SavedPlan[] }).fixtures;
    }
    async function seedRequests() {
        const response = await request.post(`${root}/requests`, { headers, data: { fixtures: fixtures.map(({ kickoff, ...address }) => ({
            ...address, match_date_time: kickoff, expected_version: null, requested: true,
        })) } });
        await expect(response).toBeOK();
        expect(await readPlans()).toHaveLength(fixtures.length);
    }
    async function publishLineup(fixture: (typeof fixtures)[number], version: number, names: string[]) {
        await expect(await request.put(`${fixtureUrl(fixture)}/lineup`, {
            headers, data: { match_date_time: fixture.kickoff, expected_version: version, player_names: names },
        })).toBeOK();
    }
    async function giveReply(fixture: (typeof fixtures)[number], version: number, available: boolean) {
        const { kickoff, ...address } = fixture;
        await expect(await request.post(`${root}/replies`, { headers, data: { player_name: otherPlayer,
            fixtures: [{ ...address, match_date_time: kickoff, expected_version: version, availability: available }],
        } })).toBeOK();
    }
    return { readPlans, seedRequests, cleanup: () => cleanupMatchPlanningPlans(request, { root, headers }), publishLineup, giveReply };
}

function stubPlanningCalendar(stub: TableTennis365Impersonator, team: string, fixtures: ScheduledFixture[]) {
    stub.setResponse('https://www.tabletennis365.com/CentralLondon/Team/Eligibility', {
        status: 200, contentType: 'text/html', body: `<select id="teamSelect"><option value="75706">${team}</option></select>`,
    });
    stub.setResponse('https://www.tabletennis365.com/CentralLondon/Fixtures/calendar.ics?d=9761', {
        status: 200, contentType: 'text/calendar',
        body: ['BEGIN:VCALENDAR', ...fixtures.flatMap(fixture => [
            'BEGIN:VEVENT', `DTSTART;TZID=Europe/London:${new Date(fixture.kickoff * 1000).toISOString().slice(0, 19).replace(/[-:]/g, '')}`,
            `SUMMARY:${team} v ${fixture.away_team} (${division})`, 'LOCATION:Planning Test Hall', 'END:VEVENT',
        ]), 'END:VCALENDAR'].join('\r\n'),
    });
}

test('a player-only session replies to the captain and the captain sees the saved availability', async ({ page, browser, request, tableTennis365Stub }) => {
    test.skip(!EXECUTE_LIVE_COGNITO_TESTS, 'Skipping Cognito integration test');
    test.setTimeout(60_000);
    const team = `Planning Browser ${randomUUID()}`;
    await signInForPlanning(page, team);
    const fixtures = makeFixtures(team, 1);
    const [fixture] = fixtures;
    stubPlanningCalendar(tableTennis365Stub, team, fixtures);
    const scenario = planningScenario(request, await openPlanning(page, team), fixtures);
    const playerContext = await browser.newContext();
    const manifest = fileURLToPath(new URL('./data/tabletennis365-impersonator/manifest.json', import.meta.url));
    const playerStub = new TableTennis365Impersonator(playerContext, await loadManifest(manifest));
    try {
        await playerStub.install();
        stubPlanningCalendar(playerStub, team, fixtures);
        await page.getByRole('button', { name: 'Request availability' }).click();
        await page.getByRole('dialog', { name: 'Request availability' }).getByRole('button', { name: 'OK' }).click();
        await page.getByRole('checkbox', { name: new RegExp(fixture.away_team) }).check();
        await page.getByRole('button', { name: 'Save request' }).click();
        await expect(page.getByText(/Availability requests updated · 1 saved/)).toBeVisible();

        const playerPage = await playerContext.newPage();
        await signInForPlanning(playerPage, team, 'PLAYER');
        await playerPage.goto('/#/match-planning');
        await expect(playerPage.getByRole('button', { name: 'Reply to 1 fixture' })).toBeEnabled();
        await expect(playerPage.getByRole('button', { name: 'As Captain' })).toHaveCount(0);
        await expect(playerPage.getByRole('button', { name: 'Request availability' })).toHaveCount(0);
        await playerPage.getByRole('button', { name: 'Reply to 1 fixture' }).click();
        await playerPage.getByRole('radio', { name: 'Available', exact: true }).check();
        await playerPage.getByRole('button', { name: 'Confirm' }).click();
        await expect(playerPage.getByRole('button', { name: 'No replies due' })).toBeVisible();

        await page.reload();
        await page.getByRole('button', { name: new RegExp(fixture.away_team) }).click();
        await expect(page.getByRole('row', { name: new RegExp(`^${otherPlayer} Available`) })).toBeVisible();
        expect(playerStub.unexpected).toEqual([]);
    } finally {
        try {
            await scenario.cleanup();
        } finally {
            await playerContext.close();
        }
    }
});

test('a partial reply conflict refreshes pending fixtures and scrolls to the error', async ({ page, request, tableTennis365Stub }) => {
    test.skip(!EXECUTE_LIVE_COGNITO_TESTS, 'Skipping Cognito integration test');
    test.setTimeout(60_000);
    const team = `Planning Browser ${randomUUID()}`;
    await signInForPlanning(page, team, 'PLAYER');
    const fixtures = makeFixtures(team, 7);
    const [completed, conflicted, awaitingResult, , , , pending] = fixtures;
    stubPlanningCalendar(tableTennis365Stub, team, fixtures);
    const scenario = planningScenario(request, await openPlanning(page, team), fixtures);
    const group = (fixture: FixtureAddress) => page.getByRole('group', { name: new RegExp(fixture.away_team) });
    try {
        await scenario.seedRequests();
        await page.reload();
        await page.getByRole('button', { name: 'Reply to 7 fixtures' }).click();
        await group(completed).getByRole('radio', { name: 'Available', exact: true }).check();
        await group(conflicted).getByRole('radio', { name: 'Available', exact: true }).check();
        await group(awaitingResult).getByRole('radio', { name: 'Can’t play' }).check();
        await scenario.publishLineup(conflicted, 1, [otherPlayer]);
        await scenario.giveReply(conflicted, 2, false);
        // Forward the two answered rows to the API and leave the third without a write result.
        await page.route('**/fixtures/replies', async route => {
            if (route.request().method() !== 'POST') { await route.continue(); return; }
            const batch = route.request().postDataJSON() as { player_name: string; fixtures: ReplyChange[] };
            const response = await route.fetch({ postData: {
                ...batch, fixtures: batch.fixtures.filter(fixture => fixture.fixture_date !== awaitingResult.fixture_date),
            } });
            await route.fulfill({ response });
        });
        await group(pending).scrollIntoViewIfNeeded();
        const confirm = page.getByRole('button', { name: 'Confirm' });
        await expect(confirm).toBeInViewport();
        await confirm.click();

        const error = page.getByText(/Availability confirmed · 1 saved\. 1 failed\. 1 unresolved\..*Saved plans were reloaded/);
        await expect(error).toBeFocused();
        await expect(error).toBeInViewport({ ratio: 1 });
        await expect(group(completed)).toHaveCount(0);
        await expect(group(conflicted).getByRole('radio', { name: 'Can’t play' })).toBeChecked();
        const conflictCard = page.locator('section').filter({ has: group(conflicted) });
        await expect(conflictCard.getByRole('definition').filter({ hasText: otherPlayer })).toBeVisible();
        await expect(group(awaitingResult).getByRole('radio', { name: 'Can’t play' })).toBeChecked();
        await expect(group(pending).getByRole('radio', { name: 'Available', exact: true })).not.toBeChecked();
        await expect(group(pending).getByRole('radio', { name: 'Can’t play' })).not.toBeChecked();
    } finally {
        await scenario.cleanup();
    }
});

test('the captain acknowledges a kickoff change and can keep or remove a missing fixture', async ({ page, request, tableTennis365Stub }) => {
    test.skip(!EXECUTE_LIVE_COGNITO_TESTS, 'Skipping Cognito integration test');
    test.setTimeout(60_000);
    const team = `Planning Browser ${randomUUID()}`;
    await signInForPlanning(page, team);
    const fixtures = makeFixtures(team, 3);
    const [changed, missing, unchanged] = fixtures;
    const moved = { ...changed, kickoff: changed.kickoff + 1800 };
    stubPlanningCalendar(tableTennis365Stub, team, [moved, unchanged]);
    const scenario = planningScenario(request, await openPlanning(page, team), fixtures);
    const removal = page.getByRole('dialog', { name: 'Remove saved match plan?' });
    try {
        await scenario.seedRequests();
        await page.reload();
        const notice = page.getByRole('dialog', { name: 'Fixture kickoff changed' });
        await expect(notice).toBeVisible();
        await expect(notice.getByText(/New kickoff.*19:15/)).toBeVisible();
        expect((await scenario.readPlans()).find(plan => plan.away_team === changed.away_team))
            .toMatchObject({ stored_match_date_time: moved.kickoff, version: 2, availability_requested: true });
        await notice.getByRole('button', { name: 'OK' }).click();

        await expect(removal.getByText(new RegExp(missing.away_team))).toBeVisible();
        await removal.getByRole('button', { name: 'Cancel' }).click();
        await expect(removal).toHaveCount(0);
        await expect(page.getByRole('button', { name: new RegExp(missing.away_team) })).toBeEnabled();
        expect(await scenario.readPlans()).toHaveLength(3);

        await page.reload();
        await removal.getByRole('button', { name: 'Remove', exact: true }).click();
        await expect(page.getByText('Saved match plan removed.')).toBeVisible();
        expect((await scenario.readPlans()).map(plan => plan.away_team).sort()).toEqual([changed.away_team, unchanged.away_team]);
    } finally {
        await scenario.cleanup();
    }
});

test('a captain request failure stays visible with the other fixture choice intact', async ({ page, request, tableTennis365Stub }) => {
    test.skip(!EXECUTE_LIVE_COGNITO_TESTS, 'Skipping Cognito integration test');
    test.setTimeout(60_000);
    const team = `Planning Browser ${randomUUID()}`;
    await signInForPlanning(page, team);
    const fixtures = makeFixtures(team, 7);
    const [conflicted, , , , , , other] = fixtures;
    stubPlanningCalendar(tableTennis365Stub, team, fixtures);
    const scenario = planningScenario(request, await openPlanning(page, team), fixtures);
    const choice = (fixture: FixtureAddress) => page.getByRole('checkbox', { name: new RegExp(fixture.away_team) });
    try {
        await scenario.seedRequests();
        await page.reload();
        await page.getByRole('button', { name: 'Request availability' }).click();
        await page.getByRole('dialog', { name: 'Request availability' }).getByRole('button', { name: 'OK' }).click();
        await choice(conflicted).uncheck();
        await choice(other).uncheck();
        await scenario.publishLineup(conflicted, 1, [player]);
        await page.getByRole('button', { name: 'Save request' }).click();

        const error = page.getByText(/Availability requests updated · 1 saved\. 1 failed\. Another update changed a saved plan/);
        await expect(error).toBeFocused();
        await expect(error).toBeInViewport({ ratio: 1 });
        await expect(choice(conflicted)).toBeChecked();
        await expect(choice(other)).not.toBeChecked();
        await choice(conflicted).uncheck();
        await page.getByRole('button', { name: 'Save request' }).click();
        await expect(page.getByText('Availability requests updated · 1 saved.')).toBeVisible();
        expect((await scenario.readPlans()).find(plan => plan.away_team === conflicted.away_team))
            .toMatchObject({ availability_requested: false, match_lineup: [player] });
    } finally {
        await scenario.cleanup();
    }
});
