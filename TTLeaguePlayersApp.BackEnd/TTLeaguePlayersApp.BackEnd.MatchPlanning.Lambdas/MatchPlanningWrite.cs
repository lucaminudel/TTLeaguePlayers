using TTLeaguePlayersApp.BackEnd.MatchPlanning.DataStore;

namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.Lambdas;

public sealed record MatchPlanningWrite(UniqueFixture Fixture, long MatchDateTime, long? ExpectedVersion);
