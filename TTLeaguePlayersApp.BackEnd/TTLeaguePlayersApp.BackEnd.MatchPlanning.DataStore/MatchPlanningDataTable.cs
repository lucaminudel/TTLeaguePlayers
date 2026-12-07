using System.Globalization;
using Amazon;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.DataStore;

public sealed class MatchPlanningDataTable : IMatchPlanningDataTable, IDisposable
{
    private const string ExpectedLockCondition = "#kickoff = :expectedKickoff AND #version = :expectedVersion";

    private const string MatchDateTimeAttribute = "match_date_time";
    private const string VersionAttribute = "version";

    private const string DateFormat = "yyyyMMdd";
    private const string FixturePrefix = "FIXTURE";
    private const string RequestAttribute = "request";
    private const string RepliesAttribute = "replies";
    private const string LineupAttribute = "lineup";
    private const string RequestedAttribute = "requested";
    private const string AvailabilityAttribute = "availability";
    private const string PlayerNamesAttribute = "player_names";

    private readonly AmazonDynamoDBClient _client;
    private readonly string _tableName;

    public MatchPlanningDataTable(Uri? localDynamoDbServiceUrl, RegionEndpoint? remoteDynamoDbRegion, string tablesNameSuffix)
    {
        _tableName = $"ttleague-match-planning-{tablesNameSuffix}";

        var clientConfig = localDynamoDbServiceUrl != null
            ? new AmazonDynamoDBConfig { ServiceURL = localDynamoDbServiceUrl.ToString() }
            : new AmazonDynamoDBConfig { RegionEndpoint = remoteDynamoDbRegion };

        _client = new AmazonDynamoDBClient(clientConfig);
    }

    public async Task<IReadOnlyList<MatchPlan>> ListAsync(LeagueSeasonDivisionTeam team)
    {
        var request = new QueryRequest
        {
            TableName = _tableName,
            KeyConditionExpression = "PK = :team",
            ExpressionAttributeValues = new() { [":team"] = EncodeTeamKey(team) },
            ConsistentRead = true
        };
        var fixtures = new List<MatchPlan>();
        do
        {
            var page = await _client.QueryAsync(request);
            if (page.Items is not null)
                fixtures.AddRange(page.Items.Select(MapMatchPlan));

            request.ExclusiveStartKey = page.LastEvaluatedKey;
        } while (request.ExclusiveStartKey is { Count: > 0 });

        return fixtures;
    }

    public Task<(bool Success, MatchPlan? CurrentFixture)> PutAsync(LeagueSeasonDivisionTeam team, MatchPlan fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        (long MatchDateTime, long Version)? expected = fixture.RetrievedVersion is long version
            ? (fixture.MatchDateTime, version)
            : null;
        var savedLock = expected is null
            ? (fixture.MatchDateTime, 1L)
            : NextLock(fixture.MatchDateTime, expected.Value);
        var request = new PutItemRequest
        {
            TableName = _tableName,
            Item = BuildItem(team, fixture, savedLock),
            ReturnValuesOnConditionCheckFailure = ReturnValuesOnConditionCheckFailure.ALL_OLD
        };

        if (expected is null)
        {
            request.ConditionExpression = "attribute_not_exists(PK)";
        }
        else
        {
            request.ConditionExpression = ExpectedLockCondition;
            request.ExpressionAttributeNames = LockAttributes();
            request.ExpressionAttributeValues = ExpectedLockValues(expected.Value);
        }

        return WriteAsync(() => _client.PutItemAsync(request));
    }

    public async Task<(long? SavedVersion, MatchPlan? CurrentFixture)> UpdateRequestAsync(LeagueSeasonDivisionTeam team, UniqueFixture fixture, 
        bool requested, (long MatchDateTime, long Version) expected)
    {
        var result = await UpdatePlanningFieldAsync(
            team, fixture, expected, RequestAttribute, EncodeRequest(requested), requireExistingAttribute: !requested);

        if (!requested &&
            result.CurrentFixture is { AvailabilityRequested: null } current &&
            current.MatchDateTime == expected.MatchDateTime &&
            current.RetrievedVersion == expected.Version)
            return (expected.Version, null);

        return result;
    }

