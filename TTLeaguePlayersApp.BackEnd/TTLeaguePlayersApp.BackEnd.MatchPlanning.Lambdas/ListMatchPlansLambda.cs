using Amazon.Lambda.Core;
using TTLeaguePlayersApp.BackEnd.MatchPlanning.DataStore;

namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.Lambdas;

public sealed class ListMatchPlansLambda(ILoggerObserver observer, IMatchPlanningDataTable dataTable)
{
    internal const string Operation = "LIST MATCH PLANS";

    public Task<IReadOnlyList<StoredMatchPlan>> HandleAsync(
        LeagueSeasonDivisionTeam team, Dictionary<string, string> userClaims, ILambdaContext context)
    {
        var validation = new MatchPlanningValidation();
        validation.ValidateTeam(team);
        validation.ThrowIfInvalid();
        MatchPlanningSecurityCheck.LogDiagnostics(observer, context, userClaims, team, Operation, captainRequired: false);

        return MatchPlanningOperation.RunAsync<ListMatchPlansLambda, IReadOnlyList<StoredMatchPlan>>(
            observer, context, userClaims, team, Operation, nameof(HandleAsync), async () =>
                (await dataTable.ListAsync(team)).Select(StoredMatchPlan.From).ToArray());
    }
}
