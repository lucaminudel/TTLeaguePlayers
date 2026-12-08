namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.Lambdas;

public sealed record SavedMatchPlanningLock(long StoredMatchDateTime, long Version);
