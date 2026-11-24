import type { StrategySelection, TeamComparisonSelection } from '../api/strategyApi';
import type { ActiveSeason } from '../contexts/AuthContextDefinition';
import type { Fixture } from '../service/league-season-processors/ActiveSeasonProcessor';
import { isCaptainSeason } from './activeSeasonUtils';

function isNonBlankString(value: unknown): value is string {
    return typeof value === 'string' && value.trim().length > 0;
}

export function readTeamComparisonSelection(value: unknown): TeamComparisonSelection | null {
    if (typeof value !== 'object' || value === null) return null;

    const { league, season, team_division, team_name, opponent_team_name } =
        value as Partial<Record<keyof TeamComparisonSelection, unknown>>;
    if (!isNonBlankString(league) || !isNonBlankString(season) || !isNonBlankString(team_division) ||
        !isNonBlankString(team_name) || !isNonBlankString(opponent_team_name) ||
        team_name.trim().toLowerCase() === opponent_team_name.trim().toLowerCase()) {
        return null;
    }

    return { league, season, team_division, team_name, opponent_team_name };
}

export function getFixtureComparisonSelection(
    season: ActiveSeason,
    fixture: Pick<Fixture, 'homeTeam' | 'awayTeam'>,
): TeamComparisonSelection | null {
    const { league, season: seasonName, team_division, team_name } = season;
    const opponent = fixture.homeTeam === team_name ? fixture.awayTeam
        : fixture.awayTeam === team_name ? fixture.homeTeam : null;

    return readTeamComparisonSelection({ league, season: seasonName, team_division, team_name, opponent_team_name: opponent });
}

export function hasTeamCaptaincy(
    selection: StrategySelection & { team_name: string },
    activeSeasons: readonly ActiveSeason[],
): boolean {
    const { league, season, team_division, team_name } = selection;
    return activeSeasons.some(entry => isCaptainSeason(entry) &&
        entry.league === league && entry.season === season &&
        entry.team_division === team_division && entry.team_name === team_name);
}
