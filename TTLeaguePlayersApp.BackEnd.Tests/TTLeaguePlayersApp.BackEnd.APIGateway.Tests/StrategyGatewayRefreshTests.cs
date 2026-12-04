using System.Net;
using System.Text.Json;
using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.TestUtilities;
using CurlImpersonate.Enums;
using CurlImpersonate.Http;
using FluentAssertions;
using TTLeaguePlayersApp.BackEnd.Configuration.DataStore;
using TTLeaguePlayersApp.BackEnd.Strategy.DataStore;
using TTLeaguePlayersApp.BackEnd.Strategy.Lambdas;
using TTLeaguePlayersApp.BackEnd.Strategy;
using TTLeaguePlayersApp.BackEnd.Strategy.TT365.Tests;
using TTLeaguePlayersApp.BackEnd.Tests;
using Xunit;
using ScraperProxyClient = TTLeaguePlayersApp.BackEnd.Strategy.ScraperProxy.ScraperProxy;

namespace TTLeaguePlayersApp.BackEnd.APIGateway.Tests;

public sealed class StrategyGatewayRefreshTests
{
    private static ActiveSeasonStrategyConfig Season => Clttl2026TestConfig.Load();
    private static readonly string[] Paths = ["/strategy/team-comparisons", "/strategy/table-projections"];

    [Theory]
    [InlineData("/strategy/team-comparisons", "GET TEAM COMPARISONS COMPLETED")]
    [InlineData("/strategy/table-projections", "GET TABLE PROJECTIONS COMPLETED")]
    public async Task RoutesPassAuthorizerClaimsToHandlerLogs(string path, string completion)
    {
        var observer = new SpyLoggerObserver();
        var processor = CalculatedSeason();
        var gateway = Handler(observer, new MemoryTable(), _ => processor);
        var request = Request(path);
        request.RequestContext = new APIGatewayProxyRequest.ProxyRequestContext
        {
            Authorizer = new APIGatewayCustomAuthorizerContext { Claims = new Dictionary<string, string> { ["sub"] = "claim-user" } }
        };

        var response = await gateway.Dispatch(request, new TestLambdaContext());

        response.StatusCode.Should().Be(200);
        var handlerClaims = observer.RuntimeRegularEvents.Zip(observer.RuntimeRegularClaims)
            .Where(entry => entry.First.EventName == completion)
            .Select(entry => entry.Second).OfType<Dictionary<string, string>>();
        handlerClaims.Should().ContainSingle().Which.Should().Contain("sub", "claim-user");
    }

    [Fact]
    public async Task ColdComparisonCalculatesPublishesAndReturnsOnlySelectedTeamsWithPlayerStatistics()
    {
        var processor = CalculatedSeason();
        var table = new MemoryTable();
        var gateway = Handler(new SpyLoggerObserver(), table, _ => processor);

        var response = await gateway.Dispatch(Request(Paths[0]), new TestLambdaContext());

        response.StatusCode.Should().Be(200);
        response.Headers["Content-Type"].Should().Be("application/json; charset=utf-8");
        response.Headers.Should().NotContainKey("Retry-After");
        processor.Calls.Should().Equal("divisions", "rankings", "tables", "fixtures");
        table.Snapshot.Should().NotBeNull();
        using var body = JsonDocument.Parse(response.Body);
        var divisions = body.RootElement.GetProperty("divisions");
        divisions.EnumerateObject().Select(p => p.Name).Should().Equal("Division 4");
        var teams = divisions.GetProperty("Division 4").GetProperty("teams");
        teams.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("Home", "Away");
        var home = teams.GetProperty("Home");
        home.GetProperty("points").GetInt32().Should().Be(10);
        home.GetProperty("averagePlayersRecentStrength").GetDecimal().Should().Be(50m);
        home.GetProperty("averagePlayersRecentStrengthCoefficientOfVariation").GetDecimal().Should().Be(1m);
        home.TryGetProperty("averageNormalisedPlayersRanking", out _).Should().BeFalse();
        home.TryGetProperty("averageNormalisedPlayersRankingCoefficientOfVariation", out _).Should().BeFalse();
        home.GetProperty("players").GetProperty("One").GetProperty("currentRanking").GetInt32().Should().Be(100);
        home.GetProperty("players").GetProperty("One").GetProperty("normalisedRanking").GetDecimal().Should().Be(0m);
        home.GetProperty("players").GetProperty("Two").GetProperty("currentRanking").GetInt32().Should().Be(200);
    }

