using System.Security.Cryptography;
using System.Text;
using GetFast.Api.Auth;
using GetFast.Api.Data;
using GetFast.Api.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace GetFast.Api.Administration;

public record InviteEmployee(string Email);
public record ActivateEmployee(Guid UserId, string Token, string Password);

// На стенде доступ к письму есть только у оператора контейнера. В Production выдача отключена.
public sealed class DevelopmentInbox(IWebHostEnvironment environment)
{
    public bool Enabled => environment.IsDevelopment();
    public static string FileName(Guid id) => Path.Combine(Path.GetTempPath(), $"getfast-{id:D}.invite");

    public void Deliver(Guid id, string token)
    {
        if (!Enabled) throw new InvalidOperationException("Не настроена доставка приглашений.");
        var temp = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var stream = new FileStream(temp, options))
                stream.Write(Encoding.ASCII.GetBytes(token));
            File.Move(temp, FileName(id), overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}

public sealed class EmployeeService(GetFastDbContext db, UserManager<AppUser> users, DevelopmentInbox inbox)
{
    public async Task<IResult> Invite(Guid actor, InviteEmployee input, string role)
    {
        if (!inbox.Enabled) return Results.StatusCode(503);
        if (role is not (RoleNames.Courier or RoleNames.Dispatcher) ||
            !AuthEndpoints.ValidEmail(input.Email)) return Results.BadRequest();

        var email = input.Email.Trim();
        if (await users.FindByEmailAsync(email) != null) return Results.Conflict();
        var user = new AppUser
        {
            Id = Guid.NewGuid(), UserName = email, Email = email, AccountStatus = AccountStatus.Invited
        };
        var created = await users.CreateAsync(user);
        if (!created.Succeeded)
            return created.Errors.Any(e => e.Code is "DuplicateEmail" or "DuplicateUserName")
                ? Results.Conflict() : Results.BadRequest();
        if (!(await users.AddToRoleAsync(user, role)).Succeeded) return Results.Conflict();
        return await Issue(actor, user.Id, role, null);
    }

    public async Task<IResult> Resend(Guid actor, Guid id)
    {
        if (!inbox.Enabled) return Results.StatusCode(503);
        var account = await db.LockAccount(id);
        if (account == null) return Results.NotFound();
        if (account.AccountStatus != AccountStatus.Invited) return Results.Conflict();
        var invitation = await db.Invitations.FindAsync(id);
        if (invitation == null) return Results.Conflict();
        return await Issue(actor, id, null, invitation);
    }

    private async Task<IResult> Issue(Guid actor, Guid id, string? role, EmployeeInvitation? previous)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var invitation = previous ?? new EmployeeInvitation { UserId = id, TokenHash = "" };
        invitation.TokenHash = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));
        invitation.ExpiresUtc = DateTime.UtcNow.AddMinutes(30);
        if (previous == null) db.Invitations.Add(invitation);
        db.AdminAudit.Add(new AdminAuditEvent
        {
            ActorId = actor, SubjectId = id, Action = previous == null ? "Invited" : "InvitationReissued",
            Reason = role
        });
        await db.SaveChangesAsync();
        inbox.Deliver(id, token);
        return previous == null
            ? Results.Created($"/admin/users/{id}", new { id, role, status = "Invited", invitation.ExpiresUtc })
            : Results.NoContent();
    }

    public async Task<IResult> Activate(ActivateEmployee input)
    {
        if (!inbox.Enabled) return Results.StatusCode(503);
        if (input.Token is not { Length: 64 } || !input.Token.All(char.IsAsciiHexDigit) ||
            input.Password is not { Length: > 0 and <= 128 }) return Results.BadRequest();

        await using var tx = await db.Database.BeginTransactionAsync();
        var user = await db.LockAccount(input.UserId);
        if (user?.AccountStatus != AccountStatus.Invited) return Results.BadRequest();
        var invitation = await db.Invitations.FindAsync(input.UserId);
        if (invitation == null || invitation.ExpiresUtc <= DateTime.UtcNow ||
            !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(invitation.TokenHash),
                SHA256.HashData(Encoding.ASCII.GetBytes(input.Token)))) return Results.BadRequest();

        user.AccountStatus = AccountStatus.Active;
        user.AccessVersion++;
        if (!(await users.AddPasswordAsync(user, input.Password)).Succeeded) return Results.BadRequest();
        db.Invitations.Remove(invitation);
        db.AdminAudit.Add(new AdminAuditEvent
        {
            Action = "Activated", ActorId = user.Id, SubjectId = user.Id, AccessVersion = user.AccessVersion
        });
        await db.SaveChangesAsync();
        File.Delete(DevelopmentInbox.FileName(user.Id));
        await tx.CommitAsync();
        return Results.NoContent();
    }
}
