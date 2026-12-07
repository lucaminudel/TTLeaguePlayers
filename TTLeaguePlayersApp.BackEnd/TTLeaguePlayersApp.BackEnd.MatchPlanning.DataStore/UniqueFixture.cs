namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.DataStore;

public sealed record UniqueFixture(
    string HomeTeam, 
    string AwayTeam, 
    DateOnly MatchDate
);
