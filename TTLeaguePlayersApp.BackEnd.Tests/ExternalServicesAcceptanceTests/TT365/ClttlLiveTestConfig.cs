using TTLeaguePlayersApp.BackEnd.Configuration.DataStore;
using Xunit;

namespace TTLeaguePlayersApp.BackEnd.ExternalServicesAcceptanceTests.TT365;

internal static class ClttlLiveTestConfig
{
    public static IReadOnlyDictionary<string, Uri> LoadStrategySources()
    {
        var originalEnvironment = Environment.GetEnvironmentVariable("ENVIRONMENT");
        var configEnvironment = originalEnvironment is "dev" or "test" ? originalEnvironment : "dev";
        var configJson = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, $"{configEnvironment}.env.json"));

        try
        {
            Environment.SetEnvironmentVariable("ENVIRONMENT", configEnvironment);
            var clttl = Assert.Single(new Loader(configJson).GetEnvironmentVariables().ActiveSeasonsDataSource,
                season => season.League == "CLTTL" && season.Season == "2026-2027");
            return clttl.StrategySources;
        }
        finally
        {
            Environment.SetEnvironmentVariable("ENVIRONMENT", originalEnvironment);
        }
    }
}
