using Amazon.Lambda.Core;
using TTLeaguePlayersApp.BackEnd.MatchPlanning.DataStore;

namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.Lambdas;

public sealed class SetMatchLineupLambda(ILoggerObserver observer, IMatchPlanningDataTable dataTable)
{
    internal const string Operation = "SET MATCH LINEUP";

    public Task<MatchPlanningResult> HandleAsync(
        LeagueSeasonDivisionTeam team, MatchLineupCommand command,
        Dictionary<string, string> userClaims, ILambdaContext context)
    {
        var validation = new MatchPlanningValidation();
        validation.ValidateTeam(team);
        validation.ValidateLineup(command);
        validation.ThrowIfInvalid();
        MatchPlanningSecurityCheck.LogDiagnostics(observer, context, userClaims, team, Operation, captainRequired: true);

        return MatchPlanningOperation.RunAsync<SetMatchLineupLambda, MatchPlanningResult>(
            observer, context, userClaims, team, Operation, nameof(HandleAsync), async () =>
            {
                var write = command.Write;
                if (write.ExpectedVersion is null)
                {
                    var plan = new MatchPlan(write.Fixture, write.MatchDateTime, false,
                        new Dictionary<string, bool>(), command.PlayerNames, null);
                    var (success, current) = await dataTable.PutAsync(team, plan);
                    return success
                        ? new MatchPlanningResult.Saved(write.Fixture, new(write.MatchDateTime, 1))
                        : MatchPlanningResult.FromConflict(write.Fixture, current);
                }

                var (version, conflict) = await dataTable.UpdateLineupAsync(team, write.Fixture,
                    command.PlayerNames, (write.MatchDateTime, write.ExpectedVersion.Value));
                return version is null
                    ? MatchPlanningResult.FromConflict(write.Fixture, conflict)
                    : new MatchPlanningResult.Saved(write.Fixture, new(write.MatchDateTime, version.Value));
            }, fixture: command.Write.Fixture);
    }
}
