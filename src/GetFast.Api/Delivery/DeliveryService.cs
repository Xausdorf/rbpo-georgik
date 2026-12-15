using GetFast.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace GetFast.Api.Delivery;

public sealed class DeliveryService(GetFastDbContext db, ReceiptCodes codes, ILogger<DeliveryService> log)
{
    private static bool Text(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 200;
    private static bool Digits(string? value, int length) =>
        value?.Length == length && value.All(char.IsAsciiDigit);

    public async Task<decimal?> Price(decimal weight, int zone)
    {
        if (weight is <= 0 or > 30) return null;
        var rate = await db.Tariffs.FindAsync(zone);
        return rate is null ? null : decimal.Round(rate.BaseCost + weight * rate.PerKg, 2, MidpointRounding.AwayFromZero);
    }

    public async Task<IResult> Create(Guid owner, CreateShipment request)
    {
        var cost = await Price(request.Weight, request.Zone);
        if (cost == null || !Text(request.Pickup) || !Text(request.Address) || !Text(request.Recipient) ||
            !Text(request.Dimensions) || request.DeclaredValue < 0 ||
            request.Phone is not { Length: >= 10 and <= 15 } || !request.Phone.All(char.IsAsciiDigit))
            return Results.BadRequest();

        var shipment = new Shipment
        {
            SenderId = owner, Weight = request.Weight, Zone = request.Zone, Cost = cost.Value,
            Pickup = request.Pickup, Address = request.Address, Phone = request.Phone, Recipient = request.Recipient,
            DeclaredValue = request.DeclaredValue, Dimensions = request.Dimensions
        };
        var code = codes.Issue(shipment);
        db.Shipments.Add(shipment);
        await Save(shipment, null, owner, "Sender", "Created");
        return Results.Created($"/shipments/{shipment.Id}",
            new { shipment.Id, shipment.Tracking, shipment.Cost, shipment.Status, code });
    }

    public async Task<IResult> OwnerAction(Guid owner, Guid id, bool cancel)
    {
        var s = await db.Owned(owner).SingleOrDefaultAsync(x => x.Id == id);
        if (s == null) return Results.NotFound();
        var before = s.State();
        if (cancel)
        {
            if (s.Status is not (Stage.Created or Stage.AwaitingPickup)) return Results.Conflict();
            s.Status = Stage.Cancelled;
            s.NeedsReassignment = false;
            s.CodeMac = null;
            s.CourierId = null;
            await Save(s, before, owner, "Sender", "Cancelled");
            return Results.NoContent();
        }
        if (s.WrongCodes >= 5 || s.Status is not (Stage.Created or Stage.AwaitingPickup or Stage.PickedUp
            or Stage.InTransit or Stage.Failed)) return Results.Conflict();
        var code = codes.Issue(s);
        await Save(s, before, owner, "Sender", "Reissued");
        return Results.Ok(new { code });
    }

    public async Task<IResult> Assign(Guid dispatcher, Guid id, Assignment order)
    {
        var s = await db.Shipments.FindAsync(id);
        if (s == null) return Results.NotFound();
        var before = s.State();
        if (s.NeedsReassignment) return Results.Conflict();
        if (await db.CheckCourier(order.CourierId) is { } problem) return problem;
        if (order.Expected.HasValue)
        {
            if (s.Status != Stage.Failed || order.Expected <= DateOnly.FromDateTime(DateTime.UtcNow))
                return Results.BadRequest();
            s.Expected = order.Expected.Value;
        }
        switch (s.Status)
        {
            case Stage.Created: s.Status = Stage.AwaitingPickup; break;
            case Stage.PickedUp:
            case Stage.Failed: s.Status = Stage.InTransit; break;
            case Stage.AwaitingPickup:
            case Stage.InTransit:
            case Stage.Returning:
                if (order.CourierId == s.CourierId) return Results.Conflict();
                break;
            default: return Results.Conflict();
        }
        s.CourierId = order.CourierId;
        await Save(s, before, dispatcher, "Dispatcher", "Assigned");
        return Results.NoContent();
    }

    public async Task<IResult> Reassign(Guid dispatcher, Guid id, Reassignment order)
    {
        var s = await db.Shipments.FindAsync(id);
        if (s == null) return Results.NotFound();
        if (!s.NeedsReassignment || s.Version != order.ExpectedVersion ||
            s.Status is not (Stage.AwaitingPickup or Stage.InTransit or Stage.Returning) ||
            (s.Status != Stage.AwaitingPickup && !order.HandoverConfirmed)) return Results.Conflict();
        if (await db.CheckCourier(order.CourierId) is { } problem) return problem;

        var before = s.State();
        s.CourierId = order.CourierId;
        s.NeedsReassignment = false;
        await Save(s, before, dispatcher, "Dispatcher", "Reassigned",
            s.Status == Stage.AwaitingPickup ? null : "HandoverConfirmed");
        return Results.NoContent();
    }

    public async Task<IResult> StartReturn(Guid dispatcher, Guid id, ReturnOrder order)
    {
        var s = await db.Shipments.FindAsync(id);
        if (s == null) return Results.NotFound();
        if (s.Status != Stage.Failed) return Results.Conflict();
        if (order.Reason is not ("Refused" or "AttemptsExhausted" or "Blocked")) return Results.BadRequest();
        if (await db.CheckCourier(order.CourierId) is { } problem) return problem;
        if (order.Reason == "Blocked" && s.WrongCodes < 5) return Results.Conflict();
        var before = s.State();
        s.Status = Stage.Returning;
        s.CodeMac = null;
        s.CourierId = order.CourierId;
        await Save(s, before, dispatcher, "Dispatcher", "ReturnStarted", order.Reason);
        return Results.NoContent();
    }

    public async Task<IResult> Complete(Guid courier, Guid id, Stage target, string? reason = null)
    {
        var s = await db.Assigned(courier).SingleOrDefaultAsync(x => x.Id == id);
        if (s == null) return Results.NotFound();
        if ((s.Status, target) is not ((Stage.AwaitingPickup, Stage.PickedUp)
            or (Stage.InTransit, Stage.Failed) or (Stage.Returning, Stage.Returned)))
            return Results.Conflict();
        var before = s.State();
        if (target == Stage.Failed)
        {
            if (reason is not ("Absent" or "Refused" or "Blocked")) return Results.BadRequest();
            if (reason == "Blocked" && s.WrongCodes < 5) return Results.Conflict();
            s.Attempts++;
        }
        s.Status = target;
        s.CourierId = null;
        await Save(s, before, courier, "Courier", target.ToString(), reason);
        return Results.NoContent();
    }

    public async Task<IResult> Deliver(Guid courier, Guid id, Confirmation request)
    {
        // Повторяем только запись ошибки. Заново проверяем назначение и остаток попыток.
        for (var retry = 0; ; retry++)
        {
            var s = await db.Assigned(courier).SingleOrDefaultAsync(x => x.Id == id);
            if (s == null) return Results.NotFound();
            if (s.Status != Stage.InTransit || s.WrongCodes >= 5) return Results.Conflict();
            if (!Digits(request.Code, 6)) return Results.BadRequest();
            var before = s.State();
            if (codes.Matches(s, request.Code))
            {
                s.Status = Stage.Delivered;
                s.CodeMac = null;
                s.CourierId = null;
                s.Attempts++;
                await Save(s, before, courier, "Courier", "Delivered");
                return Results.NoContent();
            }
            s.WrongCodes++;
            try
            {
                await Save(s, before, courier, "Courier", s.WrongCodes == 5 ? "Blocked" : "WrongCode");
                return Results.BadRequest();
            }
            catch (DbUpdateConcurrencyException) when (retry < 5)
            {
                db.ChangeTracker.Clear();
            }
        }
    }

    public async Task<IResult> MoveDate(string tracking, Reschedule request)
    {
        var s = await db.Tracked(tracking).SingleOrDefaultAsync();
        if (s == null) return Results.NotFound();
        if (s.Status != Stage.Failed || s.Reschedules >= 2 || s.WrongPhones >= 3)
            return Results.Conflict();
        if (!Digits(request.LastFour, 4) || request.Expected <= DateOnly.FromDateTime(DateTime.UtcNow)
            || request.Expected == s.Expected) return Results.BadRequest();
        var before = s.State();
        if (!s.Phone.EndsWith(request.LastFour, StringComparison.Ordinal))
        {
            s.WrongPhones++;
            await Save(s, before, null, "Recipient", "WrongPhone");
            return Results.BadRequest();
        }
        s.Expected = request.Expected;
        s.Reschedules++;
        await Save(s, before, null, "Recipient", "Rescheduled");
        return Results.NoContent();
    }

    // SaveChanges проверяет xmin и сохраняет отправление вместе с событием за одну транзакцию.
    private async Task Save(Shipment s, Snapshot? old, Guid? actor, string role, string action, string? reason = null)
    {
        db.Events.Add(new ShipmentEvent
        {
            ShipmentId = s.Id, ActorId = actor, Role = role, Action = action, Reason = reason,
            OldStatus = old?.Status, NewStatus = s.Status, OldCourier = old?.CourierId,
            NewCourier = s.CourierId, OldDate = old?.Expected, NewDate = s.Expected
        });
        await db.SaveChangesAsync();
        if (old?.Status != s.Status)
            log.LogInformation("SMS stub: status {Status}", s.Status);
    }
}
