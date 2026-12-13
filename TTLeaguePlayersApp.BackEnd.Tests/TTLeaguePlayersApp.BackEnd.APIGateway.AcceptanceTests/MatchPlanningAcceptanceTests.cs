using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Amazon.CognitoIdentityProvider;
using FluentAssertions;
using Xunit;

namespace TTLeaguePlayersApp.BackEnd.APIGateway.AcceptanceTests;

[Trait("Environment", "Staging")]
public class MatchPlanningAcceptanceTests : IAsyncLifetime
{
    private const long Kickoff = 1791403200;
    private const string FixtureDate = "20261007";
    private const string Home = "Home +%20 Café";
    private const string Away = "Away +% Équipe";
    private const string Player = "Acceptance Player";
    private readonly string _team = $"Acceptance +%23 Équipe {Guid.NewGuid():N}";
    private readonly HttpClient _httpClient;
    private readonly string _userPoolId;
    private readonly string _clientId;
    private readonly string _websiteOrigin;
    private bool _writeAttempted;

    public MatchPlanningAcceptanceTests()
    {
        var config = new Configuration.DataStore.Loader().GetEnvironmentVariables();
        _userPoolId = config.Cognito.UserPoolId;
        _clientId = config.Cognito.ClientId;
        _websiteOrigin = config.FrontEnd.WebsiteBaseUrl.GetLeftPart(UriPartial.Authority);
        _httpClient = new HttpClient { BaseAddress = config.ApiGateWay.ApiBaseUrl, Timeout = TimeSpan.FromSeconds(30) };
    }

