using System.Net;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.TestUtilities;
using TTLeaguePlayersApp.BackEnd.MatchPlanning;
using TTLeaguePlayersApp.BackEnd.MatchPlanning.DataStore;
using Xunit;

namespace TTLeaguePlayersApp.BackEnd.APIGateway.Tests;

public class MatchPlanningGatewayTests
{
    private const string BasePath = "/match-planning/CLTTL/2026/Division%201/Home%20%2B%20%252F/fixtures";
    private const string FixturePath = BasePath + "/Home%20%2B%20%252F/Away%20%25%20Caf%C3%A9/20261007";
    private const long Kickoff = 1791403200;
    private static readonly LeagueSeasonDivisionTeam Team = new("CLTTL", "2026", "Division 1", "Home + %2F");
    private static readonly UniqueFixture Fixture = new("Home + %2F", "Away % Café", new DateOnly(2026, 10, 7));

    private readonly TestLambdaContext _context = new() { AwsRequestId = "match-planning-request" };
    private readonly GatewayTable _table = new();

    [Fact]
    public async Task ListAndConflictReturnTheSameFixtureJson()
    {
        var plan = new MatchPlan(Fixture, Kickoff, true, new Dictionary<string, bool> { ["Morgan"] = false },
            ["Alex", "Morgan"], 4);
        _table.Existing = plan;
        var gateway = Gateway();

        var read = await gateway.Dispatch(Request("GET", BasePath), _context);
        Assert.Equal((int)HttpStatusCode.OK, read.StatusCode);
        Assert.Equal(Team, _table.ReadTeam);
        using var readJson = JsonDocument.Parse(read.Body);
        var fixture = Assert.Single(readJson.RootElement.GetProperty("fixtures").EnumerateArray());
        Assert.Equal("Home + %2F", fixture.GetProperty("home_team").GetString());
        Assert.Equal("Away % Café", fixture.GetProperty("away_team").GetString());
        Assert.Equal("20261007", fixture.GetProperty("fixture_date").GetString());
        Assert.Equal(Kickoff, fixture.GetProperty("stored_match_date_time").GetInt64());
        Assert.True(fixture.GetProperty("availability_requested").GetBoolean());
        Assert.False(fixture.GetProperty("players_availability").GetProperty("Morgan").GetBoolean());
        Assert.Equal("Alex", fixture.GetProperty("match_lineup")[0].GetString());

        var request = Request("DELETE", FixturePath);
        request.Resource = "/match-planning/{league}/{season}/{division}/{team_name}/fixtures/{home_team}/{away_team}/{fixture_date}";
        request.PathParameters = new Dictionary<string, string>
        {
            ["league"] = "CLTTL", ["season"] = "2026", ["division"] = "Division%201", ["team_name"] = "Home%20%2B%20%252F",
            ["home_team"] = "Home%20%2B%20%252F", ["away_team"] = "Away%20%25%20Caf%C3%A9", ["fixture_date"] = "20261007"
        };
        request.QueryStringParameters = new Dictionary<string, string>
        {
            ["old_match_date_time"] = (Kickoff - 1).ToString(), ["expected_version"] = "3"
        };
        var delete = await gateway.Dispatch(request, _context);

        Assert.Equal((int)HttpStatusCode.Conflict, delete.StatusCode);
        Assert.Equal(Team, _table.LastWriteTeam);
        Assert.Equal(Fixture, _table.Expected!.Fixture);
        Assert.Equal(Kickoff - 1, _table.Expected.MatchDateTime);
        Assert.Equal(3L, _table.Expected.RetrievedVersion);
        using var conflict = JsonDocument.Parse(delete.Body);
        Assert.Equal("optimistic_lock_conflict", conflict.RootElement.GetProperty("code").GetString());
        Assert.Equal(fixture.GetRawText(), conflict.RootElement.GetProperty("current_fixture").GetRawText());
        var entry = Assert.Single(Logs(), e => IsLog(e, "RUNTIME_REGULAR", "DELETE MATCH PLAN COMPLETED", "ApiGatewayProxyHandler"));
        Assert.Equal("Conflict", entry.GetProperty("parameters").GetProperty("ResponseStatusCode").GetString());
        var business = Assert.Single(Logs(), e => IsLog(e, "BUSINESS_EVENT", "DELETE MATCH PLAN"));
        var queryString = business.GetProperty("parameters").GetProperty("QueryString").GetString();
        using var query = JsonDocument.Parse(queryString!);
        Assert.Equal("3", query.RootElement.GetProperty("expected_version").GetString());
    }

