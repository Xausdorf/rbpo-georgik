using Microsoft.AspNetCore.Identity;

namespace GetFast.Api.Identity;

public enum AccountStatus { Active, Invited, Suspended }

public sealed class AppUser : IdentityUser<Guid>
{
    public AccountStatus AccountStatus { get; set; } = AccountStatus.Active;
    public long AccessVersion { get; set; } = 1;
    public DateTime? SuspendedAtUtc { get; set; }
}
