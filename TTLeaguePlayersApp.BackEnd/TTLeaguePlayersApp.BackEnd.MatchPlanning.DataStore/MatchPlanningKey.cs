using System.Globalization;
using System.Text;

namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.DataStore;

internal static class MatchPlanningKey
{
    internal const string DateFormat = "yyyyMMdd";
    internal const string FixturePrefix = "FIXTURE";
    private const int MaximumTeamKeyBytes = 2048;
    private const int MaximumFixtureKeyBytes = 1024;

    internal static bool FitsTeam(LeagueSeasonDivisionTeam team) =>
        Encoding.UTF8.GetByteCount(EncodeTeam(team)) <= MaximumTeamKeyBytes;

    internal static bool FitsFixture(UniqueFixture fixture) =>
        Encoding.UTF8.GetByteCount(EncodeFixture(fixture)) <= MaximumFixtureKeyBytes;

    internal static string EncodeTeam(LeagueSeasonDivisionTeam team)
    {
        ArgumentNullException.ThrowIfNull(team);
        var league = EncodeComponent(team.League, nameof(team.League));
        var season = EncodeComponent(team.Season, nameof(team.Season));
        var division = EncodeComponent(team.Division, nameof(team.Division));
        var teamName = EncodeComponent(team.TeamName, nameof(team.TeamName));
        return $"TEAM#{league}#{season}#{division}#{teamName}";
    }

    internal static string EncodeFixture(UniqueFixture address)
    {
        ArgumentNullException.ThrowIfNull(address);
        var home = EncodeComponent(address.HomeTeam, nameof(address.HomeTeam));
        var away = EncodeComponent(address.AwayTeam, nameof(address.AwayTeam));
        var date = address.MatchDate.ToString(DateFormat, CultureInfo.InvariantCulture);
        return $"{FixturePrefix}#{home}#{away}#{date}";
    }

    private static string EncodeComponent(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        return Uri.EscapeDataString(value);
    }
}
