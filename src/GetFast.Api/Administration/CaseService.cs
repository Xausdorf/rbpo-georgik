using GetFast.Api.Data;
using GetFast.Api.Identity;
using Microsoft.EntityFrameworkCore;

namespace GetFast.Api.Administration;

public record OpenCase(Guid SubjectId, Guid? ShipmentId, string Category, string Description, Guid? PreviousCaseId = null);
public record EscalateCase(uint ExpectedVersion, Guid ReviewerId, DateTimeOffset ReviewByUtc, string Conclusion);
public record CaseDecision(uint ExpectedVersion, string Decision, string Conclusion);

public sealed class CaseService(GetFastDbContext db)
{
    public async Task<IResult> Open(Guid actor, OpenCase input, bool dispatcher)
    {
        if (input.SubjectId == actor || string.IsNullOrWhiteSpace(input.Description) ||
            input.Description.Length > 1000 ||
            input.Category is not ("DeliveryDisputed" or "ParcelLost" or "Misconduct" or "AccountSecurity") ||
            (input.ShipmentId == null && (dispatcher || input.Category is "DeliveryDisputed" or "ParcelLost")))
            return Results.BadRequest();

        var subject = await (from link in db.UserRoles join r in db.Roles on link.RoleId equals r.Id
                             where link.UserId == input.SubjectId select r.Name).SingleOrDefaultAsync();
        if (subject == null || subject == RoleNames.Admin) return Results.NotFound();
        if (input.ShipmentId is { } shipmentId)
        {
            // После вручения CourierId уже очищен. Исполнителя подтверждает история.
            var related = await db.Shipments.AnyAsync(s => s.Id == shipmentId &&
                (s.SenderId == input.SubjectId || s.CourierId == input.SubjectId ||
                 db.Events.Any(e => e.ShipmentId == s.Id && (e.ActorId == input.SubjectId ||
                     e.NewCourier == input.SubjectId || e.OldCourier == input.SubjectId))));
            if (!related) return Results.NotFound();
        }
        if (input.PreviousCaseId is { } previous &&
            (dispatcher || !await db.Cases.AnyAsync(c => c.Id == previous && c.SubjectId == input.SubjectId &&
                c.Status == CaseStatus.Resolved && c.ReviewerId == actor))) return Results.NotFound();
        var item = new ModerationCase
        {
            ReporterId = actor, SubjectId = input.SubjectId, ShipmentId = input.ShipmentId,
            PreviousCaseId = input.PreviousCaseId, Category = input.Category, Description = input.Description.Trim()
        };
        db.Cases.Add(item);
        Record(actor, item, "CaseOpened");
        await db.SaveChangesAsync();
        return Results.Created($"/{(dispatcher ? "dispatch" : "admin")}/cases/{item.Id}",
            new { item.Id, item.Status, item.Version });
    }

    public async Task<IResult> DispatchStatus(Guid actor, Guid id) =>
        await db.Cases.Where(c => c.Id == id && c.ReporterId == actor)
            .Select(c => new { c.Id, c.ShipmentId, c.Status, c.CreatedUtc, c.ResolvedUtc })
            .SingleOrDefaultAsync() is { } item ? Results.Ok(item) : Results.NotFound();

    public async Task<IResult> List(CaseStatus? status, Guid? subjectId, int offset)
    {
        if (offset < 0) return Results.BadRequest();
        var rows = db.Cases.AsQueryable();
        if (status.HasValue) rows = rows.Where(c => c.Status == status.Value);
        if (subjectId.HasValue) rows = rows.Where(c => c.SubjectId == subjectId);
        return Results.Ok(await rows.OrderByDescending(c => c.CreatedUtc).ThenBy(c => c.Id)
            .Skip(offset).Take(50).Select(c => new
            {
                c.Id, c.Status, c.SubjectId, c.Category, c.ReviewerId, c.ReviewByUtc, c.CreatedUtc, c.Version
            }).ToListAsync());
    }

    public async Task<IResult> Details(Guid actor, Guid id, bool events)
    {
        var item = await db.Cases.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id && c.ReviewerId == actor);
        if (item == null || (events && item.ShipmentId == null)) return Results.NotFound();
        Record(actor, item, events ? "ShipmentHistoryViewed" : "CaseViewed");
        await db.SaveChangesAsync();
        if (!events) return Results.Ok(item);
        return Results.Ok(await db.Events.Where(e => e.ShipmentId == item.ShipmentId).OrderBy(e => e.Id)
            .Select(e => new
            {
                e.Id, e.At, e.ActorId, e.Role, e.Action, e.Reason, e.OldStatus, e.NewStatus, e.OldCourier, e.NewCourier
            }).ToListAsync());
    }

    public async Task<IResult> Take(Guid actor, Guid id)
    {
        var item = await db.Cases.FindAsync(id);
        if (item == null) return Results.NotFound();
        if (item.Status != CaseStatus.Open) return Results.Conflict();
        item.ReviewerId = actor;
        item.Status = CaseStatus.InReview;
        Record(actor, item, "CaseTaken");
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    public async Task<IResult> Escalate(Guid actor, Guid id, EscalateCase input)
    {
        if (input.ReviewByUtc <= DateTimeOffset.UtcNow || string.IsNullOrWhiteSpace(input.Conclusion) ||
            input.Conclusion.Length > 1000) return Results.BadRequest();
        var item = await db.Cases.SingleOrDefaultAsync(c => c.Id == id && c.ReviewerId == actor);
        if (item == null) return Results.NotFound();
        if (item.Version != input.ExpectedVersion || item.Status != CaseStatus.InReview) return Results.Conflict();
        var reviewer = from link in db.UserRoles
                       join role in db.Roles on link.RoleId equals role.Id
                       join user in db.Users on link.UserId equals user.Id
                       where user.Id == input.ReviewerId && role.Name == RoleNames.Admin &&
                             user.AccountStatus == AccountStatus.Active
                       select link.UserId;
        if (!await reviewer.AnyAsync()) return Results.NotFound();
        item.Status = CaseStatus.Escalated;
        item.EscalationNote = input.Conclusion.Trim();
        item.ReviewByUtc = input.ReviewByUtc.UtcDateTime;
        item.ReviewerId = input.ReviewerId;
        Record(actor, item, "CaseEscalated");
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    public async Task<IResult> Resolve(Guid actor, Guid id, CaseDecision input)
    {
        var item = await db.Cases.SingleOrDefaultAsync(c => c.Id == id && c.ReviewerId == actor);
        if (item == null) return Results.NotFound();
        if (item.Version != input.ExpectedVersion ||
            item.Status is not (CaseStatus.InReview or CaseStatus.Escalated)) return Results.Conflict();
        if (string.IsNullOrWhiteSpace(input.Conclusion) || input.Conclusion.Length > 1000 ||
            input.Decision is not ("NoViolation" or "ViolationConfirmed" or "InsufficientEvidence"))
            return Results.BadRequest();

        item.Status = CaseStatus.Resolved;
        item.Decision = input.Decision;
        item.Conclusion = input.Conclusion.Trim();
        item.ResolvedUtc = DateTime.UtcNow;
        Record(actor, item, "CaseResolved", input.Decision);
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    private void Record(Guid actor, ModerationCase item, string action, string? reason = null) =>
        db.AdminAudit.Add(new AdminAuditEvent
        {
            ActorId = actor, SubjectId = item.SubjectId, CaseId = item.Id, Action = action, Reason = reason
        });
}
