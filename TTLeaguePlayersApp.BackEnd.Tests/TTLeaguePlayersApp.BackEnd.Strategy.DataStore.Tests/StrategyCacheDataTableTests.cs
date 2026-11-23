using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Xunit;

namespace TTLeaguePlayersApp.BackEnd.Strategy.DataStore.Tests;

public sealed class StrategyCacheDataTableTests : IAsyncLifetime
{
    private const string League = "CLTTL";
    private static readonly DateTimeOffset Now = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);

    private readonly string _season = $"strategy-test-{Guid.NewGuid():N}";
    private readonly StrategyCacheDataTable _table;
    private readonly AmazonDynamoDBClient _client;
    private readonly string _tableName;

    public StrategyCacheDataTableTests()
    {
        var config = new Configuration.DataStore.Loader().GetEnvironmentVariables().DynamoDB;
        var localUrl = config.ServiceLocalUrl;
        if (localUrl is null || config.TablesNameSuffix is not ("dev" or "test"))
            throw new InvalidOperationException("Strategy cache datastore tests require a local dev or test table.");

        var loopbackUrl = new UriBuilder(localUrl) { Host = "127.0.0.1" }.Uri;
        _tableName = $"ttleague-strategy-{config.TablesNameSuffix}";
        _table = new StrategyCacheDataTable(loopbackUrl, null, config.TablesNameSuffix);
        _client = new AmazonDynamoDBClient(new BasicAWSCredentials("local", "local"),
            new AmazonDynamoDBConfig { ServiceURL = loopbackUrl.ToString() });
    }

    [Fact]
    public async Task PublishSnapshot_ReplacesTheStoredJsonAndReleasesTheLease()
    {
        var initialSnapshot = await _table.ReadSnapshotAsync(League, _season);
        Assert.Null(initialSnapshot);
        var firstOwner = Guid.NewGuid();

        // Act
        await _table.AcquireRefreshLeaseAsync(League, _season, firstOwner, Now);

        var firstSnapshot = Snapshot("Morpeth 9", Now.AddSeconds(1));
        var firstPublished = await _table.PublishSnapshotAsync(League, _season, firstOwner, firstSnapshot);
        var storedFirstSnapshot = await _table.ReadSnapshotAsync(League, _season);
        Assert.True(firstPublished);
        Assert.Equal(firstSnapshot, storedFirstSnapshot);


        var secondOwner = Guid.NewGuid();
        var secondClaimAt = Now.AddSeconds(2);

        // Act
        var secondLease = await _table.AcquireRefreshLeaseAsync(League, _season, secondOwner, secondClaimAt);

        Assert.Equal(new StrategyRefreshLease(secondOwner, secondClaimAt.AddSeconds(60)), secondLease);


        var replacement = Snapshot("Morpeth 10", secondClaimAt.AddSeconds(1));

        // Act
        var published = await _table.PublishSnapshotAsync(League, _season, secondOwner, replacement);
        var storedReplacement = await _table.ReadSnapshotAsync(League, _season);

        Assert.True(published);
        Assert.Equal(replacement, storedReplacement);
    }

    [Fact]
    public async Task ReadSnapshot_ReturnsStoredSnapshotWhileRefreshLeaseIsActive()
    {
        var publisher = Guid.NewGuid();
        var expected = Snapshot("Morpeth 9", Now.AddSeconds(1));

        // Act
        await _table.AcquireRefreshLeaseAsync(League, _season, publisher, Now);
        await _table.PublishSnapshotAsync(League, _season, publisher, expected);


        var owner = Guid.NewGuid();
        
        
        // Act
        var lease = await _table.AcquireRefreshLeaseAsync(League, _season, owner, Now.AddSeconds(2));
        var actual = await _table.ReadSnapshotAsync(League, _season);
        var competingLease = await _table.AcquireRefreshLeaseAsync(League, _season, Guid.NewGuid(), Now.AddSeconds(3));



        Assert.Equal(expected, actual);
        Assert.Equal(owner, lease.Owner);
        Assert.Equal(lease, competingLease);
    }

    [Fact]
    public async Task AcquireRefreshLease_ConcurrentContendersSeeTheSameOwnerAndDeadline()
    {
        var firstOwner = Guid.NewGuid();
        var secondOwner = Guid.NewGuid();
        var claimAt = Now.AddTicks(1);

        // Act
        var leases = await Task.WhenAll(
            _table.AcquireRefreshLeaseAsync(League, _season, firstOwner, claimAt),
            _table.AcquireRefreshLeaseAsync(League, _season, secondOwner, claimAt));

        Assert.Contains(leases[0].Owner, new[] { firstOwner, secondOwner });
        Assert.Equal(Now.AddSeconds(60), leases[0].ExpiresAt);
        Assert.Equal(leases[0], leases[1]);
    }

    [Fact]
    public async Task AcquireRefreshLease_AllowsTakeoverAtExactExpiry()
    {
        var firstOwner = Guid.NewGuid();
        var secondOwner = Guid.NewGuid();
        var initialLease = await _table.AcquireRefreshLeaseAsync(League, _season, firstOwner, Now);

        // Act
        var blockedLease = await _table.AcquireRefreshLeaseAsync(League, _season, secondOwner, initialLease.ExpiresAt.AddMilliseconds(-1));

        Assert.Equal(initialLease, blockedLease);



        // Act
        var replacement = await _table.AcquireRefreshLeaseAsync(League, _season, secondOwner, initialLease.ExpiresAt);

        Assert.Equal(new StrategyRefreshLease(secondOwner, initialLease.ExpiresAt.AddSeconds(60)), replacement);
    }

    [Fact]
    public async Task PublishAndRelease_CannotAlterSnapshotOrLeaseOnceAnotherOwnerTakesOver()
    {
        var originalOwner = Guid.NewGuid();

        // Act
        await _table.AcquireRefreshLeaseAsync(League, _season, originalOwner, Now);

        var originalSnapshot = Snapshot("Morpeth 9", Now.AddSeconds(1));



        // Act
        var originalPublished = await _table.PublishSnapshotAsync(League, _season, originalOwner, originalSnapshot);

        Assert.True(originalPublished);


        var lateOwner = Guid.NewGuid();



        // Act
        var lateLease = await _table.AcquireRefreshLeaseAsync(League, _season, lateOwner, Now.AddSeconds(10));

        var successor = Guid.NewGuid();



        // Act
        var replacement = await _table.AcquireRefreshLeaseAsync(League, _season, successor, lateLease.ExpiresAt);
        var latePublished = await _table.PublishSnapshotAsync(League, _season, lateOwner, Snapshot("Old result", replacement.ExpiresAt));
        var lateReleased = await _table.ReleaseRefreshLeaseAsync(League, _season, lateOwner);
        var storedSnapshot = await _table.ReadSnapshotAsync(League, _season);


        Assert.False(latePublished);
        Assert.False(lateReleased);
        Assert.Equal(originalSnapshot, storedSnapshot);

        
        
        // Act
        var observed = await _table.AcquireRefreshLeaseAsync(League, _season, Guid.NewGuid(), lateLease.ExpiresAt.AddMilliseconds(1));

        Assert.Equal(replacement, observed);



        // Act
        var successorReleased = await _table.ReleaseRefreshLeaseAsync(League, _season, successor);

        Assert.True(successorReleased);
    }

    [Fact]
    public async Task PublishSnapshot_RejectsAnOversizeUtf8ItemBeforeChangingTheSnapshotOrLease()
    {
        var originalOwner = Guid.NewGuid();

        // Act
        await _table.AcquireRefreshLeaseAsync(League, _season, originalOwner, Now);


        var originalSnapshot = Snapshot("Morpeth 9", Now.AddSeconds(1));


        // Act
        var originalPublished = await _table.PublishSnapshotAsync(League, _season, originalOwner, originalSnapshot);

        Assert.True(originalPublished);



        var owner = Guid.NewGuid();

        // Act
        var lease = await _table.AcquireRefreshLeaseAsync(League, _season, owner, Now.AddSeconds(2));


        var oversize = Snapshot(new string('é', 205_000), Now.AddSeconds(3));



        // Act
        var failure = await Assert.ThrowsAsync<StrategySnapshotTooLargeException>(
            () => _table.PublishSnapshotAsync(League, _season, owner, oversize));

        Assert.True(failure.EstimatedItemSizeBytes > 400 * 1024);


        // Act
        var storedSnapshot = await _table.ReadSnapshotAsync(League, _season);
        Assert.Equal(originalSnapshot, storedSnapshot);


        // Act
        var observed = await _table.AcquireRefreshLeaseAsync(League, _season, Guid.NewGuid(), Now.AddSeconds(4));

        Assert.Equal(lease, observed);


        // Act
        var released = await _table.ReleaseRefreshLeaseAsync(League, _season, owner);
        Assert.True(released);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("3")]
    public async Task ReadSnapshot_UnsupportedSchemaIsACacheMiss(string schemaVersion)
    {
        var item = Key("SNAPSHOT");
        item["schemaVersion"] = new AttributeValue { N = schemaVersion };
        item["publishedAt"] = new AttributeValue { N = "0" };
        item["payload"] = new AttributeValue { S = "{\"Division 4\":{}}" };


        // Act
        await _client.PutItemAsync(new PutItemRequest { TableName = _tableName, Item = item });

        // Act
        var snapshot = await _table.ReadSnapshotAsync(League, _season);

        Assert.Null(snapshot);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        try
        {
            await _client.DeleteItemAsync(new DeleteItemRequest { TableName = _tableName, Key = Key("SNAPSHOT") });
            await _client.DeleteItemAsync(new DeleteItemRequest { TableName = _tableName, Key = Key("REFRESH_LEASE") });
        }
        finally
        {
            _table.Dispose();
            _client.Dispose();
        }
    }

    private Dictionary<string, AttributeValue> Key(string itemType) => new()
    {
        ["PK"] = new AttributeValue { S = $"LEAGUE#{League}#SEASON#{_season}" },
        ["SK"] = new AttributeValue { S = itemType }
    };

    private static StrategySnapshot Snapshot(string team, DateTimeOffset publishedAt) =>
        new("{\"Division 4\":{\"teams\":{\"" + team + "\":{\"players\":{}}}}}", publishedAt);
}
