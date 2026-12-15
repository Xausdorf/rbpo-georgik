using System.Security.Claims;
using GetFast.Api.Auth;
using GetFast.Api.Data;
using GetFast.Api.Delivery;
using GetFast.Api.Identity;
using Microsoft.EntityFrameworkCore;

namespace GetFast.Api.Endpoints;

public static class RoleEndpoints
{
    private static Guid UserId(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue("sub")!);

    public static void MapRoleEndpointGroups(this IEndpointRouteBuilder endpoints)
    {
        var sender = endpoints.MapGroup("/shipments").RequireAuthorization(RoleNames.Sender).AddEndpointFilter(AccountAccess.GuardWrites);
        var courier = endpoints.MapGroup("/courier/tasks").RequireAuthorization(RoleNames.Courier).AddEndpointFilter(AccountAccess.GuardWrites);
        var dispatch = endpoints.MapGroup("/dispatch").RequireAuthorization(RoleNames.Dispatcher).AddEndpointFilter(AccountAccess.GuardWrites);

        sender.MapPost("/quote", async (Quote request, DeliveryService service) =>
            await service.Price(request.Weight, request.Zone) is decimal cost
                ? Results.Ok(new { cost }) : Results.BadRequest());
        sender.MapPost("", (CreateShipment request, ClaimsPrincipal user, DeliveryService service) =>
            service.Create(UserId(user), request));
        sender.MapGet("/my", (ClaimsPrincipal user, GetFastDbContext db) =>
            db.Owned(UserId(user)).Select(s => new { s.Id, s.Tracking, s.Status, s.Cost, s.Expected }).ToListAsync());
        sender.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal user, GetFastDbContext db) =>
            await db.Owned(UserId(user)).Where(s => s.Id == id).Select(s => new
            {
                s.Id, s.Tracking, s.Status, s.Expected, s.Cost, s.Weight, s.Zone, s.DeclaredValue,
                s.Dimensions, s.Pickup, s.Recipient, s.Address, s.Phone, s.Attempts
            }).SingleOrDefaultAsync() is { } result ? Results.Ok(result) : Results.NotFound());
        sender.MapGet("/{id:guid}/events", async (Guid id, ClaimsPrincipal user, GetFastDbContext db) =>
        {
            if (!await db.Owned(UserId(user)).AnyAsync(s => s.Id == id)) return Results.NotFound();
            return Results.Ok(await db.Events.Where(e => e.ShipmentId == id).OrderBy(e => e.Id)
                .Select(e => new { e.At, e.Action, e.NewStatus, e.NewDate }).ToListAsync());
        });
        sender.MapPost("/{id:guid}/cancel", (Guid id, ClaimsPrincipal user, DeliveryService service) =>
            service.OwnerAction(UserId(user), id, cancel: true));
        sender.MapPost("/{id:guid}/code", (Guid id, ClaimsPrincipal user, DeliveryService service) =>
            service.OwnerAction(UserId(user), id, cancel: false));

        courier.MapGet("", (ClaimsPrincipal user, GetFastDbContext db) =>
            db.Assigned(UserId(user)).Select(s => new { s.Id, s.Status, s.Expected }).ToListAsync());
        courier.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal user, GetFastDbContext db) =>
            await db.Assigned(UserId(user)).Where(s => s.Id == id).Select(s => new
            {
                s.Id, s.Status, s.Expected, s.Phone,
                Address = s.Status == Stage.InTransit ? s.Address : s.Pickup
            }).SingleOrDefaultAsync() is { } result ? Results.Ok(result) : Results.NotFound());
        courier.MapPost("/{id:guid}/pickup", (Guid id, ClaimsPrincipal user, DeliveryService service) =>
            service.Complete(UserId(user), id, Stage.PickedUp));
        courier.MapPost("/{id:guid}/failed", (Guid id, Failure request, ClaimsPrincipal user, DeliveryService service) =>
            service.Complete(UserId(user), id, Stage.Failed, request.Reason));
        courier.MapPost("/{id:guid}/return", (Guid id, ClaimsPrincipal user, DeliveryService service) =>
            service.Complete(UserId(user), id, Stage.Returned));
        courier.MapPost("/{id:guid}/deliver", (Guid id, Confirmation request, ClaimsPrincipal user, DeliveryService service) =>
            service.Deliver(UserId(user), id, request));

        dispatch.MapGet("/couriers", (GetFastDbContext db) =>
            db.ActiveCouriers().Select(id => new { id }).ToListAsync());
        dispatch.MapGet("/shipments", (bool? needsReassignment, GetFastDbContext db) =>
            db.Shipments.Where(s => !needsReassignment.HasValue || s.NeedsReassignment == needsReassignment)
                .Select(s => new { s.Id, s.SenderId, s.Status, s.NeedsReassignment, s.Version, s.CourierId, s.Expected, s.Attempts,
                s.Cost, s.Pickup, s.Address, s.Phone, s.Recipient, blocked = s.WrongCodes >= 5 }).ToListAsync());
        dispatch.MapPost("/shipments/{id:guid}/assign", (Guid id, Assignment order, ClaimsPrincipal user, DeliveryService service) =>
            service.Assign(UserId(user), id, order));
        dispatch.MapPost("/shipments/{id:guid}/reassign", (Guid id, Reassignment order, ClaimsPrincipal user, DeliveryService service) =>
            service.Reassign(UserId(user), id, order));
        dispatch.MapPost("/shipments/{id:guid}/return", (Guid id, ReturnOrder order, ClaimsPrincipal user, DeliveryService service) =>
            service.StartReturn(UserId(user), id, order));
        dispatch.MapGet("/shipments/{id:guid}/events", async (Guid id, GetFastDbContext db) =>
            await db.Shipments.AnyAsync(s => s.Id == id) ?
                Results.Ok(await db.Events.Where(e => e.ShipmentId == id).OrderBy(e => e.Id).ToListAsync()) :
                Results.NotFound());

        endpoints.MapGet("/track/{trackNumber}", async (string trackNumber, GetFastDbContext db) =>
            await db.Tracked(trackNumber).Select(s => new { s.Status, s.Expected, s.Attempts })
                .SingleOrDefaultAsync() is { } result ? Results.Ok(result) : Results.NotFound()).AllowAnonymous();
        endpoints.MapPost("/track/{trackNumber}/reschedule", (string trackNumber, Reschedule request, DeliveryService service) =>
            service.MoveDate(trackNumber, request)).AllowAnonymous();
    }
}
