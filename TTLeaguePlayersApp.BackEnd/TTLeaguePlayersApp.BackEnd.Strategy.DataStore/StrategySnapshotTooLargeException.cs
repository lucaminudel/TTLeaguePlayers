namespace TTLeaguePlayersApp.BackEnd.Strategy.DataStore;

public sealed class StrategySnapshotTooLargeException(int estimatedItemSizeBytes)
    : Exception($"The Strategy snapshot item is estimated at {estimatedItemSizeBytes} bytes and exceeds the DynamoDB item size limit.")
{
    public int EstimatedItemSizeBytes { get; } = estimatedItemSizeBytes;
}
