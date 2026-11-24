using Amazon.Lambda.TestUtilities;
using Amazon.Lambda.APIGatewayEvents;

using TTLeaguePlayersApp.BackEnd.Tests;
using TTLeaguePlayersApp.BackEnd.APIGateway;
using TTLeaguePlayersApp.BackEnd.Strategy.DataStore;
using TTLeaguePlayersApp.BackEnd.Configuration.DataStore;
using Xunit;

namespace TTLeaguePlayersApp.BackEnd.Strategy.Lambdas.Tests;

public sealed class StrategyCacheTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);
    private const string Json = """
        {
          "Division 4": {
            "name": "Division 4", "strengthGroupsCount": 2, "bonusPointsPerMatchPlayed": 3,
            "teams": {
              "Home": { "name": "Home", "players": { "One": { "name": "One" } }, "recentStrengthGroup": 1, "finalPointsForecast": 20,
                        "recentWinsPercentage": 62.5, "recentStrength": 0 },
              "Away": { "name": "Away", "players": {}, "recentStrengthGroup": 2, "finalPointsForecast": 30,
                        "recentWinsPercentage": 0, "recentStrength": 51.25 },
              "Other": { "name": "Other", "players": {}, "recentStrengthGroup": 1, "finalPointsForecast": 10,
                         "recentWinsPercentage": null, "recentStrength": null }
            }
          },
          "Division 5": { "name": "Division 5", "teams": {} }
        }
        """;

    [Theory]
    [InlineData(23, false)]
    [InlineData(24, true)]
    [InlineData(72, true)]
    public async Task SnapshotAgeControlsRefreshAndFallback(int ageHours, bool refresh)
    {
        var table = new FakeTable { Snapshot = new(Json, Now.AddHours(-ageHours)) };
        var observer = new SpyLoggerObserver();
        var cache = CreateCache(table, () => throw new StrategySourceCheckException("Ranking", "unavailable"), observer);

        var result = await cache.HandleAsync("CLTTL", "2026", new TestLambdaContext());

        Assert.Equal(refresh ? 1 : 0, table.Acquisitions);
        Assert.Equal(ageHours < 72 ? Json : null, result.Json);
        Assert.Equal(ageHours < 72 ? null : "strategy_refresh_retry_later", result.Code);
        Assert.Equal(refresh ? 1 : 0, table.Releases);
        Assert.Equal("GET STRATEGY DATA WITH CACHE", observer.RuntimeRegularEvents[0].EventName);
        if (refresh)
        {
            Assert.Single(observer.RuntimeRegularEvents);
            Assert.Equal(ageHours < 72 ? "STALE_CACHE_FALLBACK" : "RETRY_LATER", Assert.Single(observer.RuntimeErrorParameters)!["Outcome"]);
        }
        else
        {
            Assert.Equal("GET STRATEGY DATA WITH CACHE COMPLETED", observer.RuntimeRegularEvents[1].EventName);
            Assert.Equal("CACHE_HIT", observer.RuntimeRegularEvents[1].Parameters!["Outcome"]);
        }
    }

    [Fact]
    public async Task MissingSnapshotPublishesCalculatedData()
    {
        var table = new FakeTable();
        var processor = new StrategyProcessorFake();
        var observer = new SpyLoggerObserver();
        var cache = CreateCache(table, () => processor, observer);

        var result = await cache.HandleAsync("CLTTL", "2026", new TestLambdaContext());

        Assert.Equal("{}", result.Json);
        Assert.Equal(Now.AddHours(72), result.ExpiresAt);
        Assert.Equal(result.Json, table.Snapshot!.Json);
        Assert.Equal(new[] { "divisions", "rankings", "tables", "fixtures" }, processor.Calls);
        Assert.Equal("GET STRATEGY DATA WITH CACHE COMPLETED", observer.RuntimeRegularEvents[1].EventName);
        Assert.Equal("REFRESHED", observer.RuntimeRegularEvents[1].Parameters!["Outcome"]);
    }

    [Fact]
    public async Task ActiveLeaseReturnsPendingWithoutRunningProcessor()
    {
        var table = new FakeTable { Snapshot = new(Json, Now.AddHours(-25)), ExistingLease = new(Guid.NewGuid(), Now.AddSeconds(17)) };
        var observer = new SpyLoggerObserver();
        var cache = CreateCache(table, () => throw new Exception("Processor must not run"), observer);

        var result = await cache.HandleAsync("CLTTL", "2026", new TestLambdaContext());

        Assert.Null(result.Json);
        Assert.Equal("strategy_refresh_in_progress", result.Code);
        Assert.Equal(17, result.RetryAfterSeconds);
        Assert.Equal(1, table.Acquisitions);
        Assert.Equal("GET STRATEGY DATA WITH CACHE COMPLETED", observer.RuntimeRegularEvents[1].EventName);
        Assert.Equal("REFRESH_IN_PROGRESS", observer.RuntimeRegularEvents[1].Parameters!["Outcome"]);
    }

    [Theory]
    [InlineData(25, true)]
    [InlineData(72, false)]
    public async Task FailedPublicationReturnsOnlyUsableSnapshot(int ageHours, bool usable)
    {
        var table = new FakeTable { Snapshot = new(Json, Now.AddHours(-ageHours)), PublishResult = false };
        var cache = CreateCache(table, () => new StrategyProcessorFake());

        var result = await cache.HandleAsync("CLTTL", "2026", new TestLambdaContext());

        Assert.Equal(usable ? Json : null, result.Json);
        Assert.Equal(usable ? null : "strategy_refresh_retry_later", result.Code);
        Assert.Equal(1, table.Releases);
    }

    [Fact]
    public async Task SourceFailureLogsSourceAndStageWithOriginalException()
    {
        var table = new FakeTable();
        var observer = new SpyLoggerObserver();
        var failure = new StrategySourceCheckException("Ranking", "unavailable", new HttpRequestException("connection"), "fetch");
        var cache = CreateCache(table, () => throw failure, observer);

        var result = await cache.HandleAsync("CLTTL", "2026", new TestLambdaContext());

        Assert.Equal("strategy_refresh_retry_later", result.Code);
        Assert.Same(failure.InnerException, Assert.Single(observer.RuntimeErrors));
        var parameters = Assert.Single(observer.RuntimeErrorParameters)!;
        Assert.Equal("Ranking", parameters["Source"]);
        Assert.Equal("fetch", parameters["Stage"]);
        Assert.Equal("RETRY_LATER", parameters["Outcome"]);
        Assert.Single(observer.RuntimeRegularEvents);
    }

    [Fact]
    public async Task PublishDynamoFailureReturnsUsableSnapshotAndReleasesLease()
    {
        var table = new FakeTable { Snapshot = new(Json, Now.AddHours(-25)), PublishFailure = true };
        var cache = CreateCache(table, () => new StrategyProcessorFake());

        var result = await cache.HandleAsync("CLTTL", "2026", new TestLambdaContext());

        Assert.Equal(Json, result.Json);
        Assert.Equal(1, table.Releases);
    }

    [Fact]
    public async Task UnexpectedFailureReleasesLeaseAndPropagates()
    {
        var table = new FakeTable();
        var observer = new SpyLoggerObserver();
        var cache = CreateCache(table, () => throw new InvalidOperationException("bad configuration"), observer);

        var failure = await Record.ExceptionAsync(() => cache.HandleAsync("CLTTL", "2026", new TestLambdaContext()));

        Assert.IsType<InvalidOperationException>(failure);
        Assert.Equal(1, table.Releases);
        Assert.Single(observer.RuntimeRegularEvents);
        Assert.Single(observer.RuntimeErrors);
    }

    [Fact]
    public async Task ExpiredDuringFailedRefreshCannotBeReturned()
    {
        var clock = Now;
        var table = new FakeTable { Snapshot = new(Json, Now.AddHours(-72).AddSeconds(1)) };
        var cache = CreateCache(table, () =>
        {
            clock = Now.AddSeconds(1);
            throw new StrategySourceCheckException("Ranking", "unavailable");
        }, clock: () => clock);

        var result = await cache.HandleAsync("CLTTL", "2026", new TestLambdaContext());

        Assert.Null(result.Json);
        Assert.Equal("strategy_refresh_retry_later", result.Code);
        Assert.Equal(1, table.Releases);
    }

    [Fact]
    public async Task HandlersShapeTheSameCachedJsonIndependently()
    {
        var table = new FakeTable { Snapshot = new(Json, DateTimeOffset.UtcNow) };
        var observer = new SpyLoggerObserver();
        var cache = CreateCache(table, () => throw new Exception("Processor must not run"), observer, () => DateTimeOffset.UtcNow);
        var claims = new Dictionary<string, string>();

        var comparison = await new GetTeamComparisonsLambda(cache, observer).HandleAsync(
            new("CLTTL", "2026", "division 4", "home", "away"), claims, new TestLambdaContext());
        var projection = await new GetTableProjectionsLambda(cache, observer).HandleAsync(
            new("CLTTL", "2026", "Division 4"), claims, new TestLambdaContext());

        var comparisonTeams = comparison.Body!["divisions"]!["Division 4"]!["teams"]!.AsObject();
        var projectedTeams = projection.Body!["divisions"]!["Division 4"]!["teams"]!.AsObject();
        Assert.Single(comparison.Body!["divisions"]!.AsObject());
        Assert.Single(projection.Body!["divisions"]!.AsObject());
        Assert.Equal(2, comparisonTeams.Count);
        Assert.NotNull(comparisonTeams["Home"]!["players"]);
        Assert.Equal(3, projectedTeams.Count);
        Assert.Null(projectedTeams["Home"]!["players"]);
        Assert.Equal(1, projectedTeams["Home"]!["recentStrengthGroup"]!.GetValue<int>());
        Assert.Equal(20, projectedTeams["Home"]!["finalPointsForecast"]!.GetValue<int>());
        Assert.Equal(62.5m, projectedTeams["Home"]!["recentWinsPercentage"]!.GetValue<decimal>());
        Assert.Equal(0m, projectedTeams["Home"]!["recentStrength"]!.GetValue<decimal>());
        Assert.Equal(0m, projectedTeams["Away"]!["recentWinsPercentage"]!.GetValue<decimal>());
        Assert.Equal(51.25m, projectedTeams["Away"]!["recentStrength"]!.GetValue<decimal>());
        var other = projectedTeams["Other"]!.AsObject();
        Assert.True(other.ContainsKey("recentWinsPercentage"));
        Assert.True(other.ContainsKey("recentStrength"));
        Assert.Null(other["recentWinsPercentage"]);
        Assert.Null(other["recentStrength"]);
        Assert.Null(projection.Body!["divisions"]!["Division 4"]!["bonusPointsPerMatchPlayed"]);
        Assert.Equal("CLTTL", projection.Body!["league"]!.GetValue<string>());
        Assert.Equal(2, observer.SecurityErrors.Count);
        Assert.Equal(Json, table.Snapshot!.Json);
        Assert.Equal(new[] { "GET STRATEGY DATA WITH CACHE", "GET STRATEGY DATA WITH CACHE COMPLETED", "GET TEAM COMPARISONS COMPLETED",
            "GET STRATEGY DATA WITH CACHE", "GET STRATEGY DATA WITH CACHE COMPLETED", "GET TABLE PROJECTIONS COMPLETED" },
            observer.RuntimeRegularEvents.Select(entry => entry.EventName));
        Assert.Equal(new[] { nameof(GetStrategyDataWithCache), nameof(GetStrategyDataWithCache), nameof(GetTeamComparisonsLambda),
            nameof(GetStrategyDataWithCache), nameof(GetStrategyDataWithCache), nameof(GetTableProjectionsLambda) },
            observer.RuntimeRegularSources.Select(source => source["Class"]));
        Assert.All(observer.RuntimeRegularSources, source => Assert.Equal("HandleAsync", source["Method"]));
    }

    [Theory]
    [InlineData("[{\"league\":\"CLTTL\",\"season\":\"2026\",\"team_division\":\"Division 4\",\"team_name\":\"Home\",\"person_name\":\"A\"}]", 0)]
    [InlineData("not-json", 1)]
    public async Task ClaimDiagnosticsAcceptMatchingClaimsAndLogMalformedClaims(string claim, int securityErrors)
    {
        var table = new FakeTable { Snapshot = new(Json, DateTimeOffset.UtcNow) };
        var observer = new SpyLoggerObserver();
        var cache = CreateCache(table, () => throw new Exception("Processor must not run"), observer, () => DateTimeOffset.UtcNow);
        var handler = new GetTeamComparisonsLambda(cache, observer);

        var result = await handler.HandleAsync(new("CLTTL", "2026", "Division 4", "Home", "Away"),
            new() { ["custom:active_seasons"] = claim }, new TestLambdaContext());

        Assert.NotNull(result.Body);
        Assert.Equal(securityErrors, observer.SecurityErrors.Count);
    }

    [Theory]
    [InlineData("", "Away", 400)]
    [InlineData("Home", "Home", 400)]
    [InlineData("Missing", "Away", 404)]
    public async Task GatewayRejectsInvalidOrMissingTeam(string team, string opponent, int expectedStatus)
    {
        var table = new FakeTable { Snapshot = new(Json, DateTimeOffset.UtcNow) };
        var observer = new SpyLoggerObserver();
        var cache = CreateCache(table, () => throw new Exception("Processor must not run"), observer, () => DateTimeOffset.UtcNow);
        var gateway = new ApiGatewayProxyHandler(null!, null!, null!, null!, null!, null!, null!, null!, null!,
            null!, null!, "*", new(cache, observer), new(cache, observer), observer);
        var request = new APIGatewayProxyRequest
        {
            HttpMethod = "GET", Path = "/strategy/team-comparisons", Headers = new Dictionary<string, string>(),
            QueryStringParameters = new Dictionary<string, string>
            {
                ["league"] = "CLTTL", ["season"] = "2026", ["team_division"] = "Division 4",
                ["team_name"] = team, ["opponent_team_name"] = opponent
            }
        };

        var response = await gateway.Dispatch(request, new TestLambdaContext());

        Assert.Equal(expectedStatus, response.StatusCode);
    }

    [Theory]
    [InlineData("/strategy/team-comparisons")]
    [InlineData("/strategy/table-projections")]
    public async Task GatewayReturnsShapedResponseFromCache(string path)
    {
        var table = new FakeTable { Snapshot = new(Json, DateTimeOffset.UtcNow) };
        var observer = new SpyLoggerObserver();
        var cache = CreateCache(table, () => throw new Exception("Processor must not run"), observer, () => DateTimeOffset.UtcNow);
        var gateway = new ApiGatewayProxyHandler(null!, null!, null!, null!, null!, null!, null!, null!, null!,
            null!, null!, "*", new(cache, observer), new(cache, observer), observer);
        var request = new APIGatewayProxyRequest
        {
            HttpMethod = "GET", Path = path, Headers = new Dictionary<string, string>(),
            QueryStringParameters = new Dictionary<string, string>
            {
                ["league"] = "CLTTL", ["season"] = "2026", ["team_division"] = "Division 4",
                ["team_name"] = "Home", ["opponent_team_name"] = "Away"
            }
        };

        var response = await gateway.Dispatch(request, new TestLambdaContext());

        Assert.Equal(200, response.StatusCode);
        using var body = System.Text.Json.JsonDocument.Parse(response.Body);
        Assert.Equal("CLTTL", body.RootElement.GetProperty("league").GetString());
        Assert.Equal(path.EndsWith("team-comparisons") ? 2 : 3,
            body.RootElement.GetProperty("divisions").GetProperty("Division 4").GetProperty("teams").EnumerateObject().Count());
    }

    [Theory]
    [InlineData("/strategy/team-comparisons")]
    [InlineData("/strategy/table-projections")]
    public async Task GatewayReturnsPendingAndRetryHeaderForActiveLease(string path)
    {
        var table = new FakeTable { ExistingLease = new(Guid.NewGuid(), Now.AddSeconds(17)) };
        var observer = new SpyLoggerObserver();
        var cache = CreateCache(table, () => throw new Exception("Processor must not run"), observer);
        var gateway = new ApiGatewayProxyHandler(null!, null!, null!, null!, null!, null!, null!, null!, null!,
            null!, null!, "*", new(cache, observer), new(cache, observer), observer);
        var request = new APIGatewayProxyRequest
        {
            HttpMethod = "GET", Path = path, Headers = new Dictionary<string, string>(),
            QueryStringParameters = new Dictionary<string, string>
            {
                ["league"] = "CLTTL", ["season"] = "2026", ["team_division"] = "Division 4",
                ["team_name"] = "Home", ["opponent_team_name"] = "Away"
            }
        };

        var response = await gateway.Dispatch(request, new TestLambdaContext());

        Assert.Equal(202, response.StatusCode);
        Assert.Equal("17", response.Headers["Retry-After"]);
        Assert.Contains("Retry-After", response.Headers["Access-Control-Expose-Headers"]);
        Assert.Contains("strategy_refresh_in_progress", response.Body);
    }

    [Theory]
    [InlineData(true, 503, "strategy_cache_unavailable")]
    [InlineData(false, 500, "strategy_internal_error")]
    public async Task GatewayDistinguishesStoreFailureFromUnexpectedFailure(bool readFails, int status, string code)
    {
        var table = new FakeTable { ReadFailure = readFails };
        var observer = new SpyLoggerObserver();
        var cache = CreateCache(table, () => throw new InvalidOperationException("secret detail"), observer);
        var gateway = new ApiGatewayProxyHandler(null!, null!, null!, null!, null!, null!, null!, null!, null!,
            null!, null!, "*", new(cache, observer), new(cache, observer), observer);
        var request = new APIGatewayProxyRequest
        {
            HttpMethod = "GET", Path = "/strategy/table-projections", Headers = new Dictionary<string, string>(),
            QueryStringParameters = new Dictionary<string, string> { ["league"] = "CLTTL", ["season"] = "2026", ["team_division"] = "Division 4" }
        };

        var response = await gateway.Dispatch(request, new TestLambdaContext());

        Assert.Equal(status, response.StatusCode);
        Assert.Contains(code, response.Body);
        Assert.DoesNotContain("secret detail", response.Body);
    }

    private static GetStrategyDataWithCache CreateCache(FakeTable table, Func<IStrategyProcessor> processor,
        SpyLoggerObserver? observer = null, Func<DateTimeOffset>? clock = null) =>
        new(table, [new ActiveSeasonStrategyConfig("CLTTL", "2026", "test", new Dictionary<string, Uri>())],
            _ => processor(), observer ?? new SpyLoggerObserver(), clock ?? (() => Now));

    private sealed class FakeTable : IStrategyCacheDataTable
    {
        public StrategySnapshot? Snapshot { get; set; }
        public StrategyRefreshLease? ExistingLease { get; set; }
        public int Acquisitions { get; private set; }
        public int Releases { get; private set; }
        public bool PublishResult { get; set; } = true;
        public bool PublishFailure { get; set; }
        public bool ReadFailure { get; set; }
        public Task<StrategySnapshot?> ReadSnapshotAsync(string league, string season, CancellationToken cancellationToken = default) =>
            ReadFailure ? throw new Amazon.DynamoDBv2.AmazonDynamoDBException("unavailable") : Task.FromResult(Snapshot);
        public Task<StrategyRefreshLease> AcquireRefreshLeaseAsync(string league, string season, Guid owner, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            Acquisitions++;
            return Task.FromResult(ExistingLease ?? new StrategyRefreshLease(owner, now.AddSeconds(60)));
        }
        public Task<bool> PublishSnapshotAsync(string league, string season, Guid owner, StrategySnapshot snapshot, CancellationToken cancellationToken = default)
        {
            if (PublishFailure)
                throw new Amazon.DynamoDBv2.AmazonDynamoDBException("unavailable");
            if (PublishResult)
                Snapshot = snapshot;
            return Task.FromResult(PublishResult);
        }
        public Task<bool> ReleaseRefreshLeaseAsync(string league, string season, Guid owner, CancellationToken cancellationToken = default)
        {
            Releases++;
            return Task.FromResult(true);
        }
    }
}
