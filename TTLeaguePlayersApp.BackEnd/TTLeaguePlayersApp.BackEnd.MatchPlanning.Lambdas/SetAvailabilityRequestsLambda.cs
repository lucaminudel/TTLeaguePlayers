using Amazon.Lambda.Core;
using TTLeaguePlayersApp.BackEnd.MatchPlanning.DataStore;

namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.Lambdas;

public sealed class SetAvailabilityRequestsLambda(ILoggerObserver observer, IMatchPlanningDataTable dataTable)
{
    internal const string Operation = "SET AVAILABILITY REQUESTS";

    public Task<IReadOnlyList<MatchPlanningResult>> HandleAsync(
        LeagueSeasonDivisionTeam team, IReadOnlyList<AvailabilityRequest>? requests,
        Dictionary<string, string> userClaims, ILambdaContext context)
    {
        var validation = new MatchPlanningValidation();
        validation.ValidateTeam(team);
        validation.ValidateBatch(requests, request => request.Write);
        validation.ThrowIfInvalid();
        MatchPlanningSecurityCheck.LogDiagnostics(observer, context, userClaims, team, Operation, captainRequired: true);

        return MatchPlanningOperation.RunBatchAsync<SetAvailabilityRequestsLambda, AvailabilityRequest>(
            observer, context, userClaims, team, Operation, nameof(HandleAsync), requests!,
            request => request.Write.Fixture, request => WriteRequestAsync(team, request));
    }

    private async Task<MatchPlanningResult> WriteRequestAsync(LeagueSeasonDivisionTeam team, AvailabilityRequest request)
    {
        var write = request.Write;
        if (write.ExpectedVersion is not long expectedVersion)
        {
            if (!request.Requested)
                return new MatchPlanningResult.NoOp(write.Fixture, null);

            var plan = new MatchPlan(write.Fixture, write.MatchDateTime, true,
                new Dictionary<string, bool>(), null, null);
            var (success, current) = await dataTable.PutAsync(team, plan);
            return success
                ? new MatchPlanningResult.Saved(write.Fixture, new(write.MatchDateTime, 1))
                : MatchPlanningResult.FromConflict(write.Fixture, current);
        }

        var (version, currentFixture) = await dataTable.UpdateRequestAsync(team, write.Fixture,
            request.Requested, (write.MatchDateTime, expectedVersion));
        if (version is not long savedVersion)
            return MatchPlanningResult.FromConflict(write.Fixture, currentFixture);

        var savedLock = new SavedMatchPlanningLock(write.MatchDateTime, savedVersion);
        return !request.Requested && savedVersion == expectedVersion
            ? new MatchPlanningResult.NoOp(write.Fixture, savedLock)
            : new MatchPlanningResult.Saved(write.Fixture, savedLock);
    }
}
