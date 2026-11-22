using System.Text.Json;
using System.Globalization;
using Amazon.Lambda.Core;
using CurlImpersonate.Http;
using TTLeaguePlayersApp.BackEnd.Configuration.DataStore;
using TTLeaguePlayersApp.BackEnd.Strategy.DataStore;

namespace TTLeaguePlayersApp.BackEnd.Strategy.Lambdas;

public sealed class GetStrategyDataWithCache
{
    private static readonly TimeSpan FreshDuration = TimeSpan.FromHours(24);
    private static readonly TimeSpan ExpiryDuration = TimeSpan.FromHours(72);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly IStrategyCacheDataTable _strategyCacheDataTable;
    private readonly IReadOnlyList<ActiveSeasonStrategyConfig> _seasons;
    private readonly Func<ActiveSeasonStrategyConfig, IStrategyProcessor> _processorFactory;
    private readonly ILoggerObserver _observer;
    private readonly Func<DateTimeOffset> _clock;

    public GetStrategyDataWithCache(IStrategyCacheDataTable table, IReadOnlyList<ActiveSeasonStrategyConfig> seasons,
        Func<ActiveSeasonStrategyConfig, IStrategyProcessor> processorFactory, ILoggerObserver observer,
        Func<DateTimeOffset>? clock = null)
    {
        _strategyCacheDataTable = table;
        _seasons = seasons;
        _processorFactory = processorFactory;
        _observer = observer;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<StrategyCacheResult> HandleAsync(string league, string season, ILambdaContext context)
    {
        RecordEvent("GET STRATEGY DATA WITH CACHE", league, season, context);

        var activeSeasonStrategyConfiguration = StrategyRequestValidation.GetConfiguredSeason(_seasons, league, season);

        //
        // Try to retrieve from the Cache 
        //
        var strategySnapshot = await _strategyCacheDataTable.ReadSnapshotAsync(league, season);
        if (strategySnapshot is not null && _clock() < strategySnapshot.PublishedAt.Add(FreshDuration))
        {
            RecordCompletion("CACHE_HIT", activeSeasonStrategyConfiguration, context);
            return Success(activeSeasonStrategyConfiguration, strategySnapshot);
        }

        //
        // Retrun and wait if a Cache refresh is already in progress
        //
        var owner = Guid.NewGuid();
        var lease = await _strategyCacheDataTable.AcquireRefreshLeaseAsync(league, season, owner, _clock());
        if (lease.Owner != owner)
        {
            RecordCompletion("REFRESH_IN_PROGRESS", activeSeasonStrategyConfiguration, context);
            var delay = Math.Max(1, (int)Math.Ceiling((lease.ExpiresAt - _clock()).TotalSeconds));
            return new(null, activeSeasonStrategyConfiguration.League, activeSeasonStrategyConfiguration.Season, null, delay, "strategy_refresh_in_progress");
        }

        try
        {
            //
            // Retrieve fresh data
            //
            var processor = _processorFactory(activeSeasonStrategyConfiguration);
            var (divisions, rosterAnomalies) = await processor.GetAllDivisionsWithTeamsAndPlayers();
            var (rankings, rankingAnomalies) = await processor.GetAllRankingPlayers();
            var (tables, fixtures, fixtureAnomalies) = await processor.GetAllTablesAndFixtures(divisions);

            //
            // Calculate the strategy
            //
            new StrategyDataCalculator(divisions).UpdateStrategyDataWith(rankings, tables, fixtures);
            var anomalies = rosterAnomalies.Concat(rankingAnomalies).Concat(fixtureAnomalies).ToArray();
            if (anomalies.Length > 0)
                _observer.OnRuntimeIrregularEvent("STRATEGY DATA COMPLETED WITH ANOMALIES",
                    new() { ["Class"] = nameof(GetStrategyDataWithCache), ["Method"] = nameof(HandleAsync) },
                    context, new() { ["League"] = activeSeasonStrategyConfiguration.League, ["Season"] = activeSeasonStrategyConfiguration.Season, ["Detail"] = string.Join("\n", anomalies) });

            var calculated = new StrategySnapshot(JsonSerializer.Serialize(divisions, JsonOptions), _clock());
            try
            {
                //
                // Create or refresh the Cache
                //
                if (!await _strategyCacheDataTable.PublishSnapshotAsync(activeSeasonStrategyConfiguration.League, activeSeasonStrategyConfiguration.Season, owner, calculated))
                    throw new StrategyLeaseLostException();
            }
            catch (Amazon.DynamoDBv2.AmazonDynamoDBException exception)
            {
                throw new StrategyPublishException(exception);
            }
            RecordCompletion("REFRESHED", activeSeasonStrategyConfiguration, context);
            return Success(activeSeasonStrategyConfiguration, calculated);
        }
        catch (Exception failure)
        {
            var diagnostic = new Dictionary<string, string> { ["League"] = activeSeasonStrategyConfiguration.League, ["Season"] = activeSeasonStrategyConfiguration.Season };
            var loggedFailure = failure;
            if (failure is StrategySourceCheckException sourceFailure)
            {
                diagnostic["Source"] = sourceFailure.SourceName;
                diagnostic["Stage"] = sourceFailure.Stage;
                loggedFailure = sourceFailure.InnerException ?? sourceFailure;
                for (Exception? cause = loggedFailure; cause is not null; cause = cause.InnerException)
                {
                    if (cause is HttpRequestException { StatusCode: { } upstreamStatus })
                        diagnostic.TryAdd("UpstreamStatus", ((int)upstreamStatus).ToString(CultureInfo.InvariantCulture));
                    if (cause is CurlException curlFailure)
                        diagnostic.TryAdd("CurlCode", curlFailure.ErrorCode.ToString());
                }
            }
            try
            {
                await _strategyCacheDataTable.ReleaseRefreshLeaseAsync(activeSeasonStrategyConfiguration.League, activeSeasonStrategyConfiguration.Season, owner);
            }
            catch (Exception cleanupFailure)
            {
                _observer.OnRuntimeError(cleanupFailure, context, new() { ["League"] = activeSeasonStrategyConfiguration.League, ["Season"] = activeSeasonStrategyConfiguration.Season });
            }

            if (failure is not (StrategySourceCheckException or StrategySnapshotTooLargeException or StrategyLeaseLostException or StrategyPublishException) && failure is not System.Net.Http.HttpRequestException)
            {
                _observer.OnRuntimeError(loggedFailure, context, diagnostic);
                throw;
            }
            if (strategySnapshot is not null && _clock() < strategySnapshot.PublishedAt.Add(ExpiryDuration))
            {
                diagnostic["Outcome"] = "STALE_CACHE_FALLBACK";
                _observer.OnRuntimeError(loggedFailure, context, diagnostic);
                return Success(activeSeasonStrategyConfiguration, strategySnapshot);
            }
            diagnostic["Outcome"] = "RETRY_LATER";
            _observer.OnRuntimeError(loggedFailure, context, diagnostic);
            return new(null, activeSeasonStrategyConfiguration.League, activeSeasonStrategyConfiguration.Season, null, 30, "strategy_refresh_retry_later");
        }
    }

    private static StrategyCacheResult Success(ActiveSeasonStrategyConfig config, StrategySnapshot snapshot) =>
        new(snapshot.Json, config.League, config.Season, snapshot.PublishedAt.Add(ExpiryDuration), 0, null);

    private void RecordCompletion(string outcome, ActiveSeasonStrategyConfig config, ILambdaContext context) =>
        RecordEvent("GET STRATEGY DATA WITH CACHE COMPLETED", config.League, config.Season, context, outcome);

    private void RecordEvent(string eventName, string league, string season, ILambdaContext context, string? outcome = null)
    {
        var parameters = new Dictionary<string, string> { ["League"] = league, ["Season"] = season };
        if (outcome is not null)
            parameters["Outcome"] = outcome;
        _observer.OnRuntimeRegularEvent(eventName,
            new() { ["Class"] = nameof(GetStrategyDataWithCache), ["Method"] = nameof(HandleAsync) }, context,
            parameters);
    }
}
