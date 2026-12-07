using System.Globalization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Xunit;

namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.DataStore.Tests;

public sealed class MatchPlanningDataTableTests : IAsyncLifetime
{
    private readonly LeagueSeasonDivisionTeam _team = new("League #é", $"test-{Guid.NewGuid():N}", "Division%1", "Team #1");
    private readonly MatchPlanningDataTable _table;
    private readonly AmazonDynamoDBClient _client;
    private readonly string _tableName;
    private readonly Uri _localUrl;
    private readonly List<LeagueSeasonDivisionTeam> _scopes = new();
    private static readonly UniqueFixture Address = new("Home #1", "Away%2", new DateOnly(2026, 10, 7));
    private static readonly MatchPlan Empty = new(Address, 0, null, new Dictionary<string, bool>(), null, null);
    private static readonly MatchPlan Full = new(
        Address, 0, false,
        new Dictionary<string, bool>
        {
            ["Alice #1"] = true,
            ["Bob"] = false
        },
        new[] { "Bob", "Alice #1" }, null);

    public MatchPlanningDataTableTests()
    {
        var config = new Configuration.DataStore.Loader().GetEnvironmentVariables().DynamoDB;
        if (config.ServiceLocalUrl is not { } localUrl || config.TablesNameSuffix is not ("dev" or "test"))
            throw new InvalidOperationException("Match planning datastore tests require a local dev or test table.");

        _localUrl = localUrl;
        _tableName = $"ttleague-match-planning-{config.TablesNameSuffix}";
        _table = new MatchPlanningDataTable(localUrl, null, config.TablesNameSuffix);
        _client = new AmazonDynamoDBClient(new BasicAWSCredentials("local", "local"),
            new AmazonDynamoDBConfig { ServiceURL = localUrl.ToString() });
        _scopes.Add(_team);
    }

    [Fact]
    public async Task Insert_StoresExactTypesAndIndependentSparseState()
    {
        Assert.Empty(await _table.ListAsync(_team));
        Assert.True((await PutAsync(_team, Address, 123, Full, null)).Success);
        var item = (await _client.GetItemAsync(new GetItemRequest
        {
            TableName = _tableName,
            Key = Key(_team, Address),
            ConsistentRead = true
        })).Item;
        Assert.Equal($"TEAM#League%20%23%C3%A9#{_team.Season}#Division%251#Team%20%231", item["PK"].S);
        Assert.Equal("FIXTURE#Home%20%231#Away%252#20261007", item["SK"].S);
        Assert.Equal(new[] { "PK", "SK", "lineup", "match_date_time", "replies", "request", "version" }.OrderBy(x => x), item.Keys.OrderBy(x => x));
        Assert.Equal("123", item["match_date_time"].N);
        Assert.Equal("1", item["version"].N);
        Assert.False(item["request"].M["requested"].BOOL);
        Assert.Single(item["request"].M);
        Assert.True(item["replies"].M["Alice #1"].M["availability"].BOOL);
        Assert.False(item["replies"].M["Bob"].M["availability"].BOOL);
        Assert.Single(item["replies"].M["Alice #1"].M);
        Assert.Equal(new[] { "Bob", "Alice #1" }, item["lineup"].M["player_names"].L.Select(x => x.S));
        Assert.Single(item["lineup"].M);
        AssertFixture(Assert.Single(await _table.ListAsync(_team)), Address, (123L, 1L), Full);

        var states = new[]
        {
            Empty with { AvailabilityRequested = true },
            Empty with { MatchLineup = new[] { "Alice" } },
            Empty with
            {
                PlayersAvailability = new Dictionary<string, bool>
                {
                    ["Alice"] = true
                }
            }
        };
        for (var i = 0; i < states.Length; i++)
        {
            var address = Address with { MatchDate = Address.MatchDate.AddDays(i + 1) };
            await PutAsync(_team, address, 123, states[i], null);
            var raw = (await _client.GetItemAsync(new GetItemRequest
            {
                TableName = _tableName,
                Key = Key(_team, address),
                ConsistentRead = true
            })).Item;
            Assert.Equal(states[i].AvailabilityRequested is not null, raw.ContainsKey("request"));
            Assert.Equal(states[i].MatchLineup is not null, raw.ContainsKey("lineup"));
            Assert.Equal(states[i].PlayersAvailability.Count, raw["replies"].M.Count);
        }
    }

