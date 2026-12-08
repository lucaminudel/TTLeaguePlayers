using TTLeaguePlayersApp.BackEnd.MatchPlanning.DataStore;

namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.Lambdas;

public sealed record StoredMatchPlan(
    UniqueFixture Fixture,
    long StoredMatchDateTime,
    long Version,
    bool AvailabilityRequested,
    IReadOnlyDictionary<string, bool> PlayersAvailability,
    IReadOnlyList<string>? MatchLineup)
{
    internal static StoredMatchPlan From(MatchPlan plan) => new(
        plan.Fixture,
        plan.MatchDateTime,
        plan.RetrievedVersion ?? throw new InvalidOperationException("A stored match plan must have a version."),
        plan.AvailabilityRequested,
        plan.PlayersAvailability,
        plan.MatchLineup);
}
