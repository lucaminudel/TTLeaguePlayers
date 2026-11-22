using System.Net;
using Amazon.Lambda.TestUtilities;
using Amazon.Lambda.APIGatewayEvents;
using TTLeaguePlayersApp.BackEnd.Tests;
using TTLeaguePlayersApp.BackEnd.Strategy.Lambdas;
using TTLeaguePlayersApp.BackEnd.Strategy.DataStore;
using TTLeaguePlayersApp.BackEnd.Strategy.TT365.Tests;
using TTLeaguePlayersApp.BackEnd.Configuration.DataStore;
using Xunit;
using FluentAssertions;

namespace TTLeaguePlayersApp.BackEnd.APIGateway.Tests;

public sealed class StrategyGatewayTests
{
    private static ActiveSeasonStrategyConfig SeasonConfig() => Clttl2026TestConfig.Load();

    private static ApiGatewayProxyHandler Handler(ILoggerObserver observer)
    {
        var cache = new GetStrategyDataWithCache(new UnusedStrategyTable(), [SeasonConfig()],
            _ => throw new InvalidOperationException("Processor must not run"), observer);
        return new ApiGatewayProxyHandler(
            null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, "*",
            new GetTeamComparisonsLambda(cache, observer), new GetTableProjectionsLambda(cache, observer), observer);
    }

    private static APIGatewayProxyRequest Request(string method, string path, Dictionary<string, string>? query = null)
        => new() { HttpMethod = method, Path = path, QueryStringParameters = query };

    private static Dictionary<string, string> ComparisonQuery()
        => new()
        {
            ["league"] = "CLTTL",
            ["season"] = "2026-2027",
            ["team_division"] = "Division 4",
            ["team_name"] = "Home",
            ["opponent_team_name"] = "Away"
        };

    private static Dictionary<string, string> ProjectionQuery()
        => new()
        {
            ["league"] = "CLTTL",
            ["season"] = "2026-2027",
            ["team_division"] = "Division 4"
        };

    [Theory]
    [InlineData("/strategy/team-comparisons", "GET TEAM COMPARISONS COMPLETED")]
    [InlineData("/strategy/table-projections", "GET TABLE PROJECTIONS COMPLETED")]
    public async Task StrategyRoutes_RejectUnknownSeason(string path, string completionEvent)
    {
        var observer = new SpyLoggerObserver();
        var handler = Handler(observer);
        var unknown = StrategyQuery(path);
        unknown["season"] = "1900-1901";
        var notFound = await handler.Dispatch(Request("GET", path, unknown), new TestLambdaContext());

        notFound.StatusCode.Should().Be((int)HttpStatusCode.NotFound);
        observer.RuntimeRegularEvents.Count(e => e.EventName == completionEvent).Should().Be(1);
    }

    [Theory]
    [InlineData("/strategy/team-comparisons", "league")]
    [InlineData("/strategy/team-comparisons", "season")]
    [InlineData("/strategy/team-comparisons", "team_division")]
    [InlineData("/strategy/team-comparisons", "team_name")]
    [InlineData("/strategy/team-comparisons", "opponent_team_name")]
    [InlineData("/strategy/table-projections", "league")]
    [InlineData("/strategy/table-projections", "season")]
    [InlineData("/strategy/table-projections", "team_division")]
    public async Task StrategyRoutes_RejectEachMissingRequiredInput(string path, string missingParameter)
    {
        var query = StrategyQuery(path);
        query.Remove(missingParameter);

        var response = await Handler(new SpyLoggerObserver()).Dispatch(
            Request("GET", path, query),
            new TestLambdaContext());

        response.StatusCode.Should().Be((int)HttpStatusCode.BadRequest);
        response.Body.Should().Contain(missingParameter);
    }

    [Theory]
    [InlineData("/strategy/team-comparisons")]
    [InlineData("/strategy/table-projections")]
    public async Task StrategyOptions_IsUnauthenticatedPreflightWithGetAllowed(string path)
    {
        var response = await Handler(new SpyLoggerObserver()).Dispatch(Request("OPTIONS", path), new TestLambdaContext());

        response.StatusCode.Should().Be((int)HttpStatusCode.OK);
        response.Headers["Access-Control-Allow-Methods"].Should().Contain("GET");
        response.Headers["Access-Control-Expose-Headers"].Should().Contain("Retry-After");
    }

    [Theory]
    [InlineData("POST", "/strategy/team-comparisons")]
    [InlineData("POST", "/strategy/table-projections")]
    public async Task StrategyRoutes_RejectUnsupportedMethods(string method, string path)
    {
        var response = await Handler(new SpyLoggerObserver()).Dispatch(Request(method, path), new TestLambdaContext());

        response.StatusCode.Should().Be((int)HttpStatusCode.MethodNotAllowed);
    }

    private static Dictionary<string, string> StrategyQuery(string path) =>
        path == "/strategy/team-comparisons" ? ComparisonQuery() : ProjectionQuery();

    private sealed class UnusedStrategyTable : IStrategyCacheDataTable
    {
        public Task<StrategySnapshot?> ReadSnapshotAsync(string league, string season, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Store must not run");
        public Task<StrategyRefreshLease> AcquireRefreshLeaseAsync(string league, string season, Guid owner, DateTimeOffset now, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Store must not run");
        public Task<bool> PublishSnapshotAsync(string league, string season, Guid owner, StrategySnapshot snapshot, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Store must not run");
        public Task<bool> ReleaseRefreshLeaseAsync(string league, string season, Guid owner, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Store must not run");
    }
}
