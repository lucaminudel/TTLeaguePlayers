namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.DataStore;

public sealed record MatchPlan(
    UniqueFixture Fixture,
    long MatchDateTime,
    bool? AvailabilityRequested,
    IReadOnlyDictionary<string, bool> PlayersAvailability,
    IReadOnlyList<string>? MatchLineup,
    long? RetrievedVersion
);