    private string FixturesPath => $"/match-planning/CLTTL/2026-2027/{Uri.EscapeDataString("Division 4")}/{Uri.EscapeDataString(_team)}/fixtures";
    private string FixturePath => $"{FixturesPath}/{Uri.EscapeDataString(Home)}/{Uri.EscapeDataString(Away)}/{FixtureDate}";

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        try
        {
            if (_writeAttempted)
            {
                // The partition and fixture are unique to this test. Read the current lock because
                // a write can have succeeded even when its response or a later assertion failed.
                using var response = await _httpClient.GetAsync(FixturesPath);
                response.EnsureSuccessStatusCode();
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                foreach (var fixture in json.RootElement.GetProperty("fixtures").EnumerateArray())
                {
                    if (fixture.GetProperty("home_team").GetString() != Home ||
                        fixture.GetProperty("away_team").GetString() != Away ||
                        fixture.GetProperty("fixture_date").GetString() != FixtureDate)
                        continue;
                    var kickoff = fixture.GetProperty("stored_match_date_time").GetInt64();
                    var version = fixture.GetProperty("version").GetInt64();
                    using var deleted = await _httpClient.DeleteAsync($"{FixturePath}?old_match_date_time={kickoff}&expected_version={version}");
                    deleted.EnsureSuccessStatusCode();
                }
            }
        }
        finally { _httpClient.Dispose(); }
    }

    [Fact]
    public async Task Local_Happy_Path_Runs_Without_Cognito()
    {
        if (RunningAgainst.ACloudEnvironmentIsTrue()) return;
        await ExerciseHappyPathAsync();
    }

    [Fact]
    [Trait("Cognito", "Live")]
    public async Task Staging_Happy_Path_Uses_Authenticated_Caller()
    {
        if (RunningAgainst.ALocalEnvironmentIsTrue()) return;
        using var cognito = new AmazonCognitoIdentityProviderClient();
        var token = await CognitoTestLogin.GetIdTokenAsync(cognito, _userPoolId, _clientId,
            "test_already_registered@user.test", "aA1!56789012");
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        await ExerciseHappyPathAsync();
    }

    [Fact]
    public async Task Unauthenticated_Get_Is_Rejected_In_Cloud_And_Handled_Locally()
    {
        using var response = await _httpClient.GetAsync(FixturesPath);
        response.StatusCode.Should().Be(RunningAgainst.ACloudEnvironmentIsTrue() ? HttpStatusCode.Unauthorized : HttpStatusCode.OK);
        if (RunningAgainst.ALocalEnvironmentIsTrue())
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            json.RootElement.GetProperty("fixtures").GetArrayLength().Should().Be(0);
        }
    }

    [Theory]
    [InlineData("", "GET")]
    [InlineData("/requests", "POST")]
    [InlineData("/replies", "POST")]
    [InlineData("/fixture", "DELETE")]
    [InlineData("/fixture/lineup", "PUT")]
    [InlineData("/fixture/match-date-time", "PATCH")]
    public async Task Options_Allows_The_Route_Method_Without_Authentication(string suffix, string method)
    {
        var path = suffix.StartsWith("/fixture", StringComparison.Ordinal)
            ? FixturePath + suffix.Substring("/fixture".Length) : FixturesPath + suffix;
        using var request = new HttpRequestMessage(HttpMethod.Options, path);
        request.Headers.Add("Origin", _websiteOrigin);
        request.Headers.Add("Access-Control-Request-Method", method);
        request.Headers.Add("Access-Control-Request-Headers", "Authorization, Content-Type");
        using var response = await _httpClient.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.GetValues("Access-Control-Allow-Origin").Should().Contain(origin => origin == _websiteOrigin || origin == "*");
        var headers = response.Headers.GetValues("Access-Control-Allow-Headers")
            .SelectMany(value => value.Split(',', StringSplitOptions.TrimEntries)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        headers.Should().Contain("Authorization").And.Contain("Content-Type");
        response.Headers.GetValues("Access-Control-Allow-Methods")
            .SelectMany(value => value.Split(',', StringSplitOptions.TrimEntries)).Should().Contain(method);
    }

    [Fact]
    public async Task Local_Empty_Batch_Is_Rejected()
    {
        if (RunningAgainst.ACloudEnvironmentIsTrue()) return; // Cloud authorizer rejects an unauthenticated call first.
        using var response = await _httpClient.PostAsync(FixturesPath + "/requests", Json(new { fixtures = Array.Empty<object>() }));
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private async Task ExerciseHappyPathAsync()
    {
        using (var empty = await ReadAsync())
            empty.RootElement.GetProperty("fixtures").GetArrayLength().Should().Be(0);

        _writeAttempted = true;
        using var created = await _httpClient.PostAsync(FixturesPath + "/requests", Json(new
        {
            fixtures = new[] { new { home_team = Home, away_team = Away, fixture_date = FixtureDate,
                match_date_time = Kickoff, expected_version = (long?)null, requested = true } }
        }));
        created.StatusCode.Should().Be(HttpStatusCode.OK, await created.Content.ReadAsStringAsync());
        using var createdJson = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var initial = createdJson.RootElement.GetProperty("results")[0];
        initial.GetProperty("stored_match_date_time").GetInt64().Should().Be(Kickoff);
        initial.GetProperty("version").GetInt64().Should().Be(1);

        using var reply = await _httpClient.PostAsync(FixturesPath + "/replies", Json(new
        {
            player_name = Player,
            fixtures = new[] { new { home_team = Home, away_team = Away, fixture_date = FixtureDate,
                match_date_time = Kickoff, expected_version = 1, availability = false } }
        }));
        reply.StatusCode.Should().Be(HttpStatusCode.OK, await reply.Content.ReadAsStringAsync());
        using var replyJson = JsonDocument.Parse(await reply.Content.ReadAsStringAsync());
        replyJson.RootElement.GetProperty("results")[0].GetProperty("version").GetInt64().Should().Be(2);

        using var lineup = await _httpClient.PutAsync(FixturePath + "/lineup", Json(new
        {
            match_date_time = Kickoff, expected_version = 2, player_names = new[] { Player, "Second Player" }
        }));
        lineup.StatusCode.Should().Be(HttpStatusCode.OK, await lineup.Content.ReadAsStringAsync());
        using var lineupJson = JsonDocument.Parse(await lineup.Content.ReadAsStringAsync());
        lineupJson.RootElement.GetProperty("version").GetInt64().Should().Be(3);

        using var patch = new HttpRequestMessage(HttpMethod.Patch, FixturePath + "/match-date-time")
        { Content = Json(new { old_match_date_time = Kickoff, new_match_date_time = Kickoff + 1800, expected_version = 3 }) };
        using var updated = await _httpClient.SendAsync(patch);
        updated.StatusCode.Should().Be(HttpStatusCode.OK, await updated.Content.ReadAsStringAsync());
        using var updatedJson = JsonDocument.Parse(await updated.Content.ReadAsStringAsync());
        updatedJson.RootElement.GetProperty("stored_match_date_time").GetInt64().Should().Be(Kickoff + 1800);
        updatedJson.RootElement.GetProperty("version").GetInt64().Should().Be(4);

        using var read = await ReadAsync();
        var fixture = read.RootElement.GetProperty("fixtures").EnumerateArray().Should().ContainSingle().Subject;
        AssertFixture(fixture);

        using var stale = await _httpClient.DeleteAsync($"{FixturePath}?old_match_date_time={Kickoff}&expected_version=3");
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict, await stale.Content.ReadAsStringAsync());
        using var conflict = JsonDocument.Parse(await stale.Content.ReadAsStringAsync());
        conflict.RootElement.GetProperty("code").GetString().Should().Be("optimistic_lock_conflict");
        AssertFixture(conflict.RootElement.GetProperty("current_fixture"));

        using var removal = await _httpClient.PutAsync(FixturePath + "/lineup", Json(new
        {
            match_date_time = Kickoff + 1800, expected_version = 4, player_names = Array.Empty<string>()
        }));
        removal.StatusCode.Should().Be(HttpStatusCode.OK, await removal.Content.ReadAsStringAsync());
        using var removalJson = JsonDocument.Parse(await removal.Content.ReadAsStringAsync());
        removalJson.RootElement.GetProperty("version").GetInt64().Should().Be(5);

        using var afterRemoval = await ReadAsync();
        var remaining = afterRemoval.RootElement.GetProperty("fixtures").EnumerateArray().Should().ContainSingle().Subject;
        remaining.GetProperty("match_lineup").ValueKind.Should().Be(JsonValueKind.Null);
        remaining.GetProperty("availability_requested").GetBoolean().Should().BeTrue();
        remaining.GetProperty("players_availability").GetProperty(Player).GetBoolean().Should().BeFalse();

        using var deleted = await _httpClient.DeleteAsync($"{FixturePath}?old_match_date_time={Kickoff + 1800}&expected_version=5");
        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent, await deleted.Content.ReadAsStringAsync());
        using var after = await ReadAsync();
        after.RootElement.GetProperty("fixtures").GetArrayLength().Should().Be(0);
    }

    private static void AssertFixture(JsonElement fixture)
    {
        fixture.GetProperty("home_team").GetString().Should().Be(Home);
        fixture.GetProperty("away_team").GetString().Should().Be(Away);
        fixture.GetProperty("fixture_date").GetString().Should().Be(FixtureDate);
        fixture.GetProperty("stored_match_date_time").GetInt64().Should().Be(Kickoff + 1800);
        fixture.GetProperty("version").GetInt64().Should().Be(4);
        fixture.GetProperty("availability_requested").GetBoolean().Should().BeTrue();
        fixture.GetProperty("players_availability").GetProperty(Player).GetBoolean().Should().BeFalse();
        fixture.GetProperty("match_lineup").EnumerateArray().Select(p => p.GetString()).Should().Equal(Player, "Second Player");
    }

    private async Task<JsonDocument> ReadAsync()
    {
        using var response = await _httpClient.GetAsync(FixturesPath);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private static StringContent Json(object value) => new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");
}
