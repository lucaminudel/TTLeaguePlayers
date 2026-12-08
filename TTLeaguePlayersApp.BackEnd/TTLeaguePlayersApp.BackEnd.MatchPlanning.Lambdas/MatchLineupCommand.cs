namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.Lambdas;

public sealed record MatchLineupCommand(MatchPlanningWrite Write, IReadOnlyList<string> PlayerNames);
