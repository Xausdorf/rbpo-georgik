using GetFast.Api.Auth;
using GetFast.Api.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace GetFast.Api.Identity;

public static class DevelopmentSeeder
{
    public static async Task SeedAsync(IServiceProvider services, IConfiguration configuration)
    {
        var courier = ReadCredentials(configuration, RoleNames.Courier);
        var dispatcher = ReadCredentials(configuration, RoleNames.Dispatcher);
        var admin = ReadCredentials(configuration, RoleNames.Admin);
        var emails = new[] { courier.Email, dispatcher.Email, admin.Email };
        if (emails.Distinct(StringComparer.OrdinalIgnoreCase).Count() != emails.Length)
            throw new InvalidOperationException("Для каждой служебной роли нужен отдельный адрес электронной почты.");

        var database = services.GetRequiredService<GetFastDbContext>();
        await using var transaction = await database.Database.BeginTransactionAsync();
        // Два экземпляра учебного стенда могут стартовать одновременно.
        await database.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(840023, 1)");
        var users = services.GetRequiredService<UserManager<AppUser>>();
        await CreateEmployeeAsync(users, courier.Email, courier.Password, RoleNames.Courier);
        await CreateEmployeeAsync(users, dispatcher.Email, dispatcher.Password, RoleNames.Dispatcher);
        await CreateEmployeeAsync(users, admin.Email, admin.Password, RoleNames.Admin);
        await transaction.CommitAsync();
    }

    private static (string Email, string Password) ReadCredentials(IConfiguration configuration, string role)
    {
        var email = configuration[$"Seed:{role}Email"];
        var password = configuration[$"Seed:{role}Password"];
        if (!AuthEndpoints.ValidCredentials(email, password))
            throw new InvalidOperationException($"Проверьте Seed__{role}Email и Seed__{role}Password в настройках Development.");
        return (email!.Trim(), password!);
    }

    private static async Task CreateEmployeeAsync(UserManager<AppUser> users, string email, string password, string role)
    {
        var user = await users.FindByEmailAsync(email);
        if (user is not null)
        {
            var roles = await users.GetRolesAsync(user);
            if (roles.Count != 1 || roles[0] != role || !await users.CheckPasswordAsync(user, password))
                throw new InvalidOperationException($"У существующей учётной записи {role} другая роль или пароль. Сервер не меняет их при запуске.");
            return;
        }

        user = new AppUser { Id = Guid.NewGuid(), Email = email, UserName = email };
        var created = await users.CreateAsync(user, password);
        if (!created.Succeeded) throw new InvalidOperationException($"Не удалось создать учётную запись {role}. Проверьте требования к паролю.");
        var assigned = await users.AddToRoleAsync(user, role);
        if (!assigned.Succeeded) throw new InvalidOperationException($"Сервер не смог назначить новой учётной записи роль {role}.");
    }
}
