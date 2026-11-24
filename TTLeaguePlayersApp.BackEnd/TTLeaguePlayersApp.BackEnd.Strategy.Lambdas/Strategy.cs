using System.Text.Json;
using System.Text.Json.Nodes;
using TTLeaguePlayersApp.BackEnd.Cognito;

namespace TTLeaguePlayersApp.BackEnd.Strategy.Lambdas;

internal static class Strategy
{

    public static void CheckClaims(ILoggerObserver observer, Amazon.Lambda.Core.ILambdaContext context,
        Dictionary<string, string> claims, string league, string season, string division, string? team)
    {
        try
        {
            var active = claims.TryGetValue("custom:active_seasons", out var json)
                ? JsonSerializer.Deserialize<List<ActiveSeason?>>(json) : null;
            if (active?.Any(entry => entry is not null &&
                string.Equals(entry.League, league) &&
                string.Equals(entry.Season, season) &&
                string.Equals(entry.TeamDivision, division) &&
                (team is null || string.Equals(entry.TeamName, team))) == true)
                return;
        }
        catch (JsonException)
        {
        }
        observer.OnSecurityError(new SecurityValidationException(["The requested Strategy selection was not found in active seasons."]), context);
    }
    public static JsonObject CreateTeamComparisonJsonBody(StrategyCacheResult result, string divisionName, string teamName, string opponentName)
    {
        return Create(result, divisionName, teamName, opponentName);
    }

    public static JsonObject CreateTableProjectionsonBody(StrategyCacheResult result, string divisionName)
    {
        return Create(result, divisionName, null, null);
    }

    private static JsonObject Create(StrategyCacheResult result, string divisionName, string? teamName, string? opponentName)
    {
        var divisions = JsonNode.Parse(result.Json!)?.AsObject() ?? throw new InvalidDataException("Invalid Strategy snapshot.");
        var divisionKey = FindKey(divisions, divisionName);
        var division = divisions[divisionKey]?.AsObject() ?? throw new InvalidDataException("Invalid Strategy division.");
        var teams = division["teams"]?.AsObject() ?? throw new InvalidDataException("Invalid Strategy teams.");

        if (teamName is not null && opponentName is not null)
        {
            var first = FindKey(teams, teamName);
            var second = FindKey(teams, opponentName);
            if (string.Equals(first, second, StringComparison.OrdinalIgnoreCase))
                throw new ValidationException(["The teams must be different."]);
            foreach (var key in teams.Select(pair => pair.Key).Where(key => key != first && key != second).ToArray())
                teams.Remove(key);
        }
        else
        {
            foreach (var team in teams.Select(pair => pair.Value?.AsObject() ?? throw new InvalidDataException("Invalid Strategy team.")))
                foreach (var key in team.Select(pair => pair.Key)
                    .Where(key => key is not ("recentStrengthGroup" or "finalPointsForecast" or "recentWinsPercentage" or "recentStrength"))
                    .ToArray())
                    team[key] = null;
        }

        foreach (var key in division.Select(pair => pair.Key).Where(key => key is not ("name" or "strengthGroupsCount" or "teams")).ToArray())
            division[key] = null;
        foreach (var key in divisions.Select(pair => pair.Key).Where(key => key != divisionKey).ToArray())
            divisions.Remove(key);

        var hours = Math.Max(0, Math.Floor((result.ExpiresAt!.Value - DateTimeOffset.UtcNow).TotalHours * 1000) / 1000);
        return new JsonObject { ["league"] = result.League, ["season"] = result.Season, ["cache_expires_in_hours"] = hours, ["divisions"] = divisions };
    }

    private static string FindKey(JsonObject dictionary, string name) =>
        dictionary.Select(pair => pair.Key).FirstOrDefault(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
        ?? throw new StrategySelectionNotFoundException();


}