    [Fact]
    public async Task MixedRequestBatchHasOrderedConflictSaveAndNoOpResultsAndCorrelatedLogs()
    {
        _table.Existing = new MatchPlan(Fixture, Kickoff, false, new Dictionary<string, bool>(), null, 4);
        var request = Request("POST", BasePath + "/requests", """
            {"fixtures":[
              {"home_team":"Home + %2F","away_team":"Away % Café","fixture_date":"20261007","match_date_time":1791403200,"expected_version":2,"requested":true},
              {"home_team":"Home + %2F","away_team":"Away % Café","fixture_date":"20261008","match_date_time":1791403200,"expected_version":null,"requested":true},
              {"home_team":"Home + %2F","away_team":"Away % Café","fixture_date":"20261009","match_date_time":1791403200,"expected_version":null,"requested":false}
            ]}
            """);
        var response = await Gateway().Dispatch(request, _context);

        Assert.Equal((int)HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(response.Body);
        var results = json.RootElement.GetProperty("results");
        Assert.Equal(3, results.GetArrayLength());
        Assert.Equal("optimistic_lock_conflict", results[0].GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.Null, results[0].GetProperty("current_fixture").GetProperty("match_lineup").ValueKind);
        Assert.Equal("20261008", results[1].GetProperty("fixture_date").GetString());
        Assert.Equal(1, results[1].GetProperty("version").GetInt64());
        Assert.Equal("no_op", results[2].GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.Null, results[2].GetProperty("version").ValueKind);
        Assert.Equal(JsonValueKind.Null, results[2].GetProperty("stored_match_date_time").ValueKind);
        Assert.Equal(2, _table.WriteAttempts);

        var logs = Logs();
        var business = Assert.Single(logs, e => IsLog(e, "BUSINESS_EVENT", "SET AVAILABILITY REQUESTS"));
        Assert.Equal(request.Path, business.GetProperty("parameters").GetProperty("RequestPath").GetString());
        Assert.Equal(request.Body, business.GetProperty("parameters").GetProperty("RequestBody").GetString());
        var completions = logs.Where(e => IsLog(e, "RUNTIME_REGULAR", "SET AVAILABILITY REQUESTS COMPLETED")).ToArray();
        Assert.Equal(2, completions.Length);
        Assert.Equal("SetAvailabilityRequestsLambda", completions[0].GetProperty("source").GetProperty("Class").GetString());
        Assert.Equal("HandleAsync", completions[0].GetProperty("source").GetProperty("Method").GetString());
        Assert.Equal("1", completions[0].GetProperty("parameters").GetProperty("conflictCount").GetString());
        Assert.Equal("ApiGatewayProxyHandler", completions[1].GetProperty("source").GetProperty("Class").GetString());
        Assert.Equal("OK", completions[1].GetProperty("parameters").GetProperty("ResponseStatusCode").GetString());
        Assert.All(completions, e => Assert.Equal(_context.AwsRequestId, e.GetProperty("requestId").GetString()));
        var dispatch = Assert.Single(logs, e => IsLog(e, "RUNTIME_REGULAR", "API DISPATCH COMPLETED"));
        Assert.Equal("POST", dispatch.GetProperty("parameters").GetProperty("RequestHttpMethod").GetString());
    }

    [Theory]
    [InlineData("""{"fixtures":[{"home_team":"H","away_team":"A","fixture_date":"20260230","match_date_time":0,"expected_version":null,"requested":true}]}""")]
    [InlineData("""{"fixtures":[{"home_team":"H","away_team":"A","fixture_date":"20261007","match_date_time":0,"expected_version":null}]}""")]
    [InlineData("""{"fixtures":[{"home_team":"H","away_team":"A","fixture_date":"20261007","match_date_time":0,"requested":false}]}""")]
    [InlineData("""{"fixtures":[{"home_team":"H","away_team":"A","fixture_date":"20261007","match_date_time":9223372036854775808,"expected_version":null,"requested":true}]}""")]
    [InlineData("{")]
    public async Task MalformedBatchIsRejectedBeforeWritesAndLoggedAsHttpWarning(string body)
    {
        var response = await Gateway().Dispatch(Request("POST", BasePath + "/requests", body), _context);

        Assert.Equal((int)HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, _table.WriteAttempts);
        var warning = Assert.Single(Logs(), e => IsLog(e, "RUNTIME_IRREGULAR", "SET AVAILABILITY REQUESTS COMPLETED"));
        Assert.Equal("WARN", warning.GetProperty("log_level").GetString());
        Assert.Equal("BadRequest", warning.GetProperty("parameters").GetProperty("ResponseStatusCode").GetString());
    }

    [Theory]
    [InlineData("text/plain")]
    [InlineData("application/jsonp")]
    [InlineData("text/plain; note=\"application/json\"")]
    public async Task UnsupportedContentTypeRejectsWritesAndDoesNotLogCredentialHeaders(string contentType)
    {
        var request = Request("POST", BasePath + "/requests", """
            {"fixtures":[{"home_team":"H","away_team":"A","fixture_date":"20261007","match_date_time":0,"expected_version":null,"requested":true}]}
            """);
        request.Headers = new Dictionary<string, string>
        {
            ["Content-Type"] = contentType, ["Authorization"] = "Bearer header-canary", ["Cookie"] = "cookie-canary"
        };

        var response = await Gateway().Dispatch(request, _context);

        Assert.Equal((int)HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Equal(0, _table.WriteAttempts);
        var warning = Assert.Single(Logs(), e => IsLog(e, "RUNTIME_IRREGULAR", "SET AVAILABILITY REQUESTS COMPLETED"));
        Assert.Equal("UnsupportedMediaType", warning.GetProperty("parameters").GetProperty("ResponseStatusCode").GetString());
        Assert.DoesNotContain("header-canary", warning.GetRawText());
        Assert.DoesNotContain("cookie-canary", warning.GetRawText());
    }

    [Fact]
    public async Task InvalidCommandReturnsAggregatedErrorsAndHandledCompletion()
    {
        const string body = """
            {"fixtures":[{"home_team":"","away_team":"","fixture_date":"20261007","match_date_time":0,"expected_version":0,"requested":false}]}
            """;
        var response = await Gateway().Dispatch(Request("POST", BasePath + "/requests", body), _context);

        Assert.Equal((int)HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, _table.WriteAttempts);
        using var error = JsonDocument.Parse(response.Body);
        Assert.Equal(3, error.RootElement.GetProperty("errors").GetArrayLength());
        var completion = Assert.Single(Logs(), e => IsLog(e, "RUNTIME_REGULAR", "SET AVAILABILITY REQUESTS COMPLETED", "ApiGatewayProxyHandler"));
        Assert.Equal("Validation failed", completion.GetProperty("parameters").GetProperty("Message").GetString());
    }

    [Theory]
    [InlineData(false, "RUNTIME_CRITICAL_ERROR")]
    [InlineData(true, "RUNTIME_ERROR")]
    public async Task StoreFailuresReachDispatchAndCorrelateTheTwoErrorLogs(bool timeout, string category)
    {
        _table.Failure = timeout ? new TimeoutException("Store timeout") : new AmazonDynamoDBException("Store unavailable");
        var response = await Gateway().Dispatch(Request("GET", BasePath), _context);

        Assert.Equal((int)HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var errors = Logs().Where(e => e.TryGetProperty("exception", out _)).ToArray();
        var lambda = Assert.Single(errors, e => e.GetProperty("parameters").TryGetProperty("Operation", out _));
        Assert.Equal("RUNTIME_ERROR", lambda.GetProperty("event_category").GetString());
        var gateway = Assert.Single(errors, e => e.GetProperty("parameters").TryGetProperty("RequestPath", out _));
        Assert.Equal(category, gateway.GetProperty("event_category").GetString());
        Assert.Equal("ServiceUnavailable", gateway.GetProperty("parameters").GetProperty("ResponseStatusCode").GetString());
        Assert.Equal(lambda.GetProperty("requestId").GetString(), gateway.GetProperty("requestId").GetString());
        Assert.DoesNotContain(Logs(), e => IsLog(e, "RUNTIME_REGULAR", "API DISPATCH COMPLETED"));
    }

    [Fact]
    public async Task OptionsReportsPatchAndOnlyLogsDispatchCompletion()
    {
        var response = await Gateway().Dispatch(Request("OPTIONS", FixturePath + "/match-date-time"), _context);

        Assert.Equal((int)HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("OPTIONS,PATCH", response.Headers["Access-Control-Allow-Methods"]);
        Assert.True(IsLog(Assert.Single(Logs()), "RUNTIME_REGULAR", "API DISPATCH COMPLETED"));
    }

    private ApiGatewayProxyHandler Gateway() =>
        new(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, "*",
            null!, null!, new LoggerObserver(), matchPlanningDataTable: _table);

    private static APIGatewayProxyRequest Request(string method, string path, string? body = null) => new()
    {
        HttpMethod = method, Path = path, Body = body,
        RequestContext = new APIGatewayProxyRequest.ProxyRequestContext
        {
            Authorizer = new()
            {
                Claims = new Dictionary<string, string>
                {
                    ["custom:active_seasons"] = """[{"league":"CLTTL","season":"2026","team_division":"Division 1","team_name":"Home + %2F","person_name":"Morgan","role":"CAPTAIN"}]"""
                }
            }
        }
    };

    private JsonElement[] Logs() => ((TestLambdaLogger)_context.Logger).Buffer.ToString()
        .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();

    private static bool IsLog(JsonElement log, string category, string name, string? source = null) =>
        log.GetProperty("event_category").GetString() == category &&
        log.TryGetProperty("event_name", out var eventName) && eventName.GetString() == name &&
        (source is null || log.GetProperty("source").GetProperty("Class").GetString() == source);

    private sealed class GatewayTable : IMatchPlanningDataTable
    {
        public MatchPlan? Existing { get; set; }
        public MatchPlan? Expected { get; private set; }
        public LeagueSeasonDivisionTeam? ReadTeam { get; private set; }
        public LeagueSeasonDivisionTeam? LastWriteTeam { get; private set; }
        public Exception? Failure { get; set; }
        public int WriteAttempts { get; private set; }

        public Task<IReadOnlyList<MatchPlan>> ListAsync(LeagueSeasonDivisionTeam team)
        {
            ReadTeam = team;
            if (Failure is not null)
                return Task.FromException<IReadOnlyList<MatchPlan>>(Failure);

            return Task.FromResult<IReadOnlyList<MatchPlan>>(Existing is { } plan ? [plan] : []);
        }

        public Task<(bool Success, MatchPlan? CurrentFixture)> PutAsync(LeagueSeasonDivisionTeam team, MatchPlan plan)
        {
            WriteAttempts++;
            return Task.FromResult<(bool, MatchPlan?)>((true, null));
        }

        public Task<(bool Success, MatchPlan? CurrentFixture)> DeleteAsync(LeagueSeasonDivisionTeam team, MatchPlan plan)
        {
            LastWriteTeam = team;
            Expected = plan;
            return Task.FromResult((false, Existing));
        }

        public Task<(long? SavedVersion, MatchPlan? CurrentFixture)> UpdateRequestAsync(
            LeagueSeasonDivisionTeam team, UniqueFixture fixture, bool requested, (long MatchDateTime, long Version) expected)
        {
            WriteAttempts++;
            return Task.FromResult<(long?, MatchPlan?)>((null, Existing));
        }

        public Task<(long? SavedVersion, MatchPlan? CurrentFixture)> UpdateReplyAsync(
            LeagueSeasonDivisionTeam team, UniqueFixture fixture, string playerName, bool available, (long MatchDateTime, long Version) expected)
            => throw new InvalidOperationException("Unexpected reply update.");

        public Task<(long? SavedVersion, MatchPlan? CurrentFixture)> UpdateLineupAsync(
            LeagueSeasonDivisionTeam team, UniqueFixture fixture, IReadOnlyList<string> playerNames, (long MatchDateTime, long Version) expected)
            => throw new InvalidOperationException("Unexpected lineup update.");

        public Task<(bool Success, MatchPlan? CurrentFixture)> UpdateKickoffAsync(
            LeagueSeasonDivisionTeam team, MatchPlan plan, long newMatchDateTime)
            => throw new InvalidOperationException("Unexpected kickoff update.");
    }
}
