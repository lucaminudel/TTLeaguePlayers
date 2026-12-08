using Amazon.Lambda.Core;
using TTLeaguePlayersApp.BackEnd.MatchPlanning.DataStore;

namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.Lambdas;

public sealed class SubmitAvailabilityRepliesLambda(ILoggerObserver observer, IMatchPlanningDataTable dataTable)
{
    internal const string Operation = "SUBMIT AVAILABILITY REPLIES";

    public Task<IReadOnlyList<MatchPlanningResult>> HandleAsync(
        LeagueSeasonDivisionTeam team, string playerName, IReadOnlyList<AvailabilityReply>? replies,
        Dictionary<string, string> userClaims, ILambdaContext context)
    {
        var validation = new MatchPlanningValidation();
        validation.ValidateTeam(team);
        validation.ValidatePlayerName(playerName);
        validation.ValidateBatch(replies, reply => reply.Write);
        validation.ThrowIfInvalid();
        MatchPlanningSecurityCheck.LogDiagnostics(observer, context, userClaims, team, Operation,
            captainRequired: false, replyPlayerName: playerName);

        return MatchPlanningOperation.RunBatchAsync<SubmitAvailabilityRepliesLambda, AvailabilityReply>(
            observer, context, userClaims, team, Operation, nameof(HandleAsync), replies!,
            reply => reply.Write.Fixture, reply => WriteReplyAsync(team, playerName, reply));
    }

    private async Task<MatchPlanningResult> WriteReplyAsync(
        LeagueSeasonDivisionTeam team, string playerName, AvailabilityReply reply)
    {
        var write = reply.Write;
        if (write.ExpectedVersion is not long expectedVersion)
        {
            var plan = new MatchPlan(write.Fixture, write.MatchDateTime, false,
                new Dictionary<string, bool> { [playerName] = reply.Available }, null, null);
            var (success, current) = await dataTable.PutAsync(team, plan);
            return success
                ? new MatchPlanningResult.Saved(write.Fixture, new(write.MatchDateTime, 1))
                : MatchPlanningResult.FromConflict(write.Fixture, current);
        }

        var (version, currentFixture) = await dataTable.UpdateReplyAsync(team, write.Fixture,
            playerName, reply.Available, (write.MatchDateTime, expectedVersion));
        return version is long savedVersion
            ? new MatchPlanningResult.Saved(write.Fixture, new(write.MatchDateTime, savedVersion))
            : MatchPlanningResult.FromConflict(write.Fixture, currentFixture);
    }
}
