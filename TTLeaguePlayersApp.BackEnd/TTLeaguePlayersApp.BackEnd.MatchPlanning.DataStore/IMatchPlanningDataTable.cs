namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.DataStore;

public interface IMatchPlanningDataTable
{
    Task<IReadOnlyList<MatchPlan>> ListAsync(LeagueSeasonDivisionTeam team);

    Task<(bool Success, MatchPlan? CurrentFixture)> PutAsync(LeagueSeasonDivisionTeam team, MatchPlan matchPlan);

    Task<(bool Success, MatchPlan? CurrentFixture)> UpdateKickoffAsync(LeagueSeasonDivisionTeam team, MatchPlan matchPlan, long newMatchDateTime);

    Task<(bool Success, MatchPlan? CurrentFixture)> DeleteAsync(LeagueSeasonDivisionTeam team, MatchPlan matchPlan);
}
