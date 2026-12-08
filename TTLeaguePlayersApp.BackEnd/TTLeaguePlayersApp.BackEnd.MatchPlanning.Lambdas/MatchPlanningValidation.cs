using TTLeaguePlayersApp.BackEnd.MatchPlanning.DataStore;

namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.Lambdas;

internal sealed class MatchPlanningValidation
{
    private static readonly long MinimumKickoff = DateTimeOffset.MinValue.ToUnixTimeSeconds();
    private static readonly long MaximumKickoff = DateTimeOffset.MaxValue.ToUnixTimeSeconds();

    private readonly List<string> _errors = [];

    internal void ValidateTeam(LeagueSeasonDivisionTeam team)
    {
        var initialErrorCount = _errors.Count;
        RequireText(team.League, "league");
        RequireText(team.Season, "season");
        RequireText(team.Division, "division");
        RequireText(team.TeamName, "team_name");
        if (_errors.Count == initialErrorCount && !MatchPlanningKey.FitsTeam(team))
            _errors.Add("The encoded team address is too long.");
    }

    internal bool ValidateFixture(UniqueFixture? fixture, string prefix = "")
    {
        if (fixture is null)
        {
            _errors.Add($"{prefix}fixture address is required.");
            return false;
        }

        var initialErrorCount = _errors.Count;
        RequireText(fixture.HomeTeam, prefix + "home_team");
        RequireText(fixture.AwayTeam, prefix + "away_team");
        if (_errors.Count == initialErrorCount && !MatchPlanningKey.FitsFixture(fixture))
            _errors.Add($"{prefix}fixture address is too long when encoded.");

        return _errors.Count == initialErrorCount;
    }

    internal void ValidateKickoff(long kickoff, string field)
    {
        if (kickoff < MinimumKickoff || kickoff > MaximumKickoff)
            _errors.Add($"{field} must be a representable Unix timestamp in seconds.");
    }

    internal void ValidateExpectedVersion(long version, bool incrementsVersion, string prefix = "")
    {
        if (version <= 0)
            _errors.Add($"{prefix}expected_version must be positive.");
        else if (incrementsVersion && version == long.MaxValue)
            _errors.Add($"{prefix}expected_version cannot be incremented.");
    }

    internal void ValidateBatch<T>(IReadOnlyList<T>? items, Func<T, MatchPlanningWrite> selectWrite)
        where T : class
    {
        if (items is null || items.Count == 0)
        {
            _errors.Add("fixtures must contain at least one entry.");
            return;
        }

        var addresses = new HashSet<UniqueFixture>();
        for (var index = 0; index < items.Count; index++)
        {
            var entry = items[index];
            var prefix = $"fixtures[{index}].";
            var write = entry is null ? null : selectWrite(entry);
            if (write?.Fixture is not { } fixture)
                _errors.Add($"fixtures[{index}] must contain a fixture address.");
            else if (ValidateFixture(fixture, prefix) && !addresses.Add(fixture))
                _errors.Add($"fixtures[{index}] repeats a fixture address.");

            if (write is not null)
                ValidateWriteLock(write, prefix);
        }
    }

    internal void ValidatePlayerName(string playerName) => RequireText(playerName, "player_name");

    internal void ValidateLineup(MatchLineupCommand command)
    {
        ValidateFixture(command.Write.Fixture);
        ValidateWriteLock(command.Write, "");
        var names = command.PlayerNames;
        if (names is not { Count: >= 1 and <= 3 } ||
            names.Any(string.IsNullOrWhiteSpace) ||
            names.Distinct(StringComparer.Ordinal).Count() != names.Count)
        {
            _errors.Add("player_names must contain one to three distinct, nonblank names.");
        }
    }

    internal void ThrowIfInvalid()
    {
        if (_errors.Count > 0)
            throw new ValidationException(_errors);
    }

    private void ValidateWriteLock(MatchPlanningWrite write, string prefix)
    {
        ValidateKickoff(write.MatchDateTime, prefix + "match_date_time");
        if (write.ExpectedVersion is long version)
            ValidateExpectedVersion(version, incrementsVersion: true, prefix);
    }

    private void RequireText(string value, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
            _errors.Add($"{field} is required.");
    }
}
