using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Amazon;
using Amazon.CognitoIdentityProvider;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using FluentAssertions;
using Xunit;

namespace TTLeaguePlayersApp.BackEnd.APIGateway.AcceptanceTests;

[Trait("Environment", "Staging")]
public sealed class StrategyAcceptanceTests : IAsyncLifetime
{
    private const string TestUserEmail = "test_already_registered@user.test";
    private const string TestUserPassword = "aA1!56789012";
    private static readonly string[] StrategyItemTypes = ["SNAPSHOT", "REFRESH_LEASE"];

    private readonly HttpClient _httpClient;
    private readonly IAmazonCognitoIdentityProvider _cognitoClient;
    private readonly string _userPoolId;
    private readonly string _clientId;
    private bool _strategyRequestInvoked;

    public StrategyAcceptanceTests()
    {
        var config = new Configuration.DataStore.Loader().GetEnvironmentVariables();
        _userPoolId = config.Cognito.UserPoolId;
        _clientId = config.Cognito.ClientId;
        _cognitoClient = new AmazonCognitoIdentityProviderClient();
        _httpClient = new HttpClient { BaseAddress = config.ApiGateWay.ApiBaseUrl, Timeout = TimeSpan.FromSeconds(35) };
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        try
        {
            if (_strategyRequestInvoked)
            {
                var (client, tableName) = OpenStrategyTable();
                using (client)
                {
                    foreach (var itemType in StrategyItemTypes)
                        await client.DeleteItemAsync(new DeleteItemRequest { TableName = tableName, Key = StrategyKey(itemType) });
                }
            }
        }
        finally
        {
            _httpClient.Dispose();
            _cognitoClient.Dispose();
        }
    }

    private static async Task AssertStrategyCacheIsEmptyAsync()
    {
        var (client, tableName) = OpenStrategyTable();
        using (client)
        {
            foreach (var itemType in StrategyItemTypes)
            {
                var result = await client.GetItemAsync(new GetItemRequest
                {
                    TableName = tableName,
                    Key = StrategyKey(itemType),
                    ConsistentRead = true
                });
                Assert.True(result.Item is null or { Count: 0 },
                    $"Expected no Strategy {itemType} for CLTTL/2026-2027 in {tableName} before the acceptance test.");
            }
        }
    }

    private static (AmazonDynamoDBClient Client, string TableName) OpenStrategyTable()
    {
        var config = new Configuration.DataStore.Loader().GetEnvironmentVariables().DynamoDB;
        AmazonDynamoDBClient client;
        if (config.ServiceLocalUrl is { } serviceLocalUrl)
        {
            var localUrl = new UriBuilder(serviceLocalUrl) { Host = "127.0.0.1" }.Uri;
            client = new AmazonDynamoDBClient(new BasicAWSCredentials("local", "local"),
                new AmazonDynamoDBConfig { ServiceURL = localUrl.ToString() });
        }
        else
        {
            client = new AmazonDynamoDBClient(RegionEndpoint.GetBySystemName(config.AWSRegion));
        }
        return (client, $"ttleague-strategy-{config.TablesNameSuffix}");
    }

    private static Dictionary<string, AttributeValue> StrategyKey(string itemType) => new()
    {
        ["PK"] = new AttributeValue { S = "LEAGUE#CLTTL#SEASON#2026-2027" },
        ["SK"] = new AttributeValue { S = itemType }
    };

