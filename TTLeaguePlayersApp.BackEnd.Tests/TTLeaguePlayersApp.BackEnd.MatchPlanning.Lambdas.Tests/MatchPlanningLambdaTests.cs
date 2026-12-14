using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.Lambda.TestUtilities;
using TTLeaguePlayersApp.BackEnd.Cognito;
using TTLeaguePlayersApp.BackEnd.MatchPlanning;
using TTLeaguePlayersApp.BackEnd.MatchPlanning.DataStore;
using TTLeaguePlayersApp.BackEnd.MatchPlanning.Lambdas;
using Xunit;

namespace TTLeaguePlayersApp.BackEnd.Tests.MatchPlanning.Lambdas;

public class MatchPlanningLambdaTests
{
    private const long SavedKickoff = 1791405000;
    private const long MovedKickoff = SavedKickoff + 5400;
    private const long CurrentVersion = 7;
    private const string PlayerName = "Morgan Lee";

    private static readonly LeagueSeasonDivisionTeam Team = new("CLTTL", "2026", "Division One", "Fusion 2 Jr");
    private static readonly UniqueFixture Fixture = new("Fusion 2 Jr", "Fusion 4", new DateOnly(2026, 10, 7));
    private static readonly UniqueFixture ReturnFixture = Fixture with { MatchDate = new DateOnly(2027, 1, 6) };
    private static readonly UniqueFixture OtherOpponent = Fixture with { AwayTeam = "Fusion 3" };

    private readonly FakeMatchPlanningTable _table = new();
    private readonly SpyLoggerObserver _observer = new();
    private readonly TestLambdaContext _context = new();

    [Theory]
    [InlineData("PLAYER")]
    [InlineData("captain")]
    public async Task ListReturnsTheSameStoredPlanningFieldsForEitherTeamRole(string role)
    {
        var plan = StoredPlan();
        _table.List = team => team == Team ? [plan] : [];
        var lambda = new ListMatchPlansLambda(_observer, _table);

        var result = Assert.Single(await lambda.HandleAsync(Team, Claims(role), _context));

        AssertSnapshot(plan, result);
        Assert.Empty(_observer.SecurityErrors);
        var completion = Assert.Single(_observer.RuntimeRegularEvents);
        Assert.Equal("LIST MATCH PLANS COMPLETED", completion.EventName);
        var source = Assert.Single(_observer.RuntimeRegularSources);
        Assert.Equal(nameof(ListMatchPlansLambda), source["Class"]);
        Assert.Equal(nameof(ListMatchPlansLambda.HandleAsync), source["Method"]);
        Assert.Equal(Team.League, completion.Parameters!["League"]);
        Assert.Equal(Team.Season, completion.Parameters["Season"]);
        Assert.Equal(Team.Division, completion.Parameters["Division"]);
        Assert.Equal(Team.TeamName, completion.Parameters["TeamName"]);
    }

    [Fact]
    public async Task ListReturnsAnEmptyPartitionWithoutCreatingAPlan()
    {
        _table.List = _ => [];
        var lambda = new ListMatchPlansLambda(_observer, _table);

        Assert.Empty(await lambda.HandleAsync(Team, Claims(), _context));
    }

    [Theory]
    [InlineData("CLUB_MANAGER", "Fusion 2 Jr")]
    [InlineData("CAPTAIN", "Different team")]
    public async Task ListLogsWrongRoleOrTeamButReturnsTheStoredPlan(string role, string claimTeam)
    {
        _table.List = _ => [StoredPlan()];
        var lambda = new ListMatchPlansLambda(_observer, _table);

        Assert.Single(await lambda.HandleAsync(Team, Claims(role, claimTeam), _context));
        Assert.IsType<SecurityValidationException>(Assert.Single(_observer.SecurityErrors));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("[]")]
    [InlineData("[null]")]
    [InlineData("{")]
    public async Task ListLogsMissingOrMalformedMembershipAndStillReads(string? membershipClaim)
    {
        _table.List = _ => [StoredPlan()];
        var claims = new Dictionary<string, string>();
        if (membershipClaim is not null)
            claims["custom:active_seasons"] = membershipClaim;
        var lambda = new ListMatchPlansLambda(_observer, _table);

        Assert.Single(await lambda.HandleAsync(Team, claims, _context));
        Assert.IsType<SecurityValidationException>(Assert.Single(_observer.SecurityErrors));
    }