    [Fact]
    public async Task List_ReadsPreviouslyStoredStringAvailabilityAndAuditFields()
    {
        var item = Key(_team, Address);
        item["match_date_time"] = new AttributeValue { N = "100" };
        item["version"] = new AttributeValue { N = "1" };
        item["request"] = new AttributeValue { M = new()
        {
            ["requested"] = new AttributeValue { BOOL = true },
            ["updated_at"] = new AttributeValue { N = "101" },
            ["updated_by"] = new AttributeValue { S = "captain" }
        }};
        item["replies"] = new AttributeValue { M = new()
        {
            ["Alice"] = new AttributeValue { M = new() { ["availability"] = new AttributeValue { S = "available" } } },
            ["Bob"] = new AttributeValue { M = new() { ["availability"] = new AttributeValue { S = "cannot_play" } } }
        }};
        await _client.PutItemAsync(new PutItemRequest { TableName = _tableName, Item = item });

        var fixture = Assert.Single(await _table.ListAsync(_team));
        Assert.True(fixture.AvailabilityRequested);
        Assert.True(fixture.PlayersAvailability["Alice"]);
        Assert.False(fixture.PlayersAvailability["Bob"]);
    }

    [Fact]
    public async Task Addresses_IsolateTeamPerspectiveDateSeasonAndDivision()
    {
        var scopes = new[]
        {
            _team,
            _team with { TeamName = "Other team" },
            _team with { Season = _team.Season + "other" },
            _team with { Division = "Other division" }
        };
        _scopes.AddRange(scopes.Skip(1));
        foreach (var scope in scopes)
            await PutAsync(scope, Address, 1, Empty, null);
        var nextDay = Address with { MatchDate = Address.MatchDate.AddDays(1) };
        var reversed = Address with { HomeTeam = Address.AwayTeam, AwayTeam = Address.HomeTeam };
        await PutAsync(_team, nextDay, 2, Empty, null);
        await PutAsync(_team, reversed, 3, Empty, null);
        Assert.Equal(3, (await _table.ListAsync(_team)).Count);
        foreach (var scope in scopes.Skip(1))
            Assert.Single(await _table.ListAsync(scope));
    }

    [Fact]
    public async Task ReplaceKickoffAndDelete_PreserveStateAndAdvanceLocks()
    {
        Assert.True((await PutAsync(_team, Address, 100, Full, null)).Success);
        var first = (MatchDateTime: 100L, Version: 1L);
        var replacement = Full with { AvailabilityRequested = true };
        Assert.True((await PutAsync(_team, Address, 100, replacement, first)).Success);
        var second = (MatchDateTime: 100L, Version: 2L);
        AssertFixture(Assert.Single(await _table.ListAsync(_team)), Address, second, replacement);
        Assert.True((await _table.UpdateKickoffAsync(_team, replacement with { Fixture = Address, MatchDateTime = second.MatchDateTime, RetrievedVersion = second.Version }, 200)).Success);
        var third = (MatchDateTime: 200L, Version: 3L);
        AssertFixture(Assert.Single(await _table.ListAsync(_team)), Address, third, replacement);
        Assert.True((await _table.DeleteAsync(_team, replacement with { MatchDateTime = third.MatchDateTime, RetrievedVersion = third.Version })).Success);
        Assert.Empty(await _table.ListAsync(_team));
    }

    [Fact]
    public async Task TargetedPlanningUpdates_ChangeOnlyTheSubmittedFieldAndAdvanceTheVersion()
    {
        Assert.True((await PutAsync(_team, Address, 100, Full, null)).Success);

        var request = await _table.UpdateRequestAsync(_team, Address, requested: true, (100, 1));
        Assert.Equal((2L, null), request);
        var state = Full with { AvailabilityRequested = true };
        AssertFixture(Assert.Single(await _table.ListAsync(_team)), Address, (100, 2), state);

        var reply = await _table.UpdateReplyAsync(_team, Address, "Alice #1", available: false, (100, 2));
        Assert.Equal((3L, null), reply);
        var expectedReplies = new Dictionary<string, bool>(Full.PlayersAvailability) { ["Alice #1"] = false };
        state = state with { PlayersAvailability = expectedReplies };
        AssertFixture(Assert.Single(await _table.ListAsync(_team)), Address, (100, 3), state);

        var playerNames = new[] { "Alice #1", "Bob" };
        var lineup = await _table.UpdateLineupAsync(_team, Address, playerNames, (100, 3));
        Assert.Equal((4L, null), lineup);
        AssertFixture(Assert.Single(await _table.ListAsync(_team)), Address, (100, 4), state with { MatchLineup = playerNames });
    }

