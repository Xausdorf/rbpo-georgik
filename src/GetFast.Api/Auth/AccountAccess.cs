using System.Security.Claims;
using GetFast.Api.Data;
using GetFast.Api.Identity;
using Microsoft.EntityFrameworkCore;

namespace GetFast.Api.Auth;

public static class AccountAccess
{
    public static Guid UserId(this ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue("sub")!);

    public static Task<AppUser?> LockAccount(this GetFastDbContext db, Guid id) =>
        db.Users.FromSql($"SELECT * FROM \"AspNetUsers\" WHERE \"Id\" = {id} FOR UPDATE")
            .SingleOrDefaultAsync();

    public static async Task<bool> IsCurrent(GetFastDbContext db, ClaimsPrincipal? principal)
    {
        if (principal is null || !Guid.TryParse(principal.FindFirstValue("sub"), out var id) || id == Guid.Empty ||
            !long.TryParse(principal.FindFirstValue("ver"), out var version) ||
            principal.FindAll("role").Count() != 1) return false;

        var role = principal.FindFirstValue("role");
        return await (from u in db.Users
                      join ur in db.UserRoles on u.Id equals ur.UserId
                      join r in db.Roles on ur.RoleId equals r.Id
                      where u.Id == id && u.AccountStatus == AccountStatus.Active &&
                            u.AccessVersion == version && r.Name == role
                      select u.Id).AnyAsync();
    }

    // Блокировку аккаунта и его команды записи упорядочивает одна строка PostgreSQL.
    // Блокировки FOR SHARE совместимы между собой. Смена назначения всё ещё проверяется по xmin.
    public static async ValueTask<object?> GuardWrites(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        // Чтение материалов дела также записывает событие аудита.
        if (HttpMethods.IsGet(http.Request.Method) && !http.Request.Path.StartsWithSegments("/admin/cases"))
            return await next(context);
        var db = http.RequestServices.GetRequiredService<GetFastDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync(http.RequestAborted);
        var actor = http.User.UserId();
        await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM "AspNetUsers" WHERE "Id" = {actor} FOR SHARE
            """).ToListAsync(http.RequestAborted);
        if (!await IsCurrent(db, http.User)) return Results.Unauthorized();

        var result = await next(context);
        // Ошибка кода вручения возвращает 400, но счётчик и событие нужно сохранить.
        if (result is IStatusCodeHttpResult { StatusCode: >= 200 and < 300 } ||
            (result is IStatusCodeHttpResult { StatusCode: 400 } && http.Request.Path.StartsWithSegments("/courier")))
            await tx.CommitAsync(http.RequestAborted);
        return result;
    }
}