    [Theory]
    [InlineData("/strategy/team-comparisons")]
    [InlineData("/strategy/table-projections")]
    public async Task ColdRoutesCalculateSeasonOnceAndPublishSharedSnapshot(string path)
    {
        var processor = CalculatedSeason();
        var table = new MemoryTable();
        var gateway = Handler(new SpyLoggerObserver(), table, _ => processor);

        var response = await gateway.Dispatch(Request(path), new TestLambdaContext());

        response.StatusCode.Should().Be(200);
        processor.Calls.Should().Equal("divisions", "rankings", "tables", "fixtures");
        table.Snapshot.Should().NotBeNull();
        if (path == Paths[1])
        {
            using var json = JsonDocument.Parse(response.Body);
            var teams = json.RootElement.GetProperty("divisions").GetProperty("Division 4").GetProperty("teams");
            teams.EnumerateObject().Select(team => team.Name).Should().BeEquivalentTo("Home", "Away", "Other");
            teams.GetProperty("Home").GetProperty("players").ValueKind.Should().Be(JsonValueKind.Null);
        }
    }

    [Theory]
    [InlineData("/strategy/team-comparisons", false)]
    [InlineData("/strategy/team-comparisons", true)]
    [InlineData("/strategy/table-projections", false)]
    [InlineData("/strategy/table-projections", true)]
    public async Task MalformedSourceReturnsPendingOrStaleAndLogsSourceAndStage(string path, bool stale)
    {
        var proxy = Proxy(ScraperProxyImpersonatorResponse.FromContent("<html><body>challenge</body></html>"));
        var table = TableWithOptionalStaleSnapshot(stale);
        var context = new TestLambdaContext { AwsRequestId = "strategy-malformed" };
        var gateway = Handler(new LoggerObserver(), table, season => StrategyProcessorFactory.Create(season, proxy));

        var response = await gateway.Dispatch(Request(path), context);

        AssertRefreshFailure(response, stale);
        var error = ErrorLog(context);
        error.GetProperty("exception").GetProperty("name").GetString().Should().Be(nameof(StrategySourceCheckException));
        var parameters = error.GetProperty("parameters");
        parameters.GetProperty("Source").GetString().Should().Be("Divisions Teams List");
        parameters.GetProperty("Stage").GetString().Should().Be("parse");
        parameters.GetProperty("Outcome").GetString().Should().Be(stale ? "STALE_CACHE_FALLBACK" : "RETRY_LATER");
        table.Releases.Should().Be(1);
    }

    [Theory]
    [InlineData("/strategy/team-comparisons", 403)]
    [InlineData("/strategy/team-comparisons", 504)]
    [InlineData("/strategy/table-projections", 403)]
    [InlineData("/strategy/table-projections", 504)]
    public async Task UpstreamHttpFailureReturnsPendingAndKeepsStatusInLog(string path, int upstreamStatus)
    {
        var cause = new HttpRequestException("upstream failed", null, (HttpStatusCode)upstreamStatus);
        var proxy = Proxy(ScraperProxyImpersonatorResponse.FromException(cause));
        var context = new TestLambdaContext { AwsRequestId = "strategy-upstream" };
        var gateway = Handler(new LoggerObserver(), new MemoryTable(), season => StrategyProcessorFactory.Create(season, proxy));

        var response = await gateway.Dispatch(Request(path), context);

        AssertRefreshFailure(response, false);
        var error = ErrorLog(context);
        error.GetProperty("exception").GetProperty("name").GetString().Should().Be(nameof(HttpRequestException));
        error.GetProperty("parameters").GetProperty("UpstreamStatus").GetString().Should().Be(upstreamStatus.ToString());
        error.GetProperty("parameters").GetProperty("Stage").GetString().Should().Be("fetch");
    }

    [Theory]
    [InlineData("/strategy/team-comparisons")]
    [InlineData("/strategy/table-projections")]
    public async Task ConfirmedTimeoutReturnsPendingAndKeepsCurlCodeInLog(string path)
    {
        var cause = new HttpRequestException("fetch timed out", new CurlException(CurlCode.OperationTimedOut));
        var proxy = Proxy(ScraperProxyImpersonatorResponse.FromException(cause));
        var context = new TestLambdaContext { AwsRequestId = "strategy-timeout" };
        var gateway = Handler(new LoggerObserver(), new MemoryTable(), season => StrategyProcessorFactory.Create(season, proxy));

        var response = await gateway.Dispatch(Request(path), context);

        AssertRefreshFailure(response, false);
        var parameters = ErrorLog(context).GetProperty("parameters");
        parameters.GetProperty("Stage").GetString().Should().Be("fetch");
        parameters.GetProperty("CurlCode").GetString().Should().Be(nameof(CurlCode.OperationTimedOut));
    }

