namespace TTLeaguePlayersApp.BackEnd.MatchPlanning;

public sealed record MatchPlan(
    UniqueFixture Fixture,
    long MatchDateTime,
    bool AvailabilityRequested,
    IReadOnlyDictionary<string, bool> PlayersAvailability,
    IReadOnlyList<string>? MatchLineup,
    long? RetrievedVersion
);
