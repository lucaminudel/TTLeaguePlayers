using System.Globalization;
using System.Text;

namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.DataStore;

internal static class MatchPlanningKey
{
    internal const string DateFormat = "yyyyMMdd";
    internal const string FixturePrefix = "FIXTURE";
    internal const char KeySeparator = '#';
    private const int MaximumTeamKeyBytes = 2048;
    private const int MaximumFixtureKeyBytes = 1024;

    internal static bool FitsTeam(LeagueSeasonDivisionTeam team) =>
        Encoding.UTF8.GetByteCount(EncodeTeam(team)) <= MaximumTeamKeyBytes;

    internal static bool FitsFixture(UniqueFixture fixture) =>
        Encoding.UTF8.GetByteCount(EncodeFixture(fixture)) <= MaximumFixtureKeyBytes;

    internal static string EncodeTeam(LeagueSeasonDivisionTeam team)
    {
        ArgumentNullException.ThrowIfNull(team);
        var league = KeyComponent(team.League, nameof(team.League));
        var season = KeyComponent(team.Season, nameof(team.Season));
        var division = KeyComponent(team.Division, nameof(team.Division));
        var teamName = KeyComponent(team.TeamName, nameof(team.TeamName));
        return string.Join(KeySeparator, "TEAM", league, season, division, teamName);
    }

    internal static string EncodeFixture(UniqueFixture address)
    {
        ArgumentNullException.ThrowIfNull(address);
        var home = KeyComponent(address.HomeTeam, nameof(address.HomeTeam));
        var away = KeyComponent(address.AwayTeam, nameof(address.AwayTeam));
        var date = address.MatchDate.ToString(DateFormat, CultureInfo.InvariantCulture);
        return string.Join(KeySeparator, FixturePrefix, home, away, date);
    }

    private static string KeyComponent(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        if (value.Contains(KeySeparator))
            throw new ArgumentException($"Match Planning key components cannot contain '{KeySeparator}'.", parameterName);
        return value;
    }
}
