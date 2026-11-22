namespace TTLeaguePlayersApp.BackEnd.Strategy.DataStore;

public interface IStrategyCacheDataTable
{
    Task<StrategySnapshot?> ReadSnapshotAsync(string league, string season, CancellationToken cancellationToken = default);
    Task<StrategyRefreshLease> AcquireRefreshLeaseAsync(string league, string season, Guid owner, DateTimeOffset now, CancellationToken cancellationToken = default);
    Task<bool> PublishSnapshotAsync(string league, string season, Guid owner, StrategySnapshot snapshot, CancellationToken cancellationToken = default);
    Task<bool> ReleaseRefreshLeaseAsync(string league, string season, Guid owner, CancellationToken cancellationToken = default);
}
