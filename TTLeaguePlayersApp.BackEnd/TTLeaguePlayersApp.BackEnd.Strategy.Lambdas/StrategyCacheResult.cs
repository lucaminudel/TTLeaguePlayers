namespace TTLeaguePlayersApp.BackEnd.Strategy.Lambdas;

public sealed record StrategyCacheResult(string? Json, string League, string Season, DateTimeOffset? ExpiresAt, int RetryAfterSeconds, string? Code);
