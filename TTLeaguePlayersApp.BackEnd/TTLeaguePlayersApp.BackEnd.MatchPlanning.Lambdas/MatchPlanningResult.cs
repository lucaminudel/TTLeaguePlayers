using TTLeaguePlayersApp.BackEnd.MatchPlanning.DataStore;

namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.Lambdas;

public abstract record MatchPlanningResult(UniqueFixture Fixture)
{
    public sealed record Saved(UniqueFixture Fixture, SavedMatchPlanningLock Lock) : MatchPlanningResult(Fixture);

    public sealed record NoOp(UniqueFixture Fixture, SavedMatchPlanningLock? Lock) : MatchPlanningResult(Fixture);

    public sealed record Conflict(UniqueFixture Fixture, StoredMatchPlan? CurrentFixture) : MatchPlanningResult(Fixture);

    public sealed record Deleted(UniqueFixture Fixture) : MatchPlanningResult(Fixture);

    internal static Conflict FromConflict(UniqueFixture fixture, MatchPlan? current) =>
        new(fixture, current is null ? null : StoredMatchPlan.From(current));
}
