using System.Globalization;
using Amazon.Lambda.Core;
using TTLeaguePlayersApp.BackEnd.MatchPlanning.DataStore;

namespace TTLeaguePlayersApp.BackEnd.MatchPlanning.Lambdas;

internal static class MatchPlanningOperation
{
    internal static Task<TResult> RunAsync<THandler, TResult>(
        ILoggerObserver observer,
        ILambdaContext context,
        Dictionary<string, string> userClaims,
        LeagueSeasonDivisionTeam team,
        string operation,
        string methodName,
        Func<Task<TResult>> action,
        UniqueFixture? fixture = null)
    {
        var parameters = TeamParameters(team, operation);
        if (fixture is not null)
            AddFixtureParameters(parameters, fixture);

        return RunAndLogAsync<THandler, TResult>(observer, context, userClaims, operation, methodName, parameters, action);
    }

    internal static Task<IReadOnlyList<MatchPlanningResult>> RunBatchAsync<THandler, TEntry>(
        ILoggerObserver observer,
        ILambdaContext context,
        Dictionary<string, string> userClaims,
        LeagueSeasonDivisionTeam team,
        string operation,
        string methodName,
        IReadOnlyList<TEntry> entries,
        Func<TEntry, UniqueFixture> getFixture,
        Func<TEntry, Task<MatchPlanningResult>> write)
    {
        var parameters = TeamParameters(team, operation);
        var fixtureCount = entries.Count;
        parameters[nameof(fixtureCount)] = fixtureCount.ToString(CultureInfo.InvariantCulture);

        return RunAndLogAsync<THandler, IReadOnlyList<MatchPlanningResult>>(
            observer, context, userClaims, operation, methodName, parameters, async () =>
            {
                var results = new List<MatchPlanningResult>(fixtureCount);
                for (var fixtureIndex = 0; fixtureIndex < fixtureCount; fixtureIndex++)
                {
                    var entry = entries[fixtureIndex];
                    try
                    {
                        results.Add(await write(entry));
                    }
                    catch
                    {
                        parameters[nameof(fixtureIndex)] = fixtureIndex.ToString(CultureInfo.InvariantCulture);
                        AddFixtureParameters(parameters, getFixture(entry));
                        throw;
                    }
                }
                return results;
            });
    }

    internal static Dictionary<string, string> TeamParameters(LeagueSeasonDivisionTeam team, string operation) => new()
    {
        [nameof(team.League)] = team.League,
        [nameof(team.Season)] = team.Season,
        [nameof(team.Division)] = team.Division,
        [nameof(team.TeamName)] = team.TeamName,
        ["Operation"] = operation
    };

    private static async Task<TResult> RunAndLogAsync<THandler, TResult>(
        ILoggerObserver observer,
        ILambdaContext context,
        Dictionary<string, string> userClaims,
        string operation,
        string methodName,
        Dictionary<string, string> parameters,
        Func<Task<TResult>> action)
    {
        TResult result;
        try
        {
            result = await action();
        }
        catch (Exception ex)
        {
            observer.OnRuntimeError(ex, context, parameters, userClaims);
            throw;
        }

        if (result is IReadOnlyList<MatchPlanningResult> batch)
        {
            var savedCount = batch.Count(item => item is MatchPlanningResult.Saved);
            var noOpCount = batch.Count(item => item is MatchPlanningResult.NoOp);
            var conflictCount = batch.Count(item => item is MatchPlanningResult.Conflict);
            parameters[nameof(savedCount)] = savedCount.ToString(CultureInfo.InvariantCulture);
            parameters[nameof(noOpCount)] = noOpCount.ToString(CultureInfo.InvariantCulture);
            parameters[nameof(conflictCount)] = conflictCount.ToString(CultureInfo.InvariantCulture);
        }
        else
        {
            var outcome = result switch
            {
                MatchPlanningResult.Saved => "SAVED",
                MatchPlanningResult.Deleted => "DELETED",
                MatchPlanningResult.Conflict => "CONFLICT",
                _ => null
            };
            if (outcome is not null)
                parameters["Outcome"] = outcome;
        }

        observer.OnRuntimeRegularEvent(operation + " COMPLETED",
            new() { ["Class"] = typeof(THandler).Name, ["Method"] = methodName },
            context, parameters);

        return result;
    }

    private static void AddFixtureParameters(Dictionary<string, string> parameters, UniqueFixture fixture)
    {
        parameters[nameof(fixture.HomeTeam)] = fixture.HomeTeam;
        parameters[nameof(fixture.AwayTeam)] = fixture.AwayTeam;
        parameters[nameof(fixture.MatchDate)] = fixture.MatchDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
    }
}