    [Fact]
    public async Task WithdrawRequest_SkipsAnUnsetRequestOnlyWhenTheExpectedLockMatches()
    {
        Assert.True((await PutAsync(_team, Address, 100, Empty, null)).Success);

        var staleKickoff = await _table.UpdateRequestAsync(_team, Address, requested: false, (99, 1));
        Assert.Null(staleKickoff.SavedVersion);
        AssertFixture(staleKickoff.CurrentFixture!, Address, (100, 1), Empty);

        var untouched = await _table.UpdateRequestAsync(_team, Address, requested: false, (100, 1));
        Assert.Equal((1L, null), untouched);
        AssertFixture(Assert.Single(await _table.ListAsync(_team)), Address, (100, 1), Empty);

        Assert.Equal((2L, null), await _table.UpdateRequestAsync(_team, Address, requested: true, (100, 1)));
        Assert.Equal((3L, null), await _table.UpdateRequestAsync(_team, Address, requested: false, (100, 2)));
        AssertFixture(Assert.Single(await _table.ListAsync(_team)), Address, (100, 3), Empty with { AvailabilityRequested = false });
    }

    [Fact]
    public async Task TargetedReply_OneConcurrentEditWinsAndAMissingFixtureStaysMissing()
    {
        var missingAddress = Address with { MatchDate = Address.MatchDate.AddDays(1) };
        var missing = await _table.UpdateReplyAsync(_team, missingAddress, "Bob", available: false, (100, 1));
        Assert.Equal((null, null), missing);
        Assert.Empty(await _table.ListAsync(_team));

        Assert.True((await PutAsync(_team, Address, 100, Empty, null)).Success);
        string[] players = ["Alice. #1", "Bob"];
        var results = await Task.WhenAll(
            _table.UpdateReplyAsync(_team, Address, players[0], available: true, (100, 1)),
            _table.UpdateReplyAsync(_team, Address, players[1], available: true, (100, 1)));

        Assert.Equal((2L, null), Assert.Single(results, result => result.SavedVersion.HasValue));
        var winner = results[0].SavedVersion.HasValue ? players[0] : players[1];
        var state = Empty with { PlayersAvailability = new Dictionary<string, bool> { [winner] = true } };
        AssertFixture(Assert.Single(results, result => !result.SavedVersion.HasValue).CurrentFixture!, Address, (100, 2), state);
        AssertFixture(Assert.Single(await _table.ListAsync(_team)), Address, (100, 2), state);
    }

    [Theory]
    [InlineData("put")]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task ConditionalWrites_ReturnConditionTimeFixtureOrNull(string operation)
    {
        Assert.True((await PutAsync(_team, Address, 100, Full, null)).Success);
        var current = (MatchDateTime: 100L, Version: 1L);
        foreach (var stale in new[] { (MatchDateTime: 99L, Version: 1L), (MatchDateTime: 100L, Version: 2L) })
        {
            var result = await Write(operation, Address, stale);
            Assert.False(result.Success);
            AssertFixture(result.CurrentFixture!, Address, current, Full);
        }
        var wrongDate = Address with { MatchDate = Address.MatchDate.AddDays(1) };
        var missing = await Write(operation, wrongDate, current);
        Assert.False(missing.Success);
        Assert.Null(missing.CurrentFixture);
        var duplicate = await PutAsync(_team, Address, 100, Empty, null);
        Assert.False(duplicate.Success);
        AssertFixture(duplicate.CurrentFixture!, Address, current, Full);
        await _table.DeleteAsync(_team, Full with { MatchDateTime = current.MatchDateTime, RetrievedVersion = current.Version });
        var deleted = await Write(operation, Address, current);
        Assert.False(deleted.Success);
        Assert.Null(deleted.CurrentFixture);
    }

