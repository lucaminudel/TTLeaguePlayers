import { describe, expect, it } from 'vitest';
import type { SavedPlan } from '../../../../src/api/matchPlanningApi';
import { fixtureAddressKey } from '../../../../src/api/matchPlanningApi';
import type { Fixture } from '../../../../src/service/league-season-processors/ActiveSeasonProcessor';
import {
    classifyMaintenance, countPublishedLineups, firstLegKeys, fixtureDescription, fixtureDetail, joinPlanningFixtures, londonNow, scheduledAddress, upcomingFixtures,
} from '../../../../src/service/match-planning/matchPlanningFixtures';

const game = (time: string, homeTeam = 'Morpeth 10', awayTeam = 'Other'): Fixture => ({
    startDateTime: new Date(time), homeTeam, awayTeam, venue: 'Hall', googleMapsUrl: null,
});
const plans = (...values: SavedPlan[]) => new Map(values.map(plan => [fixtureAddressKey(plan), plan]));
const saved = (fixture: Fixture, version = 1): SavedPlan => ({
    ...scheduledAddress(fixture), stored_match_date_time: fixture.startDateTime.getTime() / 1000, version,
    availability_requested: true, players_availability: { Jo: false }, match_lineup: ['Jo'],
});

describe('Match Planning fixture decisions', () => {
    it('shows the wall-clock date and opponent for home and away fixtures without inventing a venue', () => {
        const home = game('2026-10-09T18:45:00Z');
        const away = game('2026-10-16T00:05:00Z', 'Other', 'Morpeth 10');
        const [scheduled, savedOnly] = joinPlanningFixtures([home], plans(saved(away)));

        expect(scheduledAddress(home)).toEqual({ home_team: 'Morpeth 10', away_team: 'Other', fixture_date: '20261009' });
        expect(fixtureDetail(scheduled, 'Morpeth 10')).toEqual({
            heading: 'Fri 9 Oct · 18:45 · Home · Hall', dateAndLocation: 'Fri 9 Oct · 18:45 · Home',
            home: true, opponent: 'Other',
        });
        expect(fixtureDetail(savedOnly, 'Morpeth 10')).toEqual({
            heading: 'Fri 16 Oct · 00:05 · Away', dateAndLocation: 'Fri 16 Oct · 00:05 · Away',
            home: false, opponent: 'Other',
        });
        expect(fixtureDescription(scheduled, 'Morpeth 10')).toBe('Fri 9th Oct 18:45 · Home · Hall · vs Other');
        expect(fixtureDescription(savedOnly, 'Morpeth 10')).toBe('Fri 16th Oct 00:05 · Away · vs Other');
    });

    it('finds the first leg in a two-team division and leaves an absent schedule unclassified', () => {
        const home = game('2026-10-09T18:45:00Z');
        const away = game('2027-01-08T18:45:00Z', 'Other', 'Morpeth 10');
        expect([...firstLegKeys([away, home])]).toEqual([fixtureAddressKey(scheduledAddress(home))]);
        expect(firstLegKeys(undefined).size).toBe(0);
    });

    it('joins only the same ordered pair and date and keeps an unmatched old plan without a venue', () => {
        const old = game('2026-12-08T11:00:00Z');
        const samePairLater = game('2026-12-09T11:00:00Z');
        const reversed = game('2026-12-08T11:00:00Z', 'Other', 'Morpeth 10');
        const differentOpponent = game('2026-12-08T19:30:00Z', 'Morpeth 10', 'Third');
        const rows = joinPlanningFixtures([samePairLater, reversed, differentOpponent], plans(saved(old)));
        expect(rows).toHaveLength(4);
        expect(rows.filter(row => row.saved)).toMatchObject([{ address: scheduledAddress(old), saved: saved(old) }]);
        expect(rows.find(row => row.saved)?.schedule).toBeUndefined();
        expect(rows.at(-1)?.schedule).toEqual(samePairLater);
    });

    it('includes equality and the 19:30 fixture at noon on 8 December, excluding both earlier fixtures', () => {
        const values = ['2026-12-07T19:30:00Z', '2026-12-08T11:00:00Z', '2026-12-08T12:00:00Z', '2026-12-08T19:30:00Z'];
        const rows = joinPlanningFixtures(values.map(time => game(time, 'Morpeth 10', time)), plans());
        expect(upcomingFixtures(rows, londonNow(new Date('2026-12-08T12:00:00Z'))).map(row => row.address.away_team))
            .toEqual(values.slice(2));
    });

    it.each([
        ['2026-07-04T23:15:00Z', '2026-07-05T00:15:00Z'],
        ['2026-12-08T23:15:00Z', '2026-12-08T23:15:00Z'],
        ['2026-03-29T00:59:59Z', '2026-03-29T00:59:59Z'],
        ['2026-03-29T01:00:00Z', '2026-03-29T02:00:00Z'],
        ['2026-10-25T00:59:59Z', '2026-10-25T01:59:59Z'],
        ['2026-10-25T01:00:00Z', '2026-10-25T01:00:00Z'],
    ])('encodes London wall time for %s as %s', (instant, expected) => {
        expect(londonNow(new Date(instant))).toBe(Date.parse(expected) / 1000);
    });

    it.each([9, 10])('ends leg one at the first unordered repeat, after %i earlier fixtures', firstLegLength => {
        const opponents = Array.from({ length: 20 }, (_, index) => `Opponent ${String(index % 10)}`);
        if (firstLegLength === 9) [opponents[9], opponents[10]] = [opponents[10], opponents[9]];
        const fixtures = opponents.map((opponent, index) => {
            const kickoff = new Date(Date.UTC(2026, 9, index + 1, 18)).toISOString();
            return index === firstLegLength ? game(kickoff, opponent, 'Morpeth 10') : game(kickoff, 'Morpeth 10', opponent);
        });
        const keys = firstLegKeys([...fixtures].reverse());
        expect([...keys]).toEqual(fixtures.slice(0, firstLegLength).map(fixture => fixtureAddressKey(scheduledAddress(fixture))));
        expect(firstLegKeys(fixtures.slice(0, 10)).size).toBe(0);
        expect(keys.has(fixtureAddressKey(saved(game('2026-11-01T18:00:00Z'))))).toBe(false);
    });

    it('compares each kickoff to the last stored kickoff and differentiates a missing schedule from failure', () => {
        const old = game('2026-12-08T19:00:00Z');
        const moved = game('2026-12-08T21:00:00Z');
        const late = game('2026-12-08T21:00:01Z');
        const classify = (changed: Fixture, before: SavedPlan) =>
            classifyMaintenance(joinPlanningFixtures([changed], plans(before))[0], true);
        expect(classify(old, saved(old))).toBeUndefined();
        expect(classify(moved, saved(old))).toBe('update-kickoff');
        expect(classify(late, saved(old))).toBe('offer-removal');
        expect(classify(late, saved(moved, 2))).toBe('update-kickoff');
        const missing = joinPlanningFixtures(undefined, plans(saved(old)))[0];
        expect(classifyMaintenance(missing, false)).toBeUndefined();
        expect(classifyMaintenance(missing, true)).toBe('offer-removal');
        const midnight = game('2026-12-09T00:01:00Z');
        const night = game('2026-12-08T23:59:00Z');
        const [previous, next] = joinPlanningFixtures([midnight], plans(saved(night)));
        expect(classifyMaintenance(previous, true)).toBe('offer-removal');
        expect(classifyMaintenance(next, true)).toBeUndefined();
    });

    it('counts all saved season lineups once per roster member without relying on the schedule', () => {
        const home = game('2026-12-07T19:00:00Z');
        const away = game('2026-12-06T19:00:00Z', 'Other', 'Morpeth 10');
        const missing = game('2026-12-05T19:00:00Z');
        const upcomingHome = game('2026-12-10T19:00:00Z');
        const requestOnly = game('2026-12-11T19:00:00Z');
        const seasonPlans = plans(
            { ...saved(home), match_lineup: ['Jo', 'Jo', 'Former player'] }, saved(away), saved(missing), saved(upcomingHome),
            { ...saved(requestOnly), match_lineup: null },
        );
        const counts = countPublishedLineups(seasonPlans.values(), 'Morpeth 10', ['Jo', 'Unselected']);
        expect([...counts]).toEqual([['Jo', { home: 3, away: 1 }], ['Unselected', { home: 0, away: 0 }]]);
    });
});