    [Theory]
    [InlineData(null, "The user has no active_seasons claim.")]
    [InlineData("{", "The active_seasons claim is malformed.")]
    public async Task SecurityLogIdentifiesTheOperationAndClaimProblem(string? membershipClaim, string message)
    {
        _table.List = _ => [];
        var claims = new Dictionary<string, string>();
        if (membershipClaim is not null)
            claims["custom:active_seasons"] = membershipClaim;
        var lambda = new ListMatchPlansLambda(new LoggerObserver(), _table);

        await lambda.HandleAsync(Team, claims, _context);

        var entries = ((TestLambdaLogger)_context.Logger).Buffer.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonSerializer.Deserialize<JsonElement>(line));
        var diagnostic = Assert.Single(entries, entry => entry.GetProperty("event_category").GetString() == "SECURITY_ERROR");
        var parameters = diagnostic.GetProperty("parameters");
        Assert.Equal("ERROR", diagnostic.GetProperty("log_level").GetString());
        Assert.Equal("LIST MATCH PLANS", parameters.GetProperty("Operation").GetString());
        Assert.Equal(Team.TeamName, parameters.GetProperty("TeamName").GetString());
        Assert.Equal(message, parameters.GetProperty("Message").GetString());
    }

    [Fact]
    public async Task KickoffUsesTheOriginalLockAndReturnsTheNewKickoffWithTheNextVersion()
    {
        _table.Kickoff = (team, expected, newKickoff) =>
        {
            AssertOriginalLock(team, expected);
            Assert.Equal(MovedKickoff, newKickoff);
            return (true, null);
        };
        var lambda = new UpdateMatchKickoffLambda(_observer, _table);

        var result = await lambda.HandleAsync(Team, new(Fixture, SavedKickoff, MovedKickoff, CurrentVersion),
            Claims("PLAYER"), _context);

        Assert.Equal(new MatchPlanningResult.Saved(Fixture, new(MovedKickoff, CurrentVersion + 1)), result);
        Assert.Empty(_observer.SecurityErrors);
        var parameters = Assert.Single(_observer.RuntimeRegularEvents).Parameters!;
        Assert.Equal(Fixture.HomeTeam, parameters["HomeTeam"]);
        Assert.Equal(Fixture.AwayTeam, parameters["AwayTeam"]);
        Assert.Equal("20261007", parameters["MatchDate"]);
        Assert.Equal("SAVED", parameters["Outcome"]);
    }

    [Fact]
    public async Task KickoffConflictReturnsTheConditionTimeFixture()
    {
        var current = StoredPlan() with { MatchDateTime = MovedKickoff, RetrievedVersion = CurrentVersion + 1 };
        _table.Kickoff = (_, _, _) => (false, current);
        var lambda = new UpdateMatchKickoffLambda(_observer, _table);

        var result = await lambda.HandleAsync(Team, new(Fixture, SavedKickoff, MovedKickoff, CurrentVersion),
            Claims(), _context);

        var conflict = Assert.IsType<MatchPlanningResult.Conflict>(result);
        Assert.Equal(Fixture, conflict.Fixture);
        AssertSnapshot(current, Assert.IsType<StoredMatchPlan>(conflict.CurrentFixture));
        Assert.Equal("CONFLICT", Assert.Single(_observer.RuntimeRegularEvents).Parameters!["Outcome"]);
    }

    [Fact]
    public async Task DeleteUsesTheOriginalLockAndReportsDeletion()
    {
        _table.Delete = (team, expected) =>
        {
            AssertOriginalLock(team, expected);
            return (true, null);
        };
        var lambda = new DeleteMatchPlanLambda(_observer, _table);

        var result = await lambda.HandleAsync(Team, new(Fixture, SavedKickoff, CurrentVersion), Claims("PLAYER"), _context);

        Assert.Equal(new MatchPlanningResult.Deleted(Fixture), result);
        Assert.Equal("DELETED", Assert.Single(_observer.RuntimeRegularEvents).Parameters!["Outcome"]);
        Assert.Empty(_observer.SecurityErrors);
    }

    [Fact]
    public async Task DeleteWithAnExpectedLockReportsConflictWhenThePlanIsGone()
    {
        _table.Delete = (_, _) => (false, null);
        var lambda = new DeleteMatchPlanLambda(_observer, _table);

        var result = await lambda.HandleAsync(Team, new(Fixture, SavedKickoff, CurrentVersion), Claims(), _context);

        Assert.Equal(new MatchPlanningResult.Conflict(Fixture, null), result);
    }

    [Fact]
    public async Task MaintenanceRequiresAPositiveExpectedVersion()
    {
        var update = new UpdateMatchKickoffLambda(_observer, _table);
        var delete = new DeleteMatchPlanLambda(_observer, _table);

        var updateError = await Assert.ThrowsAsync<ValidationException>(() => update.HandleAsync(
            Team, new(Fixture, SavedKickoff, MovedKickoff, 0), Claims(), _context));
        var deleteError = await Assert.ThrowsAsync<ValidationException>(() => delete.HandleAsync(
            Team, new(Fixture, SavedKickoff, 0), Claims(), _context));

        Assert.Contains("expected_version", Assert.Single(updateError.Errors));
        Assert.Contains("expected_version", Assert.Single(deleteError.Errors));
    }

    [Fact]
    public async Task RequestBatchPreservesDatedIdentityAndReportsNoOpsConflictsAndSavesInOrder()
    {
        var absent = Fixture with { MatchDate = Fixture.MatchDate.AddDays(1) };
        var inactive = Fixture with { MatchDate = Fixture.MatchDate.AddDays(2) };
        var current = StoredPlan();
        var writes = new List<UniqueFixture>();

        _table.Put = (team, plan) =>
        {
            Assert.Equal(Team, team);
            Assert.Equal(ReturnFixture, plan.Fixture);
            Assert.Equal(MovedKickoff, plan.MatchDateTime);
            Assert.True(plan.AvailabilityRequested);
            Assert.Empty(plan.PlayersAvailability);
            Assert.Null(plan.MatchLineup);
            Assert.Null(plan.RetrievedVersion);
            writes.Add(plan.Fixture);
            return (true, null);
        };
        _table.Request = (team, fixture, requested, expected) =>
        {
            Assert.Equal(Team, team);
            Assert.False(requested);
            writes.Add(fixture);
            if (fixture == Fixture)
            {
                Assert.Equal((MovedKickoff, CurrentVersion), expected);
                return (null, current);
            }

            Assert.Equal((SavedKickoff, CurrentVersion), expected);
            return fixture == inactive ? (CurrentVersion, null) : (CurrentVersion + 1, null);
        };
        var lambda = new SetAvailabilityRequestsLambda(_observer, _table);

        var results = await lambda.HandleAsync(Team,
        [
            new(new(absent, SavedKickoff, null), false),
            new(new(Fixture, MovedKickoff, CurrentVersion), false),
            new(new(ReturnFixture, MovedKickoff, null), true),
            new(new(inactive, SavedKickoff, CurrentVersion), false),
            new(new(OtherOpponent, SavedKickoff, CurrentVersion), false)
        ], Claims("PLAYER"), _context);

        Assert.Equal([Fixture, ReturnFixture, inactive, OtherOpponent], writes);
        Assert.Collection(results,
            result => Assert.Equal(new MatchPlanningResult.NoOp(absent, null), result),
            result =>
            {
                var conflict = Assert.IsType<MatchPlanningResult.Conflict>(result);
                Assert.Equal(Fixture, conflict.Fixture);
                AssertSnapshot(current, Assert.IsType<StoredMatchPlan>(conflict.CurrentFixture));
            },
            result => Assert.Equal(new MatchPlanningResult.Saved(ReturnFixture, new(MovedKickoff, 1)), result),
            result => Assert.Equal(new MatchPlanningResult.NoOp(inactive, new(SavedKickoff, CurrentVersion)), result),
            result => Assert.Equal(new MatchPlanningResult.Saved(OtherOpponent, new(SavedKickoff, CurrentVersion + 1)), result));
        Assert.IsType<SecurityValidationException>(Assert.Single(_observer.SecurityErrors));
        var parameters = Assert.Single(_observer.RuntimeRegularEvents).Parameters!;
        Assert.Equal("5", parameters["fixtureCount"]);
        Assert.Equal("2", parameters["savedCount"]);
        Assert.Equal("2", parameters["noOpCount"]);
        Assert.Equal("1", parameters["conflictCount"]);
    }

    [Fact]
    public async Task ListCollectsEveryMissingTeamFieldBeforeQuerying()
    {
        var lambda = new ListMatchPlansLambda(_observer, _table);

        var error = await Assert.ThrowsAsync<ValidationException>(() =>
            lambda.HandleAsync(new("", "", "", ""), Claims(), _context));

        Assert.Equal(["league is required.", "season is required.", "division is required.", "team_name is required."],
            error.Errors);
    }

    [Fact]
    public async Task RequestBatchCollectsErrorsAcrossEntriesIncludingAfterAMissingEntry()
    {
        var lambda = new SetAvailabilityRequestsLambda(_observer, _table);

        var error = await Assert.ThrowsAsync<ValidationException>(() => lambda.HandleAsync(Team,
            [
                new(new(Fixture, SavedKickoff, null), true),
                null!,
                new(new(ReturnFixture with { HomeTeam = "", AwayTeam = "" }, long.MaxValue, 0), true),
                new(new(Fixture, SavedKickoff, null), false)
            ], Claims(), _context));

        Assert.Equal(
            [
                "fixtures[1] must contain a fixture address.",
                "fixtures[2].home_team is required.",
                "fixtures[2].away_team is required.",
                "fixtures[2].match_date_time must be a representable Unix timestamp in seconds.",
                "fixtures[2].expected_version must be positive.",
                "fixtures[3] repeats a fixture address."
            ], error.Errors);
    }

    [Fact]
    public async Task ReplyBatchCollectsTeamPlayerAndFixtureErrorsBeforeWriting()
    {
        var lambda = new SubmitAvailabilityRepliesLambda(_observer, _table);

        var error = await Assert.ThrowsAsync<ValidationException>(() => lambda.HandleAsync(Team with { Season = " " },
            "", [new(new(Fixture, SavedKickoff, 0), false)], Claims("PLAYER"), _context));

        Assert.Equal(
            ["season is required.", "player_name is required.", "fixtures[0].expected_version must be positive."],
            error.Errors);
    }

    [Fact]
    public async Task LineupCollectsAddressKickoffVersionAndPlayerListErrorsBeforeWriting()
    {
        var lambda = new SetMatchLineupLambda(_observer, _table);
        var command = new MatchLineupCommand(new(Fixture with { AwayTeam = "" }, long.MaxValue, 0), [" "]);

        var error = await Assert.ThrowsAsync<ValidationException>(() => lambda.HandleAsync(Team, command, Claims(), _context));

        Assert.Equal(
            [
                "away_team is required.",
                "match_date_time must be a representable Unix timestamp in seconds.",
                "expected_version must be positive.",
                "player_names must contain at most three distinct, nonblank names."
            ], error.Errors);
    }

    [Fact]
    public async Task MaintenanceCollectsInvalidKickoffAndVersionFieldsBeforeWriting()
    {
        var update = new UpdateMatchKickoffLambda(_observer, _table);
        var delete = new DeleteMatchPlanLambda(_observer, _table);

        var updateError = await Assert.ThrowsAsync<ValidationException>(() => update.HandleAsync(
            Team, new(Fixture, long.MinValue, long.MaxValue, 0), Claims(), _context));
        var deleteError = await Assert.ThrowsAsync<ValidationException>(() => delete.HandleAsync(
            Team, new(Fixture, long.MinValue, 0), Claims(), _context));

        Assert.Equal(
            [
                "old_match_date_time must be a representable Unix timestamp in seconds.",
                "new_match_date_time must be a representable Unix timestamp in seconds.",
                "expected_version must be positive."
            ], updateError.Errors);
        Assert.Equal(
            [
                "old_match_date_time must be a representable Unix timestamp in seconds.",
                "expected_version must be positive."
            ], deleteError.Errors);
    }

    [Fact]
    public async Task RequestBatchRejectsARepeatedFullAddressBeforeTheFirstWrite()
    {
        var lambda = new SetAvailabilityRequestsLambda(_observer, _table);
        var input = new MatchPlanningWrite(Fixture, SavedKickoff, null);

        var error = await Assert.ThrowsAsync<ValidationException>(() => lambda.HandleAsync(Team,
            [new(input, true), new(input with { MatchDateTime = MovedKickoff }, false)], Claims(), _context));

        Assert.Contains("fixtures[1]", Assert.Single(error.Errors));
    }

    [Theory]
    [InlineData(-62135596801L)]
    [InlineData(253402300800L)]
    public async Task RequestBatchRejectsAnUnrepresentableKickoffBeforeTheFirstWrite(long kickoff)
    {
        var lambda = new SetAvailabilityRequestsLambda(_observer, _table);

        var error = await Assert.ThrowsAsync<ValidationException>(() => lambda.HandleAsync(Team,
            [new(new(Fixture, SavedKickoff, null), true), new(new(ReturnFixture, kickoff, null), true)],
            Claims(), _context));

        Assert.Contains("fixtures[1].match_date_time", Assert.Single(error.Errors));
    }

    [Theory]
    [InlineData(-62135596800L)]
    [InlineData(0L)]
    [InlineData(253402300799L)]
    public async Task FirstRequestPreservesRepresentableUnixSeconds(long kickoff)
    {
        _table.Put = (_, plan) =>
        {
            Assert.Equal(kickoff, plan.MatchDateTime);
            return (true, null);
        };
        var lambda = new SetAvailabilityRequestsLambda(_observer, _table);

        var results = await lambda.HandleAsync(Team, [new(new(Fixture, kickoff, null), true)], Claims(), _context);

        Assert.Equal(new MatchPlanningResult.Saved(Fixture, new(kickoff, 1)), Assert.Single(results));
    }

    [Fact]
    public async Task MaintenanceRejectsUnrepresentableOriginalAndNewKickoffs()
    {
        var update = new UpdateMatchKickoffLambda(_observer, _table);
        var delete = new DeleteMatchPlanLambda(_observer, _table);

        var oldError = await Assert.ThrowsAsync<ValidationException>(() => update.HandleAsync(
            Team, new(Fixture, long.MinValue, MovedKickoff, CurrentVersion), Claims(), _context));
        var newError = await Assert.ThrowsAsync<ValidationException>(() => update.HandleAsync(
            Team, new(Fixture, SavedKickoff, long.MaxValue, CurrentVersion), Claims(), _context));
        var deleteError = await Assert.ThrowsAsync<ValidationException>(() => delete.HandleAsync(
            Team, new(Fixture, long.MaxValue, CurrentVersion), Claims(), _context));

        Assert.Contains("old_match_date_time", Assert.Single(oldError.Errors));
        Assert.Contains("new_match_date_time", Assert.Single(newError.Errors));
        Assert.Contains("old_match_date_time", Assert.Single(deleteError.Errors));
    }

    [Fact]
    public async Task RequestBatchRejectsAnOversizedFixtureKeyBeforeTheFirstWrite()
    {
        var lambda = new SetAvailabilityRequestsLambda(_observer, _table);
        var invalidFixture = ReturnFixture with { AwayTeam = new string('é', 600) };

        var error = await Assert.ThrowsAsync<ValidationException>(() => lambda.HandleAsync(Team,
            [new(new(Fixture, SavedKickoff, null), true), new(new(invalidFixture, MovedKickoff, null), true)],
            Claims(), _context));

        Assert.Contains("fixtures[1]", Assert.Single(error.Errors));
    }

    [Fact]
    public async Task ListRejectsAnOversizedTeamKeyBeforeQuerying()
    {
        var lambda = new ListMatchPlansLambda(_observer, _table);
        var invalidTeam = Team with { TeamName = new string('é', 1_024) };

        var error = await Assert.ThrowsAsync<ValidationException>(() => lambda.HandleAsync(invalidTeam, Claims(), _context));

        Assert.Contains("team", Assert.Single(error.Errors));
    }

    [Fact]
    public async Task ListRejectsThePartitionKeySeparatorBeforeQuerying()
    {
        var lambda = new ListMatchPlansLambda(_observer, _table);
        var error = await Assert.ThrowsAsync<ValidationException>(() => lambda.HandleAsync(
            Team with { Division = "Division #4", TeamName = "Morpeth #10" }, Claims(), _context));

        Assert.Equal(new[] { "division cannot contain '#'.", "team_name cannot contain '#'." }, error.Errors);
    }

    [Theory]
    [InlineData("Home #1", "Away 2", "home_team")]
    [InlineData("Home 1", "Away #2", "away_team")]
    public async Task RequestRejectsTheSortKeySeparatorInFixtureTeamNames(string home, string away, string field)
    {
        var lambda = new SetAvailabilityRequestsLambda(_observer, _table);
        var fixture = new UniqueFixture(home, away, Fixture.MatchDate);

        var error = await Assert.ThrowsAsync<ValidationException>(() => lambda.HandleAsync(Team,
            [new(new(fixture, SavedKickoff, null), true)], Claims(), _context));

        Assert.Contains(field, Assert.Single(error.Errors));
    }

    [Fact]
    public async Task FirstRequestAcceptsTheMaximumTeamAndFixtureKeyLengths()
    {
        var team = new LeagueSeasonDivisionTeam("L", "S", "D", new string('A', 2048 - "TEAM#L#S#D#".Length));
        var fixture = new UniqueFixture("A", new string('B', 1024 - "FIXTURE#A##20261007".Length), Fixture.MatchDate);
        _table.Put = (receivedTeam, plan) =>
        {
            Assert.Equal(team, receivedTeam);
            Assert.Equal(fixture, plan.Fixture);
            return (true, null);
        };
        var lambda = new SetAvailabilityRequestsLambda(_observer, _table);

        var results = await lambda.HandleAsync(team, [new(new(fixture, SavedKickoff, null), true)], Claims(), _context);

        Assert.Equal(new MatchPlanningResult.Saved(fixture, new(SavedKickoff, 1)), Assert.Single(results));
    }

    [Fact]
    public async Task RequestBatchStopsAtAServiceFailureWithoutRetryingOrAttemptingLaterFixtures()
    {
        var failure = new AmazonDynamoDBException("Temporary failure");
        var writes = new List<UniqueFixture>();
        _table.Request = (_, fixture, _, _) =>
        {
            writes.Add(fixture);
            if (fixture == ReturnFixture)
                throw failure;
            return (CurrentVersion + 1, null);
        };
        var lambda = new SetAvailabilityRequestsLambda(_observer, _table);

        var thrown = await Assert.ThrowsAsync<AmazonDynamoDBException>(() => lambda.HandleAsync(Team,
            [new(new(Fixture, SavedKickoff, CurrentVersion), true),
             new(new(ReturnFixture, MovedKickoff, CurrentVersion), false),
             new(new(OtherOpponent, SavedKickoff, CurrentVersion), true)], Claims(), _context));

        Assert.Same(failure, thrown);
        Assert.Equal([Fixture, ReturnFixture], writes);
        Assert.Same(failure, Assert.Single(_observer.RuntimeErrors));
        AssertBatchFailureContext("SET AVAILABILITY REQUESTS");
        Assert.Empty(_observer.RuntimeRegularEvents);
    }

    [Fact]
    public async Task RequestBatchRequiresAtLeastOneFixture()
    {
        var lambda = new SetAvailabilityRequestsLambda(_observer, _table);

        var error = await Assert.ThrowsAsync<ValidationException>(() => lambda.HandleAsync(Team, [], Claims(), _context));

        Assert.Contains("fixtures", Assert.Single(error.Errors));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(long.MaxValue)]
    public async Task ReplyBatchRejectsAnInvalidLockInALaterEntryBeforeTheFirstWrite(long version)
    {
        var lambda = new SubmitAvailabilityRepliesLambda(_observer, _table);

        var error = await Assert.ThrowsAsync<ValidationException>(() => lambda.HandleAsync(Team, PlayerName,
            [new(new(Fixture, SavedKickoff, null), true), new(new(ReturnFixture, MovedKickoff, version), false)],
            Claims("PLAYER"), _context));

        Assert.Contains("fixtures[1].expected_version", Assert.Single(error.Errors));
    }

    [Fact]
    public async Task ReplyBatchRejectsABlankAddressInALaterEntryBeforeTheFirstWrite()
    {
        var lambda = new SubmitAvailabilityRepliesLambda(_observer, _table);
        var invalid = ReturnFixture with { AwayTeam = " " };

        var error = await Assert.ThrowsAsync<ValidationException>(() => lambda.HandleAsync(Team, PlayerName,
            [new(new(Fixture, SavedKickoff, null), true), new(new(invalid, MovedKickoff, null), false)],
            Claims("PLAYER"), _context));

        Assert.Contains("fixtures[1].away_team", Assert.Single(error.Errors));
    }

    [Fact]
    public async Task ReplyBatchRejectsABlankPlayerNameBeforeWriting()
    {
        var lambda = new SubmitAvailabilityRepliesLambda(_observer, _table);

        var error = await Assert.ThrowsAsync<ValidationException>(() => lambda.HandleAsync(Team, " ",
            [new(new(Fixture, SavedKickoff, null), true)], Claims("PLAYER"), _context));

        Assert.Contains("player_name", Assert.Single(error.Errors));
    }

    [Fact]
    public async Task ReplyBatchUsesTheSubmittedNameForBothWritesAndLogsTheMismatchOnce()
    {
        const string submittedName = "MORGAN LEE";
        _table.Put = (team, plan) =>
        {
            Assert.Equal(Team, team);
            Assert.Equal(Fixture, plan.Fixture);
            Assert.Equal(SavedKickoff, plan.MatchDateTime);
            Assert.False(plan.AvailabilityRequested);
            Assert.Equal(new KeyValuePair<string, bool>(submittedName, false), Assert.Single(plan.PlayersAvailability));
            Assert.Null(plan.MatchLineup);
            Assert.Null(plan.RetrievedVersion);
            return (true, null);
        };
        _table.Reply = (team, fixture, player, available, expected) =>
        {
            Assert.Equal(Team, team);
            Assert.Equal(ReturnFixture, fixture);
            Assert.Equal(submittedName, player);
            Assert.True(available);
            Assert.Equal((MovedKickoff, CurrentVersion), expected);
            return (CurrentVersion + 1, null);
        };
        var lambda = new SubmitAvailabilityRepliesLambda(_observer, _table);

        var results = await lambda.HandleAsync(Team, submittedName,
            [new(new(Fixture, SavedKickoff, null), false), new(new(ReturnFixture, MovedKickoff, CurrentVersion), true)],
            Claims("PLAYER"), _context);

        Assert.Equal<MatchPlanningResult>(
            [new MatchPlanningResult.Saved(Fixture, new(SavedKickoff, 1)),
             new MatchPlanningResult.Saved(ReturnFixture, new(MovedKickoff, CurrentVersion + 1))], results);
        var diagnostic = Assert.IsType<SecurityValidationException>(Assert.Single(_observer.SecurityErrors));
        Assert.Contains("player_name", Assert.Single(diagnostic.Errors));
    }

    [Fact]
    public async Task ReplyConflictsCanCarryAStoredSnapshotOrAnAbsentPlan()
    {
        var current = StoredPlan();
        _table.Put = (_, _) => (false, current);
        _table.Reply = (_, _, _, _, _) => (null, null);
        var lambda = new SubmitAvailabilityRepliesLambda(_observer, _table);

        var results = await lambda.HandleAsync(Team, PlayerName,
            [new(new(Fixture, SavedKickoff, null), false), new(new(ReturnFixture, MovedKickoff, CurrentVersion), true)],
            Claims("PLAYER"), _context);

        Assert.Collection(results,
            result =>
            {
                var conflict = Assert.IsType<MatchPlanningResult.Conflict>(result);
                Assert.Equal(Fixture, conflict.Fixture);
                AssertSnapshot(current, Assert.IsType<StoredMatchPlan>(conflict.CurrentFixture));
            },
            result => Assert.Equal(new MatchPlanningResult.Conflict(ReturnFixture, null), result));
    }

    [Fact]
    public async Task ReplyBatchStopsAtAServiceFailureWithoutRetryingOrAttemptingLaterFixtures()
    {
        var failure = new AmazonDynamoDBException("Temporary failure");
        var writes = new List<UniqueFixture>();
        _table.Reply = (_, fixture, _, _, _) =>
        {
            writes.Add(fixture);
            if (fixture == ReturnFixture)
                throw failure;
            return (CurrentVersion + 1, null);
        };
        var lambda = new SubmitAvailabilityRepliesLambda(_observer, _table);

        var thrown = await Assert.ThrowsAsync<AmazonDynamoDBException>(() => lambda.HandleAsync(Team, PlayerName,
            [new(new(Fixture, SavedKickoff, CurrentVersion), true),
             new(new(ReturnFixture, MovedKickoff, CurrentVersion), false),
             new(new(OtherOpponent, SavedKickoff, CurrentVersion), true)], Claims("PLAYER"), _context));

        Assert.Same(failure, thrown);
        Assert.Equal([Fixture, ReturnFixture], writes);
        Assert.Same(failure, Assert.Single(_observer.RuntimeErrors));
        AssertBatchFailureContext("SUBMIT AVAILABILITY REPLIES");
        Assert.Empty(_observer.RuntimeRegularEvents);
        Assert.Empty(_observer.SecurityErrors);
    }

    [Fact]
    public async Task LineupUsesAFirstInsertOrTargetedUpdateAndPreservesTheSubmittedOrder()
    {
        string[] playerNames = ["Zoe Clarke", PlayerName, "Alex Shaw"];
        _table.Put = (team, plan) =>
        {
            Assert.Equal(Team, team);
            Assert.Equal(Fixture, plan.Fixture);
            Assert.Equal(SavedKickoff, plan.MatchDateTime);
            Assert.False(plan.AvailabilityRequested);
            Assert.Empty(plan.PlayersAvailability);
            Assert.Equal(playerNames, plan.MatchLineup);
            Assert.Null(plan.RetrievedVersion);
            return (true, null);
        };
        _table.Lineup = (team, fixture, players, expected) =>
        {
            Assert.Equal(Team, team);
            Assert.Equal(Fixture, fixture);
            Assert.Equal(playerNames, players);
            Assert.Equal((SavedKickoff, CurrentVersion), expected);
            return (CurrentVersion + 1, null);
        };
        var lambda = new SetMatchLineupLambda(_observer, _table);
        var command = new MatchLineupCommand(new(Fixture, SavedKickoff, null), playerNames);

        var inserted = await lambda.HandleAsync(Team, command, Claims(), _context);
        var updated = await lambda.HandleAsync(Team, command with
        {
            Write = command.Write with { ExpectedVersion = CurrentVersion }
        }, Claims(), _context);

        Assert.Equal(new MatchPlanningResult.Saved(Fixture, new(SavedKickoff, 1)), inserted);
        Assert.Equal(new MatchPlanningResult.Saved(Fixture, new(SavedKickoff, CurrentVersion + 1)), updated);
        Assert.Empty(_observer.SecurityErrors);
    }

    [Fact]
    public async Task EmptyLineupRequiresAVersionAndUsesATargetedUpdate()
    {
        _table.Lineup = (team, fixture, names, expected) =>
        {
            Assert.Equal(Team, team);
            Assert.Equal(Fixture, fixture);
            Assert.Empty(names);
            Assert.Equal((SavedKickoff, CurrentVersion), expected);
            return (CurrentVersion + 1, null);
        };
        var lambda = new SetMatchLineupLambda(_observer, _table);
        var command = new MatchLineupCommand(new(Fixture, SavedKickoff, null), []);
        var invalid = await Assert.ThrowsAsync<ValidationException>(() => lambda.HandleAsync(Team, command, Claims(), _context));
        Assert.Equal("expected_version is required to remove a lineup.", Assert.Single(invalid.Errors));

        var result = await lambda.HandleAsync(Team, command with
        {
            Write = command.Write with { ExpectedVersion = CurrentVersion }
        }, Claims(), _context);
        Assert.Equal(new MatchPlanningResult.Saved(Fixture, new(SavedKickoff, CurrentVersion + 1)), result);
    }

    public static TheoryData<string[]> InvalidLineupNames => new()
    {
        new[] { "A", "B", "C", "D" },
        new[] { "A", " " },
        new[] { "A", "A" }
    };

    [Theory]
    [MemberData(nameof(InvalidLineupNames))]
    public async Task LineupRejectsInvalidRosterShapeBeforeWriting(string[] playerNames)
    {
        var lambda = new SetMatchLineupLambda(_observer, _table);
        var command = new MatchLineupCommand(new(Fixture, SavedKickoff, null), playerNames);

        var error = await Assert.ThrowsAsync<ValidationException>(() => lambda.HandleAsync(Team, command, Claims(), _context));

        Assert.Contains("player_names", Assert.Single(error.Errors));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LineupConflictReturnsTheConditionTimeFixture(bool existing)
    {
        var current = StoredPlan();
        _table.Put = (_, _) => (false, current);
        _table.Lineup = (_, _, _, _) => (null, current);
        var lambda = new SetMatchLineupLambda(_observer, _table);

        var result = await lambda.HandleAsync(Team, new(new(Fixture, SavedKickoff, existing ? CurrentVersion : null), [PlayerName]), Claims(), _context);

        var conflict = Assert.IsType<MatchPlanningResult.Conflict>(result);
        Assert.Equal(Fixture, conflict.Fixture);
        AssertSnapshot(current, Assert.IsType<StoredMatchPlan>(conflict.CurrentFixture));
    }

    private void AssertBatchFailureContext(string operation)
    {
        var parameters = Assert.Single(_observer.RuntimeErrorParameters)!;
        Assert.Equal(operation, parameters["Operation"]);
        Assert.Equal("3", parameters["fixtureCount"]);
        Assert.Equal("1", parameters["fixtureIndex"]);
        Assert.Equal(ReturnFixture.HomeTeam, parameters["HomeTeam"]);
        Assert.Equal(ReturnFixture.AwayTeam, parameters["AwayTeam"]);
        Assert.Equal("20270106", parameters["MatchDate"]);
    }

    private static void AssertSnapshot(MatchPlan expected, StoredMatchPlan actual)
    {
        Assert.Equal(expected.Fixture, actual.Fixture);
        Assert.Equal(expected.MatchDateTime, actual.StoredMatchDateTime);
        Assert.Equal(expected.RetrievedVersion, actual.Version);
        Assert.Equal(expected.AvailabilityRequested, actual.AvailabilityRequested);
        Assert.Equal(expected.PlayersAvailability, actual.PlayersAvailability);
        Assert.Equal(expected.MatchLineup, actual.MatchLineup);
    }

    private static void AssertOriginalLock(LeagueSeasonDivisionTeam team, MatchPlan expected)
    {
        Assert.Equal(Team, team);
        Assert.Equal(Fixture, expected.Fixture);
        Assert.Equal(SavedKickoff, expected.MatchDateTime);
        Assert.Equal(CurrentVersion, expected.RetrievedVersion);
    }

    private static MatchPlan StoredPlan() => new(Fixture, SavedKickoff, true,
        new Dictionary<string, bool> { [PlayerName] = false, ["Alex Shaw"] = true },
        ["Alex Shaw", PlayerName], CurrentVersion);

    private static Dictionary<string, string> Claims(string role = "CAPTAIN", string? claimTeam = null) => new()
    {
        ["custom:active_seasons"] = JsonSerializer.Serialize(new[]
        {
            new ActiveSeason
            {
                League = Team.League,
                Season = Team.Season,
                TeamDivision = Team.Division,
                TeamName = claimTeam ?? Team.TeamName,
                Role = role,
                PersonName = PlayerName
            }
        })
    };

    private sealed class FakeMatchPlanningTable : IMatchPlanningDataTable
    {
        public Func<LeagueSeasonDivisionTeam, IReadOnlyList<MatchPlan>> List { get; set; } =
            _ => throw new InvalidOperationException("Unexpected list.");

        public Func<LeagueSeasonDivisionTeam, MatchPlan, (bool, MatchPlan?)> Put { get; set; } =
            (_, _) => throw new InvalidOperationException("Unexpected put.");

        public Func<LeagueSeasonDivisionTeam, UniqueFixture, bool, (long, long), (long?, MatchPlan?)> Request { get; set; } =
            (_, _, _, _) => throw new InvalidOperationException("Unexpected request update.");

        public Func<LeagueSeasonDivisionTeam, UniqueFixture, string, bool, (long, long), (long?, MatchPlan?)> Reply { get; set; } =
            (_, _, _, _, _) => throw new InvalidOperationException("Unexpected reply update.");

        public Func<LeagueSeasonDivisionTeam, UniqueFixture, IReadOnlyList<string>, (long, long), (long?, MatchPlan?)> Lineup { get; set; } =
            (_, _, _, _) => throw new InvalidOperationException("Unexpected lineup update.");

        public Func<LeagueSeasonDivisionTeam, MatchPlan, long, (bool, MatchPlan?)> Kickoff { get; set; } =
            (_, _, _) => throw new InvalidOperationException("Unexpected kickoff update.");

        public Func<LeagueSeasonDivisionTeam, MatchPlan, (bool, MatchPlan?)> Delete { get; set; } =
            (_, _) => throw new InvalidOperationException("Unexpected delete.");

        public Task<IReadOnlyList<MatchPlan>> ListAsync(LeagueSeasonDivisionTeam team) => Task.FromResult(List(team));

        public Task<(bool Success, MatchPlan? CurrentFixture)> PutAsync(LeagueSeasonDivisionTeam team, MatchPlan plan) =>
            Task.FromResult(Put(team, plan));

        public Task<(long? SavedVersion, MatchPlan? CurrentFixture)> UpdateRequestAsync(
            LeagueSeasonDivisionTeam team, UniqueFixture fixture, bool requested, (long MatchDateTime, long Version) expected) =>
            Task.FromResult(Request(team, fixture, requested, expected));

        public Task<(long? SavedVersion, MatchPlan? CurrentFixture)> UpdateReplyAsync(
            LeagueSeasonDivisionTeam team, UniqueFixture fixture, string playerName, bool available, (long MatchDateTime, long Version) expected) =>
            Task.FromResult(Reply(team, fixture, playerName, available, expected));

        public Task<(long? SavedVersion, MatchPlan? CurrentFixture)> UpdateLineupAsync(
            LeagueSeasonDivisionTeam team, UniqueFixture fixture, IReadOnlyList<string> playerNames, (long MatchDateTime, long Version) expected) =>
            Task.FromResult(Lineup(team, fixture, playerNames, expected));

        public Task<(bool Success, MatchPlan? CurrentFixture)> UpdateKickoffAsync(
            LeagueSeasonDivisionTeam team, MatchPlan plan, long newMatchDateTime) =>
            Task.FromResult(Kickoff(team, plan, newMatchDateTime));

        public Task<(bool Success, MatchPlan? CurrentFixture)> DeleteAsync(LeagueSeasonDivisionTeam team, MatchPlan plan) =>
            Task.FromResult(Delete(team, plan));
    }
}