    [Fact]
    [Trait("Cognito", "Live")]
    public async Task GET_Should_Be_Protected()
    {
        if (RunningAgainst.ALocalEnvironmentIsTrue()) return;

        _httpClient.DefaultRequestHeaders.Authorization = null;

        var response = await _httpClient.GetAsync(ComparisonPath());

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        response = await _httpClient.GetAsync(ProjectionPath());

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task OPTONS_Should_Return_200_For_CORS_Preflight()
    {

        var request = new HttpRequestMessage(HttpMethod.Options, "/strategy/team-comparisons");
        request.Headers.Add("Origin", "http://localhost:3000");
        request.Headers.Add("Access-Control-Request-Method", "GET");
        var response = await _httpClient.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.Should().ContainKey("Access-Control-Allow-Origin");
        response.Headers.Should().ContainKey("Access-Control-Allow-Headers");
        response.Headers.Should().ContainKey("Access-Control-Allow-Methods");


        request = new HttpRequestMessage(HttpMethod.Options, "/strategy/table-projections");
        request.Headers.Add("Origin", "http://localhost:3000");
        request.Headers.Add("Access-Control-Request-Method", "GET");
        response = await _httpClient.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.Should().ContainKey("Access-Control-Allow-Origin");
        response.Headers.Should().ContainKey("Access-Control-Allow-Headers");
        response.Headers.Should().ContainKey("Access-Control-Allow-Methods");        
    }

    [Fact]
    [Trait("Cognito", "Live")]
    public async Task GET_TeamComparisons_ReturnsOnlySelectedTeams()
    {
        await AssertStrategyCacheIsEmptyAsync();
        await AuthenticateAsync();

        _strategyRequestInvoked = true;
        using var response = await GetStrategyWhenReadyAsync(ComparisonPath());
        var requestId = response.Headers.TryGetValues("x-amzn-RequestId", out var requestIds)
            ? requestIds.FirstOrDefault()
            : null;

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            $"the team comparisons request should succeed (request ID {requestId ?? "unavailable"})");
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        mediaType.Should().Be("application/json");

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var divisions = body.RootElement.GetProperty("divisions");
        var teams = divisions.GetProperty("Division 4").GetProperty("teams");
        divisions.EnumerateObject().Select(division => division.Name).Should().Equal("Division 4");
        teams.EnumerateObject().Select(team => team.Name).Should().BeEquivalentTo("Morpeth 9", "Morpeth 10");
        body.RootElement.GetProperty("cache_expires_in_hours").GetDouble().Should().BeGreaterThan(0);

        var players = teams.GetProperty("Morpeth 10").GetProperty("players").EnumerateObject().ToArray();
        players.Should().NotBeEmpty();
        players[0].Value.GetProperty("currentRanking").ValueKind.Should().BeOneOf(JsonValueKind.Number, JsonValueKind.Null);
    }

    [Fact]
    [Trait("Cognito", "Live")]
    public async Task GET_TableProjections_ReturnsSelectedDivisionWithoutPlayers()
    {
        await AssertStrategyCacheIsEmptyAsync();
        await AuthenticateAsync();

        _strategyRequestInvoked = true;
        using var response = await GetStrategyWhenReadyAsync(ProjectionPath());
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"status={(int)response.StatusCode}, body={body}");
        using var json = JsonDocument.Parse(body);
        var divisions = json.RootElement.GetProperty("divisions");
        divisions.EnumerateObject().Select(division => division.Name).Should().Equal("Division 4");
        var teams = divisions.GetProperty("Division 4").GetProperty("teams").EnumerateObject().ToArray();
        teams.Should().NotBeEmpty();
        teams.Should().OnlyContain(team => team.Value.GetProperty("players").ValueKind == JsonValueKind.Null);
        json.RootElement.GetProperty("cache_expires_in_hours").GetDouble().Should().BeGreaterThan(0);
    }

    private async Task<HttpResponseMessage> GetStrategyWhenReadyAsync(string path)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        while (true)
        {
            var response = await _httpClient.GetAsync(path, deadline.Token);
            if (response.StatusCode is not (HttpStatusCode.Accepted or HttpStatusCode.GatewayTimeout))
                return response;
            var delay = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(15);
            response.Dispose();
            await Task.Delay(delay, deadline.Token);
        }
    }

    private async Task AuthenticateAsync()
    {
        var idToken = await CognitoTestLogin.GetIdTokenAsync(
            _cognitoClient,
            _userPoolId,
            _clientId,
            TestUserEmail,
            TestUserPassword);
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", idToken);
    }

    private static string ComparisonPath()
        => "/strategy/team-comparisons?league=CLTTL&season=2026-2027&team_division=Division%204&team_name=Morpeth%2010&opponent_team_name=Morpeth%209";

    private static string ProjectionPath()
        => "/strategy/table-projections?league=CLTTL&season=2026-2027&team_division=Division%204";

}
