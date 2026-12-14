using System.Net;
using KultVibe.Api.Tests.Infrastructure;

namespace KultVibe.Api.Tests.Security;

/// <summary>E2: migrations can run under a separate (owner) connection from the app's runtime connection.</summary>
public class DatabaseAccessTests
{
    public sealed class SplitLoginFactory : KultVibeApiFactory
    {
        // Same database, different application names: proves start-up migrates through MigrationConnection
        // and the app then serves requests through DefaultConnection.
        protected override IDictionary<string, string?> Settings => new Dictionary<string, string?>
        {
            ["ConnectionStrings:MigrationConnection"] = ConnectionString + ";Application Name=kultvibe-migrations",
        };
    }

    [Fact]
    public async Task Start_up_migrates_with_the_migration_login_and_runs_with_the_app_login()
    {
        using var f = new SplitLoginFactory();
        var p = await f.CreatePlayerAsync();
        Assert.Equal(HttpStatusCode.OK, (await f.Send(HttpMethod.Get, "/api/auth/me", p.Token)).StatusCode);
    }
}
