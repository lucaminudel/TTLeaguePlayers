using Amazon.Lambda.Core;
using System.Text.Json.Nodes;

namespace TTLeaguePlayersApp.BackEnd.Strategy.Lambdas;

public sealed class GetTeamComparisonsLambda(GetStrategyDataWithCache cache, ILoggerObserver observer)
{
    public async Task<(StrategyCacheResult Cache, JsonObject? Body)> HandleAsync(TeamComparisonsRequest request, Dictionary<string, string> claims, ILambdaContext context)
    {
        Strategy.CheckClaims(observer, context, claims, request.League!, request.Season!, request.TeamDivision!, request.TeamName);

        var result = await cache.HandleAsync(request.League!, request.Season!, context);

        if (result.ExpiresAt is { } expiry && expiry <= DateTimeOffset.UtcNow)
            result = result with { Json = null, Code = "strategy_refresh_retry_later", RetryAfterSeconds = 30 };

        var body = result.Json is null ? null : Strategy.CreateTeamComparisonJsonBody(result, request.TeamDivision!, request.TeamName!, request.OpponentTeamName!);

        observer.OnRuntimeRegularEvent("GET TEAM COMPARISONS COMPLETED",
            new() { ["Class"] = nameof(GetTeamComparisonsLambda), ["Method"] = nameof(HandleAsync) }, context,
            new() { ["League"] = request.League!, ["Season"] = request.Season!, ["Division"] = request.TeamDivision! }, claims);
        return (result, body);
    }
}
