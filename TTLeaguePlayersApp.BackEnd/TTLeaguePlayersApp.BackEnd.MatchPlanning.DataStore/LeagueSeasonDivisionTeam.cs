namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.DataStore;

public sealed record LeagueSeasonDivisionTeam(
    string League, 
    string Season, 
    string Division, 
    string TeamName
);
