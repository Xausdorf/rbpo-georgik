using GetFast.Api.Auth;
using GetFast.Api.Data;
using GetFast.Api.Delivery;
using GetFast.Api.Identity;
using Microsoft.EntityFrameworkCore;

namespace GetFast.Api.Administration;

public record FindAccount(string Email);
public record RevokeSessions(long ExpectedVersion);
public record AccountDecision(long ExpectedVersion, string Reason, Guid? CaseId = null, Guid? OperationId = null);

public sealed class AccountService(GetFastDbContext db)
{
    private sealed class AccountInfo
    {
        public Guid Id { get; init; }
        public string? Email { get; init; }
        public string? Role { get; init; }
        public AccountStatus Status { get; init; }
        public long AccessVersion { get; init; }
        public DateTime? SuspendedAtUtc { get; init; }
    }

    private IQueryable<AccountInfo> Accounts =>
        from u in db.Users
        join link in db.UserRoles on u.Id equals link.UserId
        join role in db.Roles on link.RoleId equals role.Id
        select new AccountInfo
        {
            Id = u.Id, Email = u.Email, Role = role.Name, Status = u.AccountStatus,
            AccessVersion = u.AccessVersion, SuspendedAtUtc = u.SuspendedAtUtc
        };

    public async Task<IResult> List(string? role, AccountStatus? status, string? email, int offset)
    {
        if (offset < 0 || email?.Length > 256 || role?.Length > 32) return Results.BadRequest();
        var rows = Accounts;
        if (role != null) rows = rows.Where(u => u.Role == role);
        if (status.HasValue) rows = rows.Where(u => u.Status == status.Value);
        if (email != null)
        {
            var normalized = email.Trim().ToUpperInvariant();
            rows = rows.Where(u => db.Users.Any(a => a.Id == u.Id && a.NormalizedEmail == normalized));
        }
        return Results.Ok(await rows.OrderBy(u => u.Id).Skip(offset).Take(50).ToListAsync());
    }

    public async Task<IResult> Details(Guid id) =>
        await Accounts.SingleOrDefaultAsync(u => u.Id == id) is { } info ? Results.Ok(info) : Results.NotFound();

