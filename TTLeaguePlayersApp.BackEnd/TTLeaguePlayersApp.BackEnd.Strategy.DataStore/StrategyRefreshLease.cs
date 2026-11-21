namespace TTLeaguePlayersApp.BackEnd.Strategy.DataStore;

public sealed record StrategyRefreshLease(Guid Owner, DateTimeOffset ExpiresAt);
