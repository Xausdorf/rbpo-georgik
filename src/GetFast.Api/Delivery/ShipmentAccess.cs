using GetFast.Api.Data;
using GetFast.Api.Identity;
using Microsoft.EntityFrameworkCore;

namespace GetFast.Api.Delivery;

public static class ShipmentAccess
{
    public static IQueryable<Shipment> Owned(this GetFastDbContext db, Guid sender) =>
        db.Shipments.Where(s => s.SenderId == sender);

    public static IQueryable<Shipment> Assigned(this GetFastDbContext db, Guid courier) =>
        db.Shipments.Where(s => s.CourierId == courier &&
            (s.Status == Stage.AwaitingPickup || s.Status == Stage.InTransit || s.Status == Stage.Returning));

    public static IQueryable<Shipment> Tracked(this GetFastDbContext db, string number) =>
        db.Shipments.Where(s => s.Tracking == number);

    public static IQueryable<Guid> ActiveCouriers(this GetFastDbContext db) =>
        from u in db.Users
        join ur in db.UserRoles on u.Id equals ur.UserId
        join role in db.Roles on ur.RoleId equals role.Id
        where u.AccountStatus == AccountStatus.Active && role.Name == RoleNames.Courier
        select u.Id;

    public static async Task<IResult?> CheckCourier(this GetFastDbContext db, Guid id)
    {
        var statuses = await db.Database.SqlQuery<int>($"""
            SELECT u."AccountStatus" AS "Value" FROM "AspNetUsers" u
            JOIN "AspNetUserRoles" ur ON u."Id" = ur."UserId"
            JOIN "AspNetRoles" r ON ur."RoleId" = r."Id"
            WHERE u."Id" = {id} AND r."Name" = {RoleNames.Courier} FOR SHARE OF u
            """).ToListAsync();
        if (statuses.Count == 0) return Results.BadRequest();
        return statuses[0] == (int)AccountStatus.Active ? null : Results.Conflict();
    }
}
