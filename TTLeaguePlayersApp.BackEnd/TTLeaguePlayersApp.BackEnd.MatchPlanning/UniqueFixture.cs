namespace TTLeaguePlayersApp.BackEnd.MatchPlanning;

public sealed record UniqueFixture(
    string HomeTeam, 
    string AwayTeam, 
    DateOnly MatchDate
);