    [Fact]
    public async Task ConcurrentInsertsAndUpdateDeleteRace_ExactlyOneWinsAndLoserSeesItsConditionImage()
    {
        var inserts = await Task.WhenAll(PutAsync(_team, Address, 100, Full, null), PutAsync(_team, Address, 100, Full, null));
        Assert.Single(inserts, result => result.Success);
        AssertFixture(Assert.Single(inserts, result => !result.Success).CurrentFixture!, Address, (100L, 1L), Full);
        var results = await Task.WhenAll(_table.UpdateKickoffAsync(_team, Full with { MatchDateTime = 100, RetrievedVersion = 1 }, 200), _table.DeleteAsync(_team, Full with { MatchDateTime = 100, RetrievedVersion = 1 }));
        Assert.Single(results, result => result.Success);
        var conflict = Assert.Single(results, result => !result.Success);
        if (results[1].Success)
            Assert.Null(conflict.CurrentFixture);
        else
            AssertFixture(conflict.CurrentFixture!, Address, (200L, 2L), Full);
    }

    [Fact]
    public async Task Recreation_DifferentKickoffRejectsOldLockAndSameKickoffReusesIt()
    {
        Assert.True((await PutAsync(_team, Address, 100, Full, null)).Success);
        var original = (MatchDateTime: 100L, Version: 1L);
        await _table.DeleteAsync(_team, Full with { MatchDateTime = original.MatchDateTime, RetrievedVersion = original.Version });
        Assert.True((await PutAsync(_team, Address, 200, Empty, null)).Success);
        var changed = (MatchDateTime: 200L, Version: 1L);
        var conflict = await _table.DeleteAsync(_team, Full with { MatchDateTime = original.MatchDateTime, RetrievedVersion = original.Version });
        Assert.False(conflict.Success);
        AssertFixture(conflict.CurrentFixture!, Address, changed, Empty);
        await _table.DeleteAsync(_team, Empty with { MatchDateTime = changed.MatchDateTime, RetrievedVersion = changed.Version });
        await PutAsync(_team, Address, 100, Empty, null);
        Assert.True((await _table.DeleteAsync(_team, Full with { MatchDateTime = original.MatchDateTime, RetrievedVersion = original.Version })).Success);
    }

    [Fact]
    public async Task List_ReadsAllActualDynamoDbPages()
    {
        var random = new Random(0);
        var nameBytes = new byte[225_000];
        var addresses = Enumerable.Range(0, 6).Select(i => Address with
        {
            MatchDate = Address.MatchDate.AddDays(i)
        }).ToArray();
        foreach (var address in addresses)
        {
            random.NextBytes(nameBytes);
            var large = Empty with { MatchLineup = new[] { Convert.ToBase64String(nameBytes) } };
            await PutAsync(_team, address, 100, large, null);
        }
        var firstPage = await _client.QueryAsync(Query(_team));
        Assert.True(firstPage.LastEvaluatedKey is { Count: > 0 },
            $"Expected a page boundary, but DynamoDB returned {firstPage.Count} items without a continuation key.");
        var actual = await _table.ListAsync(_team);
        Assert.Equal(addresses.Length, actual.Count);
        Assert.Equal(addresses.OrderBy(x => x.MatchDate), actual.Select(x => x.Fixture).OrderBy(x => x.MatchDate));
    }