    [Theory]
    [InlineData("/strategy/team-comparisons")]
    [InlineData("/strategy/table-projections")]
    public async Task InvalidCharsetReturnsPendingAndLogsOriginalDecodingFailure(string path)
    {
        using var proxy = new ScraperProxyClient(new InvalidCharsetHandler(), disposeHandler: true, _ => Task.CompletedTask, () => DateTimeOffset.UtcNow);
        var context = new TestLambdaContext { AwsRequestId = "strategy-charset" };
        var gateway = Handler(new LoggerObserver(), new MemoryTable(), season => StrategyProcessorFactory.Create(season, proxy));

        var response = await gateway.Dispatch(Request(path), context);

        AssertRefreshFailure(response, false);
        var error = ErrorLog(context);
        error.GetProperty("exception").GetProperty("name").GetString().Should().Be(nameof(InvalidOperationException));
        error.GetProperty("exception").GetProperty("message").GetString().Should().StartWith("The character set provided in ContentType is invalid.");
        error.GetProperty("parameters").GetProperty("Source").GetString().Should().Be("Divisions Teams List");
        error.GetProperty("parameters").GetProperty("Stage").GetString().Should().Be("fetch");
    }

    [Theory]
    [InlineData("/strategy/team-comparisons", "invalid")]
    [InlineData("/strategy/team-comparisons", "cancelled")]
    [InlineData("/strategy/team-comparisons", "missing")]
    [InlineData("/strategy/table-projections", "invalid")]
    [InlineData("/strategy/table-projections", "cancelled")]
    [InlineData("/strategy/table-projections", "missing")]
    public async Task UnexpectedProcessorFailureReturnsSafe500(string path, string kind)
    {
        Exception failure = kind switch
        {
            "cancelled" => new TaskCanceledException("private detail"),
            "missing" => new KeyNotFoundException("private detail"),
            _ => new InvalidOperationException("private detail")
        };
        var processor = new StrategyProcessorFake { FixtureFailure = failure };
        var table = new MemoryTable();
        var context = new TestLambdaContext { AwsRequestId = "strategy-unexpected" };
        var gateway = Handler(new LoggerObserver(), table, _ => processor);

        var response = await gateway.Dispatch(Request(path), context);

        response.StatusCode.Should().Be(500);
        response.Body.Should().Contain("strategy_internal_error").And.NotContain("private detail");
        table.Releases.Should().Be(1);
        var logs = LogEntries(context);
        logs.Should().Contain(entry => entry.GetProperty("log_level").GetString() == "CRITICAL" &&
            entry.GetProperty("exception").GetProperty("name").GetString() == failure.GetType().Name);
    }

    [Theory]
    [InlineData("/strategy/team-comparisons")]
    [InlineData("/strategy/table-projections")]
    public async Task MissingSourceConfigurationReturnsSafe500WithoutFetching(string path)
    {
        var config = Season with { StrategySources = new Dictionary<string, Uri>() };
        var proxy = new ScraperProxyImpersonator(new Dictionary<Uri, IReadOnlyList<ScraperProxyImpersonatorResponse>>());
        var context = new TestLambdaContext { AwsRequestId = "strategy-config" };
        var gateway = Handler(new LoggerObserver(), new MemoryTable(), season => StrategyProcessorFactory.Create(season, proxy), config);

        var response = await gateway.Dispatch(Request(path), context);

        response.StatusCode.Should().Be(500);
        response.Body.Should().Contain("strategy_internal_error").And.NotContain("Ranking");
        proxy.RequestedUrls.Should().BeEmpty();
        LogEntries(context).Should().Contain(entry => entry.GetProperty("log_level").GetString() == "CRITICAL");
    }

