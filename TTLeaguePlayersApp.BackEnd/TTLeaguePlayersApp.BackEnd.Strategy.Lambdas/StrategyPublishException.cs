namespace TTLeaguePlayersApp.BackEnd.Strategy.Lambdas;

internal sealed class StrategyPublishException(Exception inner) : Exception("Strategy snapshot publication failed.", inner);
