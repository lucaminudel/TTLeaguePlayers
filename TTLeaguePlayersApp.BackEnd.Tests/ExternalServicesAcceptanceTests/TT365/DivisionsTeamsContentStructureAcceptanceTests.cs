using TTLeaguePlayersApp.BackEnd.Strategy.TT365;
using ScraperProxyClient = TTLeaguePlayersApp.BackEnd.Strategy.ScraperProxy.ScraperProxy;
using Xunit;

namespace TTLeaguePlayersApp.BackEnd.ExternalServicesAcceptanceTests.TT365;

public sealed class DivisionsTeamsContentStructureAcceptanceTests
{
    [Fact]
    public async Task FetchesATeamSelectorWithNamedDivisionsAndTeamsWithPositiveIds()
    {
        using var scraperProxy = new ScraperProxyClient();
        var fetcher = new CLTTLStrategy2026Fetcher(scraperProxy, ClttlLiveTestConfig.LoadStrategySources());
        var html = await fetcher.FetchDivisionsAndTeamsAsync();

        // The parser requires <select id="teamSelect"> with labeled <optgroup> children.
        // Each group needs <option> children with team names and positive integer values.
        var (divisions, teams) = new CLTTLStrategy2026Parser().ParseDivisionsAndTeams(html);

        Assert.NotEmpty(divisions);
        Assert.All(divisions.Values, division => Assert.NotEmpty(division.Teams));
        Assert.All(teams.Values, entry => Assert.True(entry.Id > 0));
    }
}
