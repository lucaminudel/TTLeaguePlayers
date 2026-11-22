using TTLeaguePlayersApp.BackEnd.Configuration.DataStore;

namespace TTLeaguePlayersApp.BackEnd.Strategy.Lambdas;

internal static class StrategyRequestValidation
{
    public static ActiveSeasonStrategyConfig GetConfiguredSeason(
        IReadOnlyList<ActiveSeasonStrategyConfig> activeSeasons,
        string? league,
        string? season)
    {
        return activeSeasons.FirstOrDefault(config =>
                   string.Equals(config.League, league) &&
                   string.Equals(config.Season, season) &&
                   !string.IsNullOrWhiteSpace(config.CustomStrategyProcessor))
               ?? throw new StrategySeasonNotFoundException($"No strategy is configured for league '{league}' and season '{season}'.");
    }

}
