namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.Lambdas;

public sealed record AvailabilityRequest(MatchPlanningWrite Write, bool Requested);
