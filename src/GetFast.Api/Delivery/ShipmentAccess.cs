using GetFast.Api.Data;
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

    public static Task<bool> IsCourier(this GetFastDbContext db, Guid id) =>
        db.UserRoles.AnyAsync(r => r.UserId == id &&
            db.Roles.Any(role => role.Id == r.RoleId && role.Name == Identity.RoleNames.Courier));
}
