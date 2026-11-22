using Amazon.Lambda.Core;
using System.Text.Json.Nodes;

namespace TTLeaguePlayersApp.BackEnd.Strategy.Lambdas;

public sealed class GetTableProjectionsLambda(GetStrategyDataWithCache cache, ILoggerObserver observer)
{
    public async Task<(StrategyCacheResult Cache, JsonObject? Body)> HandleAsync(TableProjectionsRequest request, Dictionary<string, string> claims, ILambdaContext context)
    {
        Strategy.CheckClaims(observer, context, claims, request.League!, request.Season!, request.TeamDivision!, null);
        
        var result = await cache.HandleAsync(request.League!, request.Season!, context);
        if (result.ExpiresAt is { } expiry && expiry <= DateTimeOffset.UtcNow)
            result = result with { Json = null, Code = "strategy_refresh_retry_later", RetryAfterSeconds = 30 };

        var body = result.Json is null ? null : Strategy.CreateTableProjectionsonBody(result, request.TeamDivision!);

        observer.OnRuntimeRegularEvent("GET TABLE PROJECTIONS COMPLETED",
            new() { ["Class"] = nameof(GetTableProjectionsLambda), ["Method"] = nameof(HandleAsync) }, context,
            new() { ["League"] = request.League!, ["Season"] = request.Season!, ["Division"] = request.TeamDivision! }, claims);
        return (result, body);
    }
}
