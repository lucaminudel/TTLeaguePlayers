using TTLeaguePlayersApp.BackEnd.Strategy.TT365;
using ScraperProxyClient = TTLeaguePlayersApp.BackEnd.Strategy.ScraperProxy.ScraperProxy;
using Xunit;

namespace TTLeaguePlayersApp.BackEnd.ExternalServicesAcceptanceTests.TT365;

public sealed class LeagueTablesContentStructureAcceptanceTests
{
    [Fact]
    public async Task FetchesNamedDivisionTablesWithTheRequiredStandingsColumnsAndRows()
    {
        using var scraperProxy = new ScraperProxyClient();
        var fetcher = new CLTTLStrategy2026Fetcher(scraperProxy, ClttlLiveTestConfig.LoadStrategySources());
        var html = await fetcher.FetchLeagueTablesAsync();

        // Each div.tt-table-section needs a named h3.tt-table-division-title and a table.tt-league-table.
        // The table needs Team, P, SF, SA, and Pts headers and matching tbody rows with team names and integer standings.
        var tables = new CLTTLStrategy2026Parser().ParseDivisionTables(html);

        Assert.NotEmpty(tables);
        Assert.All(tables.Values, table => Assert.NotEmpty(table.TeamsStanding));
    }
}