    public async Task<IResult> Revoke(Guid actor, Guid id, RevokeSessions input)
    {
        if (input.ExpectedVersion < 1) return Results.BadRequest();
        if (actor == id || await Accounts.AnyAsync(a => a.Id == id && a.Role == RoleNames.Admin))
            return Results.Forbid();
        var user = await db.LockAccount(id);
        if (user == null) return Results.NotFound();
        if (user.AccessVersion != input.ExpectedVersion || user.AccountStatus != AccountStatus.Active)
            return Results.Conflict();

        user.AccessVersion++;
        user.ConcurrencyStamp = Guid.NewGuid().ToString();
        db.AdminAudit.Add(new AdminAuditEvent
        {
            Action = "SessionsRevoked", ActorId = actor, SubjectId = id, AccessVersion = user.AccessVersion
        });
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    public async Task<IResult> ChangeAccess(Guid actor, Guid id, AccountDecision input, bool suspend)
    {
        if (actor == id) return Results.Forbid();
        if (input.ExpectedVersion < 1 || input.OperationId == Guid.Empty || (suspend
            ? input.Reason is not ("EmploymentEnded" or "Investigation" or "Abuse" or "Compromised")
            : input.Reason is not ("AppealAccepted" or "InvestigationClosed" or "AccountRecovered")))
            return Results.BadRequest();
        if (suspend && (input.Reason is "Investigation" or "Abuse") && input.CaseId == null)
            return Results.BadRequest();

        var info = await Accounts.SingleOrDefaultAsync(u => u.Id == id);
        if (info == null) return Results.NotFound();
        if (info.Role is not (RoleNames.Sender or RoleNames.Courier or RoleNames.Dispatcher))
            return Results.Forbid();
        if (input.Reason == "EmploymentEnded" && info.Role == RoleNames.Sender) return Results.BadRequest();
        var user = await db.LockAccount(id);
        if (user == null) return Results.NotFound();
        var action = suspend ? "Suspended" : "Reinstated";
        if (input.OperationId is { } operation)
        {
            var previous = await db.AdminAudit.SingleOrDefaultAsync(a => a.ActorId == actor && a.OperationId == operation);
            if (previous != null)
            {
                if (previous.SubjectId != id || previous.Action != action || previous.Reason != input.Reason ||
                    previous.CaseId != input.CaseId || previous.AccessVersion - 1 != input.ExpectedVersion)
                    return Results.Conflict();
                return suspend ? Results.Ok(new { needsReassignment = previous.AffectedShipments, previous.AccessVersion })
                    : Results.NoContent();
            }
        }
        if (user.AccessVersion != input.ExpectedVersion ||
            user.AccountStatus != (suspend ? AccountStatus.Active : AccountStatus.Suspended))
            return Results.Conflict();

        if (input.CaseId is { } caseId)
        {
            var item = await db.Cases.FromSql($"SELECT *, xmin FROM \"Cases\" WHERE \"Id\" = {caseId} FOR SHARE")
                .SingleOrDefaultAsync();
            if (item?.SubjectId != id || item.ReviewerId != actor) return Results.NotFound();
            if (item.Status is not (CaseStatus.InReview or CaseStatus.Escalated) &&
                !(item.Status == CaseStatus.Resolved && (!suspend || item.Decision == "ViolationConfirmed")))
                return Results.Conflict();
        }

        user.AccountStatus = suspend ? AccountStatus.Suspended : AccountStatus.Active;
        user.SuspendedAtUtc = suspend ? DateTime.UtcNow : null;
        user.AccessVersion++;
        user.ConcurrencyStamp = Guid.NewGuid().ToString();
        int count = 0;
        if (suspend && info.Role == RoleNames.Courier)
        {
            var tasks = await db.Assigned(id).OrderBy(s => s.Id).ToListAsync();
            foreach (var task in tasks)
            {
                task.CourierId = null;
                task.NeedsReassignment = true;
                db.Events.Add(new ShipmentEvent
                {
                    ShipmentId = task.Id, ActorId = actor, Role = RoleNames.Admin, Action = "AssignmentSuspended",
                    OldStatus = task.Status, NewStatus = task.Status, OldCourier = id,
                    OldDate = task.Expected, NewDate = task.Expected
                });
            }
            count = tasks.Count;
        }
        db.AdminAudit.Add(new AdminAuditEvent
        {
            Action = action, OperationId = input.OperationId, ActorId = actor, SubjectId = id,
            CaseId = input.CaseId, Reason = input.Reason, AccessVersion = user.AccessVersion, AffectedShipments = count
        });
        await db.SaveChangesAsync();
        return suspend ? Results.Ok(new { needsReassignment = count, user.AccessVersion }) : Results.NoContent();
    }

    public async Task<IResult> Audit(Guid? subjectId, Guid? caseId, Guid? actorId, DateTimeOffset? from,
        DateTimeOffset? until, int offset)
    {
        if (offset < 0 || from > until) return Results.BadRequest();
        var rows = db.AdminAudit.AsNoTracking();
        if (subjectId.HasValue) rows = rows.Where(a => a.SubjectId == subjectId);
        if (caseId.HasValue) rows = rows.Where(a => a.CaseId == caseId);
        if (actorId.HasValue) rows = rows.Where(a => a.ActorId == actorId);
        if (from.HasValue) rows = rows.Where(a => a.AtUtc >= from.Value.UtcDateTime);
        if (until.HasValue) rows = rows.Where(a => a.AtUtc < until.Value.UtcDateTime);
        return Results.Ok(await rows.OrderByDescending(a => a.Id).Skip(offset).Take(50).ToListAsync());
    }
}
