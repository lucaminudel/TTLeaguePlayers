import { describe, expect, it } from 'vitest';
import type { ActiveSeason } from '../../../src/contexts/AuthContextDefinition';
import { getFixtureComparisonSelection, hasTeamCaptaincy, readTeamComparisonSelection } from '../../../src/utils/strategyNavigation';

const selection = {
    league: 'CLTTL',
    season: '2026-2027',
    team_division: 'Division 1',
    team_name: 'Home Team',
    opponent_team_name: 'Away Team',
};
const captain: ActiveSeason = {
    league: selection.league,
    season: selection.season,
    team_division: selection.team_division,
    team_name: selection.team_name,
    person_name: 'Test Captain',
    role: 'CAPTAIN',
    latest_kudos: [],
};

describe('strategy navigation', () => {
    it('returns only the API selection from valid route state', () => {
        expect(readTeamComparisonSelection({ ...selection, matchDate: 'unused' })).toEqual(selection);
    });

    it.each([
        null,
        undefined,
        'bad state',
        {},
        { ...selection, league: ' ' },
        { ...selection, season: 2026 },
        { ...selection, team_division: null },
        { ...selection, team_name: '' },
        { ...selection, opponent_team_name: ' ' },
        { ...selection, opponent_team_name: ' home team ' },
        { ...selection, team_name: ' Home Team ', opponent_team_name: 'HOME TEAM' },
    ])('rejects missing, malformed or same-team state %#', state => {
        expect(readTeamComparisonSelection(state)).toBeNull();
    });

    it('rejects a fixture that does not include the selected team', () => {
        expect(getFixtureComparisonSelection(captain, { homeTeam: 'Other Home', awayTeam: 'Other Away' })).toBeNull();
    });

    it.each([
        { ...captain, role: 'PLAYER' },
        { ...captain, league: 'Other league' },
        { ...captain, season: '2025-2026' },
        { ...captain, team_division: 'Division 2' },
        { ...captain, team_name: 'Other team' },
    ])('requires one captaincy to match every part of the selection %#', entry => {
        expect(hasTeamCaptaincy(selection, [entry])).toBe(false);
    });

    it('requires a captaincy but accepts it alongside unrelated registrations', () => {
        expect(hasTeamCaptaincy(selection, [])).toBe(false);
        const unrelated = { ...captain, team_name: 'Another Team', role: 'PLAYER' };
        expect(hasTeamCaptaincy(selection, [unrelated, captain])).toBe(true);
    });
});
