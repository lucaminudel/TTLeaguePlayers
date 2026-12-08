using TTLeaguePlayersApp.BackEnd.MatchPlanning.DataStore;

namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.Lambdas;

public sealed record UpdateMatchKickoffCommand(
    UniqueFixture Fixture, long OldMatchDateTime, long NewMatchDateTime, long ExpectedVersion);
