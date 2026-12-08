using System.Collections.ObjectModel;
using Amazon.Lambda.Core;
using TTLeaguePlayersApp.BackEnd.MatchPlanning.DataStore;

namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.Lambdas;

public sealed class UpdateMatchKickoffLambda(ILoggerObserver observer, IMatchPlanningDataTable dataTable)
{
    internal const string Operation = "UPDATE MATCH KICKOFF";

    public Task<MatchPlanningResult> HandleAsync(
        LeagueSeasonDivisionTeam team,
        UpdateMatchKickoffCommand command,
        Dictionary<string, string> userClaims,
        ILambdaContext context)
    {
        var validation = new MatchPlanningValidation();
        validation.ValidateTeam(team);
        validation.ValidateFixture(command.Fixture);
        validation.ValidateKickoff(command.OldMatchDateTime, "old_match_date_time");
        validation.ValidateKickoff(command.NewMatchDateTime, "new_match_date_time");
        validation.ValidateExpectedVersion(command.ExpectedVersion, incrementsVersion: true);
        validation.ThrowIfInvalid();
        MatchPlanningSecurityCheck.LogDiagnostics(observer, context, userClaims, team, Operation, captainRequired: false);

        return MatchPlanningOperation.RunAsync<UpdateMatchKickoffLambda, MatchPlanningResult>(
            observer, context, userClaims, team, Operation, nameof(HandleAsync), async () =>
            {
                var expected = new MatchPlan(command.Fixture, command.OldMatchDateTime, false,
                    ReadOnlyDictionary<string, bool>.Empty, null, command.ExpectedVersion);
                var (success, current) = await dataTable.UpdateKickoffAsync(team, expected, command.NewMatchDateTime);
                return success
                    ? new MatchPlanningResult.Saved(command.Fixture, new(command.NewMatchDateTime, command.ExpectedVersion + 1))
                    : MatchPlanningResult.FromConflict(command.Fixture, current);
            }, fixture: command.Fixture);
    }
}
