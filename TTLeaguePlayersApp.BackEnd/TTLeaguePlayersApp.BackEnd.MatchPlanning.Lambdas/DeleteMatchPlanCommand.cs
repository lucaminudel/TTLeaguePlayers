using TTLeaguePlayersApp.BackEnd.MatchPlanning.DataStore;

namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.Lambdas;

public sealed record DeleteMatchPlanCommand(UniqueFixture Fixture, long OldMatchDateTime, long ExpectedVersion);
