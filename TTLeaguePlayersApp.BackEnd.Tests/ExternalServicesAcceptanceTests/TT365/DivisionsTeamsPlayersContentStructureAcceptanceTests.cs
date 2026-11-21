using System.Text.Json;
using TTLeaguePlayersApp.BackEnd.Strategy.TT365;
using ScraperProxyClient = TTLeaguePlayersApp.BackEnd.Strategy.ScraperProxy.ScraperProxy;
using Xunit;

namespace TTLeaguePlayersApp.BackEnd.ExternalServicesAcceptanceTests.TT365;

public sealed class DivisionsTeamsPlayersContentStructureAcceptanceTests
{
    [Fact]
    public async Task FetchesRosterArraysWithTheNamesRequiredByTheParser()
    {
        const string morpeth10TeamId = "75706";
        using var scraperProxy = new ScraperProxyClient();
        var fetcher = new CLTTLStrategy2026Fetcher(scraperProxy, ClttlLiveTestConfig.LoadStrategySources());

        // The roster parser requires a teamPlayers array with a name on each usable entry.
        // It reads name and teamName from otherPlayers entries when that array is available.
        using var document = JsonDocument.Parse(await fetcher.FetchTeamPlayersAsync(morpeth10TeamId));

        var root = document.RootElement;
        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        Assert.True(root.TryGetProperty("teamPlayers", out var teamPlayers), "Missing teamPlayers array.");
        Assert.Equal(JsonValueKind.Array, teamPlayers.ValueKind);
        Assert.NotEmpty(teamPlayers.EnumerateArray());
        Assert.All(teamPlayers.EnumerateArray(), player => AssertNonEmptyString(player, "name"));

        Assert.True(root.TryGetProperty("otherPlayers", out var otherPlayers), "Missing otherPlayers array.");
        Assert.Equal(JsonValueKind.Array, otherPlayers.ValueKind);
        Assert.All(otherPlayers.EnumerateArray(), player =>
        {
            AssertNonEmptyString(player, "name");
            AssertNonEmptyString(player, "teamName");
        });
    }

    private static void AssertNonEmptyString(JsonElement player, string propertyName)
    {
        Assert.Equal(JsonValueKind.Object, player.ValueKind);
        Assert.True(player.TryGetProperty(propertyName, out var property), $"Missing player field '{propertyName}'.");
        Assert.Equal(JsonValueKind.String, property.ValueKind);
        Assert.False(string.IsNullOrWhiteSpace(property.GetString()), $"Player field '{propertyName}' is empty.");
    }
}
