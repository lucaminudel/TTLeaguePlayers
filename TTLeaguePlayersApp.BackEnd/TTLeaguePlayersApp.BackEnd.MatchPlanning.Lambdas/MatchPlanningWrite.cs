namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.Lambdas;

public sealed record MatchPlanningWrite(UniqueFixture Fixture, long MatchDateTime, long? ExpectedVersion);
