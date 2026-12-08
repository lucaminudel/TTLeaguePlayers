using System.Collections.ObjectModel;
using Amazon.Lambda.Core;
using TTLeaguePlayersApp.BackEnd.MatchPlanning.DataStore;

namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.Lambdas;

public sealed class DeleteMatchPlanLambda(ILoggerObserver observer, IMatchPlanningDataTable dataTable)
{
    internal const string Operation = "DELETE MATCH PLAN";

    public Task<MatchPlanningResult> HandleAsync(
        LeagueSeasonDivisionTeam team,
        DeleteMatchPlanCommand command,
        Dictionary<string, string> userClaims,
        ILambdaContext context)
    {
        var validation = new MatchPlanningValidation();
        validation.ValidateTeam(team);
        validation.ValidateFixture(command.Fixture);
        validation.ValidateKickoff(command.OldMatchDateTime, "old_match_date_time");
        validation.ValidateExpectedVersion(command.ExpectedVersion, incrementsVersion: false);
        validation.ThrowIfInvalid();
        MatchPlanningSecurityCheck.LogDiagnostics(observer, context, userClaims, team, Operation, captainRequired: false);

        return MatchPlanningOperation.RunAsync<DeleteMatchPlanLambda, MatchPlanningResult>(
            observer, context, userClaims, team, Operation, nameof(HandleAsync), async () =>
            {
                var expected = new MatchPlan(command.Fixture, command.OldMatchDateTime, false,
                    ReadOnlyDictionary<string, bool>.Empty, null, command.ExpectedVersion);
                var (success, current) = await dataTable.DeleteAsync(team, expected);
                return success
                    ? new MatchPlanningResult.Deleted(command.Fixture)
                    : MatchPlanningResult.FromConflict(command.Fixture, current);
            }, fixture: command.Fixture);
    }
}
