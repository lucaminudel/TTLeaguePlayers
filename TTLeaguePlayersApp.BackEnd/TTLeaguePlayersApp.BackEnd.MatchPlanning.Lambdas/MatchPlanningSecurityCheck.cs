using System.Text.Json;
using Amazon.Lambda.Core;
using TTLeaguePlayersApp.BackEnd.Cognito;
using TTLeaguePlayersApp.BackEnd.Invites.DataStore;
using TTLeaguePlayersApp.BackEnd.MatchPlanning.DataStore;

namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.Lambdas;

internal static class MatchPlanningSecurityCheck
{
    internal static void LogDiagnostics(
        ILoggerObserver observer,
        ILambdaContext context,
        Dictionary<string, string> userClaims,
        LeagueSeasonDivisionTeam team,
        string operation,
        bool captainRequired,
        string? replyPlayerName = null)
    {
        try
        {
            Validate(team, userClaims, captainRequired, replyPlayerName);
        }
        catch (SecurityValidationException ex)
        {
            var parameters = MatchPlanningOperation.TeamParameters(team, operation);
            parameters["Message"] = string.Join(" ", ex.Errors);
            observer.OnSecurityError(ex, context, parameters, userClaims);
        }
    }

    private static void Validate(
        LeagueSeasonDivisionTeam team,
        Dictionary<string, string> userClaims,
        bool captainRequired,
        string? replyPlayerName)
    {
        if (!userClaims.TryGetValue("custom:active_seasons", out var json) || string.IsNullOrWhiteSpace(json))
            throw new SecurityValidationException(["The user has no active_seasons claim."]);

        List<ActiveSeason?>? seasons;
        try
        {
            seasons = JsonSerializer.Deserialize<List<ActiveSeason?>>(json);
        }
        catch (JsonException)
        {
            throw new SecurityValidationException(["The active_seasons claim is malformed."]);
        }

        var matchingMembers = (seasons ?? []).OfType<ActiveSeason>()
            .Where(season => MatchesTeam(season, team) &&
                (SameName(season.Role, nameof(Role.CAPTAIN)) ||
                 (!captainRequired && SameName(season.Role, nameof(Role.PLAYER)))))
            .ToList();

        if (matchingMembers.Count == 0)
            throw new SecurityValidationException(["The active_seasons claim has no membership for the planning team with the expected role."]);

        if (replyPlayerName is not null && !matchingMembers.Any(season =>
                string.Equals(season.PersonName, replyPlayerName, StringComparison.Ordinal)))
            throw new SecurityValidationException(["The submitted player_name differs from the planning team's person_name claim."]);
    }

    private static bool MatchesTeam(ActiveSeason season, LeagueSeasonDivisionTeam team) =>
        SameName(season.League, team.League) &&
        SameName(season.Season, team.Season) &&
        SameName(season.TeamDivision, team.Division) &&
        SameName(season.TeamName, team.TeamName);

    private static bool SameName(string? first, string? second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
}
