using System.Globalization;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using TTLeaguePlayersApp.BackEnd.Strategy.ScraperProxy;
using TTLeaguePlayersApp.BackEnd.Strategy.TT365;
using Xunit;

namespace TTLeaguePlayersApp.BackEnd.ExternalServicesAcceptanceTests.TT365;

public sealed class RankingContentStructureAcceptanceTests
{
    [Fact]
    public async Task FetchesEachRankingPageOnceAndFindsTheStructuresRequiredByTheParser()
    {
        using var scraperProxy = new CountingScraperProxy();
        var parser = new CLTTLStrategy2026Parser();
        var processor = new CLTTLStrategy2026Processor(scraperProxy, ClttlLiveTestConfig.LoadStrategySources());

        // The player parser reads tt-ranking-table rows with tt-ranking-col-name and tt-ranking-col-current cells.
        // It reads the numeric member ID from the name link when present.
        var (players, _) = await processor.GetAllRankingPlayers();
        var pages = scraperProxy.ResponseBodies;

        Assert.NotEmpty(pages);
        Assert.NotEmpty(scraperProxy.RequestedUrls);
        Assert.Equal(scraperProxy.RequestedUrls.Count, scraperProxy.RequestedUrls.Distinct().Count());
        Assert.NotEmpty(players);

        foreach (var pageHtml in pages)
        {
            // Metadata needs last-updated and period-ending dates, the displayed player range and total,
            // and a pagination element with numbered links, an active page, and a next link with a p query parameter.
            Assert.True(parser.TryParseRankingPageMetadata(pageHtml, out var metadata),
                "Ranking pages must have parseable dates, player ranges, and pagination.");
            Assert.NotNull(metadata);

            var document = new HtmlDocument();
            document.LoadHtml(pageHtml);
            var table = document.DocumentNode.SelectSingleNode(
                "//*[contains(concat(' ', normalize-space(@class), ' '), ' tt-ranking-table ')]");
            Assert.NotNull(table);

            var rows = table!.SelectNodes(".//tr[td]");
            Assert.NotNull(rows);
            Assert.NotEmpty(rows!);
            var foundMemberLink = false;
            foreach (var row in rows)
            {
                var nameCell = row.SelectSingleNode("./td[contains(concat(' ', normalize-space(@class), ' '), ' tt-ranking-col-name ')]");
                Assert.NotNull(nameCell);
                var name = HtmlEntity.DeEntitize(nameCell!.InnerText).Trim();
                Assert.NotEmpty(name);
                if (name.Equals("Hidden", StringComparison.OrdinalIgnoreCase))
                    continue;

                var currentCell = row.SelectSingleNode("./td[contains(concat(' ', normalize-space(@class), ' '), ' tt-ranking-col-current ')]");
                Assert.NotNull(currentCell);
                Assert.True(int.TryParse(
                    currentCell!.InnerText.Trim().Replace(",", string.Empty, StringComparison.Ordinal),
                    NumberStyles.None, CultureInfo.InvariantCulture, out _));

                var memberLink = nameCell.SelectSingleNode(".//a[@href]");
                var id = Regex.Match(memberLink?.GetAttributeValue("href", string.Empty) ?? string.Empty,
                    @"(?:\?|&)id=(\d+)(?:&|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                foundMemberLink |= int.TryParse(id.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out _);
            }

            Assert.True(foundMemberLink, "Each ranking page must have a player with a parseable member ID.");
        }
    }

    private sealed class CountingScraperProxy : IScraperProxy, IDisposable
    {
        private readonly ScraperProxy _inner = new();

        public List<Uri> RequestedUrls { get; } = [];

        public List<string> ResponseBodies { get; } = [];

        public async Task<string> FetchAsync(Uri uri)
        {
            RequestedUrls.Add(uri);
            var response = await _inner.FetchAsync(uri);
            ResponseBodies.Add(response);
            return response;
        }

        public void Dispose() => _inner.Dispose();
    }
}
