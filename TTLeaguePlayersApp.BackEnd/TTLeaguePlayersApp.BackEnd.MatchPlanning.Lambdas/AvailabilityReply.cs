namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.Lambdas;

public sealed record AvailabilityReply(MatchPlanningWrite Write, bool Available);
