using System.Globalization;
using System.Text;
using Amazon;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;

namespace TTLeaguePlayersApp.BackEnd.Strategy.DataStore;

public sealed class StrategyCacheDataTable : IStrategyCacheDataTable, IDisposable
{
    private const string SnapshotKey = "SNAPSHOT";
    private const string RefreshLeaseKey = "REFRESH_LEASE";
    private const string PublishedAtAttribute = "publishedAt";
    private const string SchemaVersionAttribute = "schemaVersion";
    private const string PayloadAttribute = "payload";
    private const string RefreshOwnerAttribute = "refreshOwner";
    private const string RefreshLeaseUntilAttribute = "refreshLeaseUntil";
    private const string CurrentSchemaVersion = "2";
    private const int MaxItemSizeBytes = 400 * 1024;
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(60);

    private readonly AmazonDynamoDBClient _client;
    private readonly string _tableName;

    public StrategyCacheDataTable(Uri? localDynamoDbServiceUrl, RegionEndpoint? remoteDynamoDbRegion, string tablesNameSuffix)
    {
        _tableName = $"ttleague-strategy-{tablesNameSuffix}";
        _client = localDynamoDbServiceUrl is null
            ? new AmazonDynamoDBClient(new AmazonDynamoDBConfig { RegionEndpoint = remoteDynamoDbRegion })
            : new AmazonDynamoDBClient(new BasicAWSCredentials("local", "local"),
                new AmazonDynamoDBConfig { ServiceURL = localDynamoDbServiceUrl.ToString() });
    }

    public async Task<StrategySnapshot?> ReadSnapshotAsync(string league, string season, CancellationToken cancellationToken = default)
    {
        var response = await _client.GetItemAsync(new GetItemRequest
        {
            TableName = _tableName,
            Key = ItemKey(league, season, SnapshotKey),
            ConsistentRead = true
        }, cancellationToken);

        if (response.Item is not { Count: > 0 } item ||
            !item.TryGetValue(SchemaVersionAttribute, out var version) ||
            version.N != CurrentSchemaVersion)
            return null;

        var json = item.GetValueOrDefault(PayloadAttribute)?.S;
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("The Strategy snapshot is missing its JSON payload.");

        return new StrategySnapshot(json, ReadTimestamp(item, PublishedAtAttribute));
    }

    public async Task<StrategyRefreshLease> AcquireRefreshLeaseAsync(string league, string season, Guid owner, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var expiresAt = DateTimeOffset.FromUnixTimeMilliseconds(now.Add(LeaseDuration).ToUnixTimeMilliseconds());
        var item = ItemKey(league, season, RefreshLeaseKey);
        item[RefreshOwnerAttribute] = new AttributeValue { S = owner.ToString("N") };
        item[RefreshLeaseUntilAttribute] = Timestamp(expiresAt);

        try
        {
            await _client.PutItemAsync(new PutItemRequest
            {
                TableName = _tableName,
                Item = item,
                ConditionExpression = "attribute_not_exists(PK) OR #leaseUntil <= :now",
                ExpressionAttributeNames = new() { ["#leaseUntil"] = RefreshLeaseUntilAttribute },
                ExpressionAttributeValues = new() { [":now"] = Timestamp(now) },
                ReturnValuesOnConditionCheckFailure = ReturnValuesOnConditionCheckFailure.ALL_OLD
            }, cancellationToken);

            return new StrategyRefreshLease(owner, expiresAt);
        }
        catch (ConditionalCheckFailedException failure)
        {
            var priorLease = failure.Item;
            if (priorLease is null ||
                !Guid.TryParseExact(priorLease.GetValueOrDefault(RefreshOwnerAttribute)?.S, "N", out var priorOwner))
                throw new InvalidDataException("The existing Strategy refresh lease is missing a valid owner.", failure);

            return new StrategyRefreshLease(priorOwner, ReadTimestamp(priorLease, RefreshLeaseUntilAttribute));
        }
    }

    public async Task<bool> PublishSnapshotAsync(string league, string season, Guid owner, StrategySnapshot snapshot, CancellationToken cancellationToken = default)
    {
        var item = ItemKey(league, season, SnapshotKey);
        item[PublishedAtAttribute] = Timestamp(snapshot.PublishedAt);
        item[SchemaVersionAttribute] = new AttributeValue { N = CurrentSchemaVersion };
        item[PayloadAttribute] = new AttributeValue { S = snapshot.Json };

        // Numeric attributes use no more than one byte per digit plus one. Count that upper bound.
        var estimatedSizeBytes = item.Sum(attribute =>
            Encoding.UTF8.GetByteCount(attribute.Key) +
            (attribute.Value.S is { } value ? Encoding.UTF8.GetByteCount(value) : attribute.Value.N.Length + 1));
        if (estimatedSizeBytes > MaxItemSizeBytes)
            throw new StrategySnapshotTooLargeException(estimatedSizeBytes);

        var release = ReleaseRequest(league, season, owner);
        try
        {
            await _client.TransactWriteItemsAsync(new TransactWriteItemsRequest
            {
                TransactItems =
                [
                    new TransactWriteItem { Put = new Put { TableName = _tableName, Item = item } },
                    new TransactWriteItem
                    {
                        Delete = new Delete
                        {
                            TableName = release.TableName,
                            Key = release.Key,
                            ConditionExpression = release.ConditionExpression,
                            ExpressionAttributeNames = release.ExpressionAttributeNames,
                            ExpressionAttributeValues = release.ExpressionAttributeValues
                        }
                    }
                ]
            }, cancellationToken);

            return true;
        }
        catch (TransactionCanceledException failure) when (
            failure.CancellationReasons is [{ Code: "None" }, { Code: "ConditionalCheckFailed" }])
        {
            return false;
        }
    }

    public async Task<bool> ReleaseRefreshLeaseAsync(string league, string season, Guid owner, CancellationToken cancellationToken = default)
    {
        try
        {
            await _client.DeleteItemAsync(ReleaseRequest(league, season, owner), cancellationToken);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    public void Dispose() => _client.Dispose();

    private DeleteItemRequest ReleaseRequest(string league, string season, Guid owner) => new()
    {
        TableName = _tableName,
        Key = ItemKey(league, season, RefreshLeaseKey),
        ConditionExpression = "#owner = :owner",
        ExpressionAttributeNames = new() { ["#owner"] = RefreshOwnerAttribute },
        ExpressionAttributeValues = new() { [":owner"] = new AttributeValue { S = owner.ToString("N") } }
    };

    private static Dictionary<string, AttributeValue> ItemKey(string league, string season, string itemType) => new()
    {
        ["PK"] = new AttributeValue { S = $"LEAGUE#{Uri.EscapeDataString(league)}#SEASON#{Uri.EscapeDataString(season)}" },
        ["SK"] = new AttributeValue { S = itemType }
    };

    private static AttributeValue Timestamp(DateTimeOffset value) =>
        new() { N = value.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) };

    private static DateTimeOffset ReadTimestamp(Dictionary<string, AttributeValue> item, string attribute)
    {
        if (!long.TryParse(item.GetValueOrDefault(attribute)?.N, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            throw new InvalidDataException($"The Strategy cache item is missing a valid {attribute} timestamp.");

        return DateTimeOffset.FromUnixTimeMilliseconds(value);
    }
}
