import { fixtureAddressKey } from '../../api/matchPlanningApi';
import type { FixtureAddress, SavedPlan } from '../../api/matchPlanningApi';
import type { Fixture } from '../league-season-processors/ActiveSeasonProcessor';
import { formatFixtureDateTime, getClockTime } from '../../utils/DateUtils';

export interface PlanningFixture {
    key: string;
    address: FixtureAddress;
    kickoff: number;
    schedule?: Fixture;
    saved?: SavedPlan;
}

const londonClock = new Intl.DateTimeFormat('en-GB', {
    timeZone: 'Europe/London',
    calendar: 'gregory',
    numberingSystem: 'latn',
    year: 'numeric', month: '2-digit', day: '2-digit',
    hour: '2-digit', minute: '2-digit', second: '2-digit', hourCycle: 'h23',
});

export function londonNow(now = getClockTime()): number {
    const parts = Object.fromEntries(londonClock.formatToParts(now).map(({ type, value }) => [type, Number(value)]));
    return Date.UTC(parts.year, parts.month - 1, parts.day, parts.hour, parts.minute, parts.second) / 1000;
}

export function scheduledAddress(fixture: Fixture): FixtureAddress {
    return {
        home_team: fixture.homeTeam,
        away_team: fixture.awayTeam,
        fixture_date: fixture.startDateTime.toISOString().slice(0, 10).replaceAll('-', ''),
    };
}

export function joinPlanningFixtures(schedule: readonly Fixture[] | undefined, saved: ReadonlyMap<string, SavedPlan>): PlanningFixture[] {
    const joined = new Map<string, PlanningFixture>();
    for (const [key, plan] of saved) {
        const { home_team, away_team, fixture_date } = plan;
        joined.set(key, {
            key, address: { home_team, away_team, fixture_date },
            kickoff: plan.stored_match_date_time, saved: plan,
        });
    }
    for (const fixture of schedule ?? []) {
        const address = scheduledAddress(fixture);
        const key = fixtureAddressKey(address);
        joined.set(key, {
            key, address, kickoff: fixture.startDateTime.getTime() / 1000, schedule: fixture, saved: saved.get(key),
        });
    }
    return [...joined.values()].sort((a, b) => a.kickoff - b.kickoff || a.key.localeCompare(b.key));
}

export function upcomingFixtures(fixtures: PlanningFixture[], now: number): PlanningFixture[] {
    return fixtures.filter(fixture => fixture.kickoff >= now);
}

export function firstLegKeys(schedule: readonly Fixture[] = []): Set<string> {
    const firstLeg = new Set<string>();
    const teamCount = new Set(schedule.flatMap(fixture => [fixture.homeTeam, fixture.awayTeam])).size;
    if (teamCount < 2 || schedule.length !== 2 * (teamCount - 1)) return firstLeg;

    const pairs = new Set<string>();
    const chronological = [...schedule].sort((a, b) => a.startDateTime.getTime() - b.startDateTime.getTime());
    for (const fixture of chronological) {
        const pair = JSON.stringify([fixture.homeTeam, fixture.awayTeam].sort());
        if (pairs.has(pair)) return firstLeg;
        pairs.add(pair);
        firstLeg.add(fixtureAddressKey(scheduledAddress(fixture)));
    }
    return new Set();
}

export interface LineupCount {
    home: number;
    away: number;
}

export function countPublishedLineups(
    plans: Iterable<SavedPlan>,
    team: string,
    roster: readonly string[],
): Map<string, LineupCount> {
    const counts = new Map(roster.map(name => [name, { home: 0, away: 0 }]));
    for (const plan of plans) {
        if (!plan.match_lineup) continue;
        const side = plan.home_team === team ? 'home' : 'away';
        for (const name of new Set(plan.match_lineup)) {
            const count = counts.get(name);
            if (count) count[side]++;
        }
    }
    return counts;
}

export type MaintenanceDecision = 'update-kickoff' | 'offer-removal';

export function classifyMaintenance(fixture: PlanningFixture, successfulSchedule: boolean): MaintenanceDecision | undefined {
    if (!successfulSchedule || !fixture.saved) return;
    if (!fixture.schedule) return 'offer-removal';
    const difference = Math.abs(fixture.kickoff - fixture.saved.stored_match_date_time);
    if (difference === 0) return;
    return difference <= 7200 ? 'update-kickoff' : 'offer-removal';
}

export function fixtureDescription(fixture: PlanningFixture, team: string): string {
    const home = fixture.address.home_team === team;
    const opponent = home ? fixture.address.away_team : fixture.address.home_team;
    const venue = fixture.schedule?.venue;
    return [formatFixtureDateTime(new Date(fixture.kickoff * 1000)), home ? 'Home' : 'Away', venue, `vs ${opponent}`]
        .filter(Boolean).join(' · ');
}

const fixtureDetailDate = new Intl.DateTimeFormat('en-GB', {
    weekday: 'short', day: 'numeric', month: 'short', timeZone: 'UTC',
});
const fixtureDetailTime = new Intl.DateTimeFormat('en-GB', {
    hour: '2-digit', minute: '2-digit', hourCycle: 'h23', timeZone: 'UTC',
});

export function fixtureDetail(fixture: PlanningFixture, team: string) {
    const kickoff = new Date(fixture.kickoff * 1000);
    const home = fixture.address.home_team === team;
    const dateAndLocation = [
        fixtureDetailDate.format(kickoff).replace(',', ''),
        fixtureDetailTime.format(kickoff),
        home ? 'Home' : 'Away',
    ].join(' · ');
    const venue = fixture.schedule?.venue;
    const heading = venue ? `${dateAndLocation} · ${venue}` : dateAndLocation;
    return { heading, dateAndLocation, home, opponent: home ? fixture.address.away_team : fixture.address.home_team };
}
