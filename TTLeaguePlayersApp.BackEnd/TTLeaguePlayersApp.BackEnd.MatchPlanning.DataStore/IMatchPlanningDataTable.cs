namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.DataStore;

public interface IMatchPlanningDataTable
{
    Task<IReadOnlyList<MatchPlan>> ListAsync(LeagueSeasonDivisionTeam team);

    Task<(bool Success, MatchPlan? CurrentFixture)> PutAsync(LeagueSeasonDivisionTeam team, MatchPlan matchPlan);
    
    Task<(long? SavedVersion, MatchPlan? CurrentFixture)> UpdateRequestAsync(LeagueSeasonDivisionTeam team, UniqueFixture fixture, 
        bool requested, (long MatchDateTime, long Version) expected);

    Task<(long? SavedVersion, MatchPlan? CurrentFixture)> UpdateReplyAsync(LeagueSeasonDivisionTeam team, UniqueFixture fixture, 
        string playerName, bool available, (long MatchDateTime, long Version) expected);

    Task<(long? SavedVersion, MatchPlan? CurrentFixture)> UpdateLineupAsync(LeagueSeasonDivisionTeam team, UniqueFixture fixture, 
    IReadOnlyList<string> playerNames, (long MatchDateTime, long Version) expected);

    Task<(bool Success, MatchPlan? CurrentFixture)> UpdateKickoffAsync(LeagueSeasonDivisionTeam team, MatchPlan matchPlan, long newMatchDateTime);

    Task<(bool Success, MatchPlan? CurrentFixture)> DeleteAsync(LeagueSeasonDivisionTeam team, MatchPlan matchPlan);
}