    private static StrategyProcessorFake CalculatedSeason()
    {
        var processor = new StrategyProcessorFake { Rankings = new Dictionary<string, Player> { ["One"] = new("One", 100), ["Two"] = new("Two", 200) } };
        var division = new Division("Division 4");
        var table = new DivisionTable(division.Name);
        foreach (var name in new[] { "Home", "Away", "Other" })
        {
            division.Teams.Add(name, new Team(name));
            table.TeamsStanding.Add(name, new TeamStanding(0, 0, 0, 0));
        }
        division.Teams["Home"].Players.Add("One", new Player("One", null));
        division.Teams["Home"].Players.Add("Two", new Player("Two", null));
        table.TeamsStanding["Home"] = new TeamStanding(4, 6, 2, 10);
        processor.Divisions.Add(division.Name, division);
        processor.Tables.Add(table.Name, table);
        var other = new Division("Division 5");
        other.Teams.Add("Unrelated", new Team("Unrelated"));
        var otherTable = new DivisionTable(other.Name);
        otherTable.TeamsStanding.Add("Unrelated", new TeamStanding(0, 0, 0, 0));
        processor.Divisions.Add(other.Name, other);
        processor.Tables.Add(otherTable.Name, otherTable);
        return processor;
    }

    private static ApiGatewayProxyHandler Handler(ILoggerObserver observer, MemoryTable table,
        Func<ActiveSeasonStrategyConfig, IStrategyProcessor> processor, ActiveSeasonStrategyConfig? config = null)
    {
        var cache = new GetStrategyDataWithCache(table, [config ?? Season], processor, observer);
        return new ApiGatewayProxyHandler(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, "*",
            new GetTeamComparisonsLambda(cache, observer), new GetTableProjectionsLambda(cache, observer), observer);
    }

    private static APIGatewayProxyRequest Request(string path) => new()
    {
        HttpMethod = "GET", Path = path, Headers = new Dictionary<string, string>(),
        QueryStringParameters = new Dictionary<string, string> { ["league"] = "CLTTL", ["season"] = "2026-2027", ["team_division"] = "Division 4", ["team_name"] = "Home", ["opponent_team_name"] = "Away" }
    };

    private static ScraperProxyImpersonator Proxy(ScraperProxyImpersonatorResponse response) =>
        new(new Dictionary<Uri, IReadOnlyList<ScraperProxyImpersonatorResponse>> { [Season.StrategySources["Divisions Teams List"]] = [response] });

    private static MemoryTable TableWithOptionalStaleSnapshot(bool stale) => new()
    {
        Snapshot = stale ? new StrategySnapshot("""{"Division 4":{"name":"Division 4","strengthGroupsCount":1,"teams":{"Home":{"players":{},"recentStrengthGroup":1,"finalPointsForecast":1},"Away":{"players":{},"recentStrengthGroup":1,"finalPointsForecast":1}}}}""", DateTimeOffset.UtcNow.AddHours(-25)) : null
    };

    private static void AssertRefreshFailure(APIGatewayProxyResponse response, bool stale)
    {
        response.StatusCode.Should().Be(stale ? 200 : 202);
        if (stale) response.Headers.Should().NotContainKey("Retry-After");
        else { response.Headers["Retry-After"].Should().Be("30"); response.Body.Should().Contain("strategy_refresh_retry_later"); }
    }

    private static JsonElement[] LogEntries(TestLambdaContext context) => ((TestLambdaLogger)context.Logger).Buffer.ToString()
        .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();

    private static JsonElement ErrorLog(TestLambdaContext context) => LogEntries(context)
        .Single(entry => entry.GetProperty("log_level").GetString() == "ERROR" && entry.GetProperty("event_category").GetString() == "RUNTIME_ERROR");

    private sealed class InvalidCharsetHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new StringContent("<html></html>");
            content.Headers.ContentType!.CharSet = "invalid-source-charset";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class MemoryTable : IStrategyCacheDataTable
    {
        public StrategySnapshot? Snapshot { get; set; }
        public int Releases { get; private set; }
        public Task<StrategySnapshot?> ReadSnapshotAsync(string league, string season, CancellationToken cancellationToken = default) => Task.FromResult(Snapshot);
        public Task<StrategyRefreshLease> AcquireRefreshLeaseAsync(string league, string season, Guid owner, DateTimeOffset now, CancellationToken cancellationToken = default) => Task.FromResult(new StrategyRefreshLease(owner, now.AddSeconds(60)));
        public Task<bool> PublishSnapshotAsync(string league, string season, Guid owner, StrategySnapshot snapshot, CancellationToken cancellationToken = default) { Snapshot = snapshot; return Task.FromResult(true); }
        public Task<bool> ReleaseRefreshLeaseAsync(string league, string season, Guid owner, CancellationToken cancellationToken = default) { Releases++; return Task.FromResult(true); }
    }
}
