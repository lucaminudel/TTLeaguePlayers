using TTLeaguePlayersApp.BackEnd.Strategy.TT365;
using ScraperProxyClient = TTLeaguePlayersApp.BackEnd.Strategy.ScraperProxy.ScraperProxy;
using Xunit;

namespace TTLeaguePlayersApp.BackEnd.ExternalServicesAcceptanceTests.TT365;

public sealed class FixturesContentStructureAcceptanceTests
{
    [Fact]
    public async Task FetchesDivisionFixturesWithUsableWeeksTeamsAndScores()
    {
        using var scraperProxy = new ScraperProxyClient();
        var fetcher = new CLTTLStrategy2026Fetcher(scraperProxy, ClttlLiveTestConfig.LoadStrategySources());
        var html = await fetcher.FetchFixturesAsync();

        // Divisions start with h3.tt-potm-division-title. Each week needs a tt-fixture-week-header
        // with a tt-fixture-week-period date range and a tt-fixture-table with tbody rows, unless marked tt-fixture-skipped.
        // Each non-void row needs a tt-fixture-date cell, two tt-fixture-teamcell cells with tt-team-link names,
        // and a tt-fixture-score cell with tt-result-score-text, "vs", or a postponement or rearrangement badge.
        // When present, scorecards need tt-fixture-scorecard-home and tt-fixture-scorecard-away lists.
        // Each tt-fixture-scorecard-player entry needs a player name or forfeit marker and an integer tt-fixture-scorecard-score.
        var fixtures = new CLTTLStrategy2026Parser().ParseDivisionFixtures(html);

        Assert.NotEmpty(fixtures.Values.SelectMany(division => division));
    }
}
