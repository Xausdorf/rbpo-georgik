using System.Net;
using System.Net.Http.Json;
using GetFast.Api.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace GetFast.Api.Tests;

public sealed class SeedingTests(PostgreSqlFixture database) : IClassFixture<PostgreSqlFixture>
{
    [Fact]
    public async Task Development_CreatesConfiguredEmployees_AndRestartKeepsThem()
    {
        await using var first = new GetFastApiFactory(database.ConnectionString);
        using var firstClient = first.CreateClient();
        await using var scope = first.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var courier = await users.FindByEmailAsync(first.CourierEmail);
        var dispatcher = await users.FindByEmailAsync(first.DispatcherEmail);
        Assert.NotNull(courier);
        Assert.NotNull(dispatcher);
        Assert.Equal(["Courier"], await users.GetRolesAsync(courier));
        Assert.Equal(["Dispatcher"], await users.GetRolesAsync(dispatcher));
        var admin = await users.FindByEmailAsync(first.AdminEmail);
        Assert.NotNull(admin);
        Assert.Equal(["Admin"], await users.GetRolesAsync(admin));
        var settings = new Dictionary<string, string?>
        {
            ["Seed:AdminEmail"] = first.AdminEmail, ["Seed:AdminPassword"] = first.AdminPassword,
            ["Seed:CourierEmail"] = first.CourierEmail, ["Seed:CourierPassword"] = first.CourierPassword,
            ["Seed:DispatcherEmail"] = first.DispatcherEmail, ["Seed:DispatcherPassword"] = first.DispatcherPassword
        };
        await using var second = new GetFastApiFactory(database.ConnectionString, settings: settings);
        using var secondClient = second.CreateClient();
        await using var secondScope = second.Services.CreateAsyncScope();
        var restartedUsers = secondScope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        Assert.Equal(courier.Id, (await restartedUsers.FindByEmailAsync(first.CourierEmail))!.Id);
        Assert.Equal(courier.PasswordHash, (await restartedUsers.FindByEmailAsync(first.CourierEmail))!.PasswordHash);
        Assert.Equal(admin.PasswordHash, (await restartedUsers.FindByEmailAsync(first.AdminEmail))!.PasswordHash);
        foreach (var credentials in new[] { (first.AdminEmail, first.AdminPassword), (first.CourierEmail, first.CourierPassword), (first.DispatcherEmail, first.DispatcherPassword) })
        {
            using var login = await secondClient.PostAsJsonAsync("/auth/login", new { email = credentials.Item1, password = credentials.Item2 });
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        }
    }

    [Fact]
    public async Task ConcurrentInitialization_CreatesOneAdmin()
    {
        await using var a = new GetFastApiFactory(database.ConnectionString);
        var settings = new Dictionary<string, string?>
        {
            ["Seed:AdminEmail"] = a.AdminEmail, ["Seed:AdminPassword"] = a.AdminPassword,
            ["Seed:CourierEmail"] = a.CourierEmail, ["Seed:CourierPassword"] = a.CourierPassword,
            ["Seed:DispatcherEmail"] = a.DispatcherEmail, ["Seed:DispatcherPassword"] = a.DispatcherPassword
        };
        await using var b = new GetFastApiFactory(database.ConnectionString, settings: settings);
        var clients = await Task.WhenAll(Task.Run(() => a.CreateClient()), Task.Run(() => b.CreateClient()));
        foreach (var client in clients)
        {
            using var login = await client.PostAsJsonAsync("/auth/login", new { email = a.AdminEmail, password = a.AdminPassword });
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        }
        await using var scope = a.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        Assert.Single(await users.GetUsersInRoleAsync("Admin"), u => u.Email == a.AdminEmail);
    }

    [Fact]
    public async Task Production_DoesNotCreateConfiguredEmployees()
    {
        await using var factory = new GetFastApiFactory(database.ConnectionString, "Production");
        using var client = factory.CreateClient();
        await using var scope = factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        Assert.Null(await users.FindByEmailAsync(factory.AdminEmail));
        Assert.Null(await users.FindByEmailAsync(factory.CourierEmail));
        Assert.Null(await users.FindByEmailAsync(factory.DispatcherEmail));
    }

    [Theory]
    [InlineData("Courier")]
    [InlineData("Admin")]
    public async Task Development_SeedEmailBelongsToSender_RefusesPromotion(string role)
    {
        await using var first = new GetFastApiFactory(database.ConnectionString);
        using var client = first.CreateClient();
        var email = AuthTestData.Email();
        var password = AuthTestData.Password();
        using var registration = await client.PostAsJsonAsync("/auth/register", new { email, password });
        Assert.Equal(HttpStatusCode.Created, registration.StatusCode);
        await using var conflicting = new GetFastApiFactory(database.ConnectionString, settings:
            new Dictionary<string, string?> { [$"Seed:{role}Email"] = email, [$"Seed:{role}Password"] = password });
        Assert.Throws<InvalidOperationException>(() => conflicting.CreateClient());
        await using var scope = first.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        Assert.Equal(["Sender"], await users.GetRolesAsync((await users.FindByEmailAsync(email))!));
    }

    [Fact]
    public async Task Development_MissingSeedPassword_FailsWithoutRevealingSecrets()
    {
        await using var factory = new GetFastApiFactory(database.ConnectionString, settings:
            new Dictionary<string, string?> { ["Seed:CourierPassword"] = null });
        var exception = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Contains("Seed__Courier", exception.Message);
        Assert.DoesNotContain(factory.DispatcherPassword, exception.Message);
    }
}