    [Fact]
    public async Task InvalidInputMalformedRowsAndInfrastructureFailure_AreNotConflicts()
    {
        await Assert.ThrowsAnyAsync<ArgumentException>(() => PutAsync(_team, Address, 1, Empty, (1L, 0L)));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => _table.UpdateKickoffAsync(_team, Empty, 2));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => _table.DeleteAsync(_team, Empty));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => PutAsync(_team with { League = " " }, Address, 1, Empty, null));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => _table.UpdateReplyAsync(_team, Address, " ", true, (1, 1)));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => _table.UpdateLineupAsync(_team, Address, ["Alice", "Alice"], (1, 1)));
        var raw = Key(_team, Address);
        raw["match_date_time"] = new AttributeValue { N = "1" };
        raw["version"] = new AttributeValue { N = "1" };
        raw["replies"] = new AttributeValue { S = "not a map" };
        await _client.PutItemAsync(new PutItemRequest
        {
            TableName = _tableName,
            Item = raw
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => _table.ListAsync(_team));
        await Assert.ThrowsAsync<InvalidDataException>(() => _table.DeleteAsync(_team, Empty with { MatchDateTime = 2, RetrievedVersion = 1 }));
        using var missing = new MatchPlanningDataTable(_localUrl, null, "missing-" + Guid.NewGuid().ToString("N"));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => missing.PutAsync(_team, Empty with { MatchDateTime = 1 }));
    }

    private Task<(bool Success, MatchPlan? CurrentFixture)> PutAsync(
        LeagueSeasonDivisionTeam team, UniqueFixture address, long matchDateTime,
        MatchPlan fixture, (long MatchDateTime, long Version)? expected) =>
        _table.PutAsync(team, fixture with
        {
            Fixture = address,
            MatchDateTime = matchDateTime,
            RetrievedVersion = expected?.Version
        });

    private Task<(bool Success, MatchPlan? CurrentFixture)> Write(string operation, UniqueFixture address, (long MatchDateTime, long Version) expected) => operation switch
    {
        "put" => PutAsync(_team, address, expected.MatchDateTime, Empty, expected),
        "update" => _table.UpdateKickoffAsync(_team, Empty with { Fixture = address, MatchDateTime = expected.MatchDateTime, RetrievedVersion = expected.Version }, 300),
        _ => _table.DeleteAsync(_team, Empty with { Fixture = address, MatchDateTime = expected.MatchDateTime, RetrievedVersion = expected.Version })
    };

    private static void AssertFixture(MatchPlan fixture, UniqueFixture address, (long MatchDateTime, long Version) expected, MatchPlan state)
    {
        Assert.NotNull(fixture);
        Assert.Equal(address, fixture.Fixture);
        Assert.Equal(expected.MatchDateTime, fixture.MatchDateTime);
        Assert.Equal(expected.Version, fixture.RetrievedVersion);
        Assert.Equal(state.AvailabilityRequested, fixture.AvailabilityRequested);
        Assert.Equal(state.PlayersAvailability.OrderBy(x => x.Key), fixture.PlayersAvailability.OrderBy(x => x.Key));
        Assert.Equal(state.MatchLineup, fixture.MatchLineup);
    }

    private static string Partition(LeagueSeasonDivisionTeam team) => $"TEAM#{Uri.EscapeDataString(team.League)}#{Uri.EscapeDataString(team.Season)}#{Uri.EscapeDataString(team.Division)}#{Uri.EscapeDataString(team.TeamName)}";
    private static Dictionary<string, AttributeValue> Key(LeagueSeasonDivisionTeam team, UniqueFixture address) => new()
    {
        ["PK"] = new AttributeValue { S = Partition(team) },
        ["SK"] = new AttributeValue { S = $"FIXTURE#{Uri.EscapeDataString(address.HomeTeam)}#{Uri.EscapeDataString(address.AwayTeam)}#{address.MatchDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}" }
    };
    private QueryRequest Query(LeagueSeasonDivisionTeam team) => new()
    {
        TableName = _tableName,
        KeyConditionExpression = "PK = :pk",
        ExpressionAttributeValues = new() { [":pk"] = new AttributeValue { S = Partition(team) } },
        ConsistentRead = true
    };
    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync()
    {
        try
        {
            foreach (var scope in _scopes)
            {
                var query = Query(scope);
                do
                {
                    var page = await _client.QueryAsync(query);
                    foreach (var item in page.Items ?? new List<Dictionary<string, AttributeValue>>())
                    {
                        await _client.DeleteItemAsync(new DeleteItemRequest
                        {
                            TableName = _tableName,
                            Key = new() { ["PK"] = item["PK"], ["SK"] = item["SK"] }
                        });
                    }
                    query.ExclusiveStartKey = page.LastEvaluatedKey;
                } while (query.ExclusiveStartKey is { Count: > 0 });
            }
        }
        finally
        {
            _table.Dispose();
            _client.Dispose();
        }
    }
}