    public Task<(long? SavedVersion, MatchPlan? CurrentFixture)> UpdateReplyAsync(LeagueSeasonDivisionTeam team, UniqueFixture fixture, 
        string playerName, bool available, (long MatchDateTime, long Version) expected)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playerName);
        return UpdatePlanningFieldAsync(team, fixture, expected, RepliesAttribute, EncodeReply(available), mapKey: playerName);
    }

    public Task<(long? SavedVersion, MatchPlan? CurrentFixture)> UpdateLineupAsync(LeagueSeasonDivisionTeam team, UniqueFixture fixture,
        IReadOnlyList<string> playerNames, (long MatchDateTime, long Version) expected) =>
        UpdatePlanningFieldAsync(team, fixture, expected, LineupAttribute, EncodeLineup(playerNames, nameof(playerNames)));

    public Task<(bool Success, MatchPlan? CurrentFixture)> UpdateKickoffAsync(
        LeagueSeasonDivisionTeam team, MatchPlan fixture, long newMatchDateTime)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        var version = fixture.RetrievedVersion
            ?? throw new ArgumentException("A retrieved version is required to update a kickoff.", nameof(fixture));
        var expected = (MatchDateTime: fixture.MatchDateTime, Version: version);
        var savedLock = NextLock(newMatchDateTime, expected);
        var values = ExpectedLockValues(expected);
        values[":newKickoff"] = Number(savedLock.MatchDateTime);
        values[":newVersion"] = Number(savedLock.Version);
        var request = new UpdateItemRequest
        {
            TableName = _tableName,
            Key = EncodeKey(team, fixture.Fixture),
            ConditionExpression = ExpectedLockCondition,
            UpdateExpression = "SET #kickoff = :newKickoff, #version = :newVersion",
            ExpressionAttributeNames = LockAttributes(),
            ExpressionAttributeValues = values,
            ReturnValuesOnConditionCheckFailure = ReturnValuesOnConditionCheckFailure.ALL_OLD
        };

        return WriteAsync(() => _client.UpdateItemAsync(request));
    }

    public Task<(bool Success, MatchPlan? CurrentFixture)> DeleteAsync(
        LeagueSeasonDivisionTeam team, MatchPlan fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        var version = fixture.RetrievedVersion
            ?? throw new ArgumentException("A retrieved version is required to delete a fixture.", nameof(fixture));
        var expected = (MatchDateTime: fixture.MatchDateTime, Version: version);
        ValidateExpectedLock(expected);
        var request = new DeleteItemRequest
        {
            TableName = _tableName,
            Key = EncodeKey(team, fixture.Fixture),
            ConditionExpression = ExpectedLockCondition,
            ExpressionAttributeNames = LockAttributes(),
            ExpressionAttributeValues = ExpectedLockValues(expected),
            ReturnValuesOnConditionCheckFailure = ReturnValuesOnConditionCheckFailure.ALL_OLD
        };

        return WriteAsync(() => _client.DeleteItemAsync(request));
    }

    public void Dispose() => _client.Dispose();

    private async Task<(long? SavedVersion, MatchPlan? CurrentFixture)> UpdatePlanningFieldAsync(LeagueSeasonDivisionTeam team, UniqueFixture fixture, 
        (long MatchDateTime, long Version) expected, string attribute, AttributeValue value, string? mapKey = null, bool requireExistingAttribute = false)
    {
        var savedVersion = NextLock(expected.MatchDateTime, expected).Version;
        var names = LockAttributes();
        names["#field"] = attribute;
        var fieldPath = "#field";
        if (mapKey is not null)
        {
            names["#entry"] = mapKey;
            fieldPath = "#field.#entry";
        }

        var values = ExpectedLockValues(expected);
        values[":value"] = value;
        values[":newVersion"] = Number(savedVersion);
        var request = new UpdateItemRequest
        {
            TableName = _tableName,
            Key = EncodeKey(team, fixture),
            ConditionExpression = requireExistingAttribute
                ? ExpectedLockCondition + " AND attribute_exists(#field)"
                : ExpectedLockCondition,
            UpdateExpression = $"SET {fieldPath} = :value, #version = :newVersion",
            ExpressionAttributeNames = names,
            ExpressionAttributeValues = values,
            ReturnValuesOnConditionCheckFailure = ReturnValuesOnConditionCheckFailure.ALL_OLD
        };

        var (success, currentFixture) = await WriteAsync(() => _client.UpdateItemAsync(request));
        return (success ? savedVersion : null, currentFixture);
    }

    private static (long MatchDateTime, long Version) NextLock(long matchDateTime, (long MatchDateTime, long Version) expected)
    {
        ValidateExpectedLock(expected);
        return (matchDateTime, checked(expected.Version + 1));
    }

    private static void ValidateExpectedLock((long MatchDateTime, long Version) expected)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(expected.Version);
    }

    private static Dictionary<string, string> LockAttributes() => new()
    {
        ["#kickoff"] = MatchDateTimeAttribute,
        ["#version"] = VersionAttribute
    };

    private static Dictionary<string, AttributeValue> ExpectedLockValues((long MatchDateTime, long Version) expected) => new()
    {
        [":expectedKickoff"] = Number(expected.MatchDateTime),
        [":expectedVersion"] = Number(expected.Version)
    };

    private static async Task<(bool Success, MatchPlan? CurrentFixture)> WriteAsync(
        Func<Task> write)
    {
        try
        {
            await write();
            return (true, null);
        }
        catch (ConditionalCheckFailedException failure)
        {
            return (false, failure.Item is { Count: > 0 } item ? MapMatchPlan(item) : null);
        }
    }

    private static AttributeValue EncodeTeamKey(LeagueSeasonDivisionTeam team)
    {
        ArgumentNullException.ThrowIfNull(team);
        var league = EncodeKeyComponent(team.League, nameof(team.League));
        var season = EncodeKeyComponent(team.Season, nameof(team.Season));
        var division = EncodeKeyComponent(team.Division, nameof(team.Division));
        var teamName = EncodeKeyComponent(team.TeamName, nameof(team.TeamName));
        return new AttributeValue { S = $"TEAM#{league}#{season}#{division}#{teamName}" };
    }

    private static Dictionary<string, AttributeValue> EncodeKey(
        LeagueSeasonDivisionTeam team, UniqueFixture address)
    {
        ArgumentNullException.ThrowIfNull(address);
        var home = EncodeKeyComponent(address.HomeTeam, nameof(address.HomeTeam));
        var away = EncodeKeyComponent(address.AwayTeam, nameof(address.AwayTeam));
        var date = address.MatchDate.ToString(DateFormat, CultureInfo.InvariantCulture);
        return new Dictionary<string, AttributeValue>
        {
            ["PK"] = EncodeTeamKey(team),
            ["SK"] = new AttributeValue { S = $"{FixturePrefix}#{home}#{away}#{date}" }
        };
    }

    private static Dictionary<string, AttributeValue> BuildItem(
        LeagueSeasonDivisionTeam team, MatchPlan fixture, (long MatchDateTime, long Version) savedLock)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        ArgumentNullException.ThrowIfNull(fixture.PlayersAvailability);

        var item = EncodeKey(team, fixture.Fixture);
        item[MatchDateTimeAttribute] = Number(savedLock.MatchDateTime);
        item[VersionAttribute] = Number(savedLock.Version);
        item[RepliesAttribute] = new AttributeValue { M = EncodeReplies(fixture.PlayersAvailability) };

        if (fixture.AvailabilityRequested is { } requested)
            item[RequestAttribute] = EncodeRequest(requested);

        if (fixture.MatchLineup is { } lineup)
            item[LineupAttribute] = EncodeLineup(lineup, nameof(fixture));

        return item;
    }

    private static MatchPlan MapMatchPlan(Dictionary<string, AttributeValue> item)
    {
        var address = DecodeAddress(ReadText(item, "SK"));
        var kickoff = ReadNumber(item, MatchDateTimeAttribute);
        var version = ReadNumber(item, VersionAttribute);
        if (version < 1)
            throw InvalidAttribute(VersionAttribute);

        return new MatchPlan(
            address, kickoff,
            item.ContainsKey(RequestAttribute) ? DecodeRequest(ReadMap(item, RequestAttribute)) : null,
            DecodeReplies(ReadMap(item, RepliesAttribute)),
            item.ContainsKey(LineupAttribute) ? DecodeLineup(ReadMap(item, LineupAttribute)) : null,
            version);
    }

    private static AttributeValue Number(long value) => new() { N = value.ToString(CultureInfo.InvariantCulture) };

    private static AttributeValue EncodeRequest(bool requested) => new()
    {
        M = new() { [RequestedAttribute] = new AttributeValue { BOOL = requested } }
    };

    private static AttributeValue EncodeReply(bool available) => new()
    {
        M = new() { [AvailabilityAttribute] = new AttributeValue { BOOL = available } }
    };

    private static AttributeValue EncodeLineup(IReadOnlyList<string> playerNames, string parameterName)
    {
        if (!IsValidLineup(playerNames))
            throw new ArgumentException("A lineup must contain one to three distinct, nonblank names.", parameterName);

        return new AttributeValue
        {
            M = new()
            {
                [PlayerNamesAttribute] = new AttributeValue
                {
                    L = playerNames.Select(name => new AttributeValue { S = name }).ToList()
                }
            }
        };
    }

    private static Dictionary<string, AttributeValue> EncodeReplies(IReadOnlyDictionary<string, bool> replies)
    {
        var map = new Dictionary<string, AttributeValue>(StringComparer.Ordinal);
        foreach (var (name, reply) in replies)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            map.Add(name, EncodeReply(reply));
        }

        return map;
    }

    private static UniqueFixture DecodeAddress(string sortKey)
    {
        var parts = sortKey.Split('#');
        if (parts is not [FixturePrefix, var encodedHome, var encodedAway, var dateText] ||
            !DateOnly.TryParseExact(dateText, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw InvalidAttribute("SK");

        var home = Uri.UnescapeDataString(encodedHome);
        var away = Uri.UnescapeDataString(encodedAway);
        if (string.IsNullOrWhiteSpace(home) || string.IsNullOrWhiteSpace(away))
            throw InvalidAttribute("SK");

        return new UniqueFixture(home, away, date);
    }

    private static bool DecodeRequest(Dictionary<string, AttributeValue> request)
    {
        var value = request.GetValueOrDefault(RequestedAttribute);
        if (value is not { IsBOOLSet: true, BOOL: bool requested })
            throw InvalidAttribute(RequestedAttribute);

        return requested;
    }

    private static Dictionary<string, bool> DecodeReplies(Dictionary<string, AttributeValue> map)
    {
        var replies = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var (name, value) in map)
        {
            if (string.IsNullOrWhiteSpace(name) || value.M is not { } reply)
                throw InvalidAttribute(RepliesAttribute);

            var availability = reply.GetValueOrDefault(AvailabilityAttribute);
            var available = availability switch
            {
                { IsBOOLSet: true, BOOL: bool flag } => flag,
                { S: "available" } => true,
                { S: "cannot_play" } => false,
                _ => throw InvalidAttribute(AvailabilityAttribute)
            };
            replies.Add(name, available);
        }

        return replies;
    }

    private static IReadOnlyList<string> DecodeLineup(Dictionary<string, AttributeValue> lineup)
    {
        var names = lineup.GetValueOrDefault(PlayerNamesAttribute)?.L?.Select(value => value.S).ToArray();
        if (names is null || !IsValidLineup(names))
            throw InvalidAttribute(PlayerNamesAttribute);

        return names;
    }

    private static bool IsValidLineup(IReadOnlyList<string>? names) =>
        names is { Count: >= 1 and <= 3 } &&
        names.All(name => !string.IsNullOrWhiteSpace(name)) &&
        names.Distinct(StringComparer.Ordinal).Count() == names.Count;

    private static string EncodeKeyComponent(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        return Uri.EscapeDataString(value);
    }

    private static Dictionary<string, AttributeValue> ReadMap(Dictionary<string, AttributeValue> item, string attribute) =>
        item.GetValueOrDefault(attribute)?.M ?? throw InvalidAttribute(attribute);

    private static string ReadText(Dictionary<string, AttributeValue> item, string attribute)
    {
        var value = item.GetValueOrDefault(attribute)?.S;
        return string.IsNullOrWhiteSpace(value) ? throw InvalidAttribute(attribute) : value;
    }

    private static long ReadNumber(Dictionary<string, AttributeValue> item, string attribute)
    {
        if (!long.TryParse(item.GetValueOrDefault(attribute)?.N, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            throw InvalidAttribute(attribute);

        return value;
    }

    private static InvalidDataException InvalidAttribute(string attribute) =>
        new($"The stored Match Planning item has an invalid or missing {attribute} attribute.");
}
