using GetFast.Api.Administration;
using GetFast.Api.Delivery;
using GetFast.Api.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace GetFast.Api.Data;

public class GetFastDbContext(DbContextOptions<GetFastDbContext> options)
    : IdentityDbContext<AppUser, IdentityRole<Guid>, Guid>(options)
{
    public DbSet<EmployeeInvitation> Invitations => Set<EmployeeInvitation>();
    public DbSet<ModerationCase> Cases => Set<ModerationCase>();
    public DbSet<AdminAuditEvent> AdminAudit => Set<AdminAuditEvent>();
    public DbSet<Shipment> Shipments => Set<Shipment>();
    public DbSet<ShipmentEvent> Events => Set<ShipmentEvent>();
    public DbSet<Tariff> Tariffs => Set<Tariff>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<AppUser>().Property(u => u.AccessVersion).HasDefaultValue(1L).IsConcurrencyToken();
        builder.Entity<AppUser>().HasIndex(u => u.NormalizedEmail).HasDatabaseName("EmailIndex").IsUnique();
        builder.Entity<IdentityUserRole<Guid>>().HasIndex(r => r.UserId).IsUnique();

        var invitation = builder.Entity<EmployeeInvitation>();
        invitation.HasOne<AppUser>().WithOne().HasForeignKey<EmployeeInvitation>(i => i.UserId);
        invitation.HasIndex(i => i.TokenHash).IsUnique();
        var cases = builder.Entity<ModerationCase>();
        cases.HasOne<AppUser>().WithMany().HasForeignKey(c => c.ReporterId).OnDelete(DeleteBehavior.Restrict);
        cases.HasOne<AppUser>().WithMany().HasForeignKey(c => c.SubjectId).OnDelete(DeleteBehavior.Restrict);
        cases.HasOne<AppUser>().WithMany().HasForeignKey(c => c.ReviewerId).OnDelete(DeleteBehavior.Restrict);
        cases.HasOne<Shipment>().WithMany().HasForeignKey(c => c.ShipmentId).OnDelete(DeleteBehavior.Restrict);
        cases.HasOne<ModerationCase>().WithMany().HasForeignKey(c => c.PreviousCaseId).OnDelete(DeleteBehavior.Restrict);
        cases.HasIndex(c => new { c.Status, c.CreatedUtc });
        var audit = builder.Entity<AdminAuditEvent>();
        audit.HasOne<AppUser>().WithMany().HasForeignKey(a => a.ActorId).OnDelete(DeleteBehavior.Restrict);
        audit.HasOne<AppUser>().WithMany().HasForeignKey(a => a.SubjectId).OnDelete(DeleteBehavior.Restrict);
        audit.HasOne<ModerationCase>().WithMany().HasForeignKey(a => a.CaseId).OnDelete(DeleteBehavior.Restrict);

        audit.HasIndex(a => new { a.ActorId, a.OperationId }).IsUnique();
        audit.HasIndex(a => new { a.SubjectId, a.Id });
        var shipment = builder.Entity<Shipment>();
        shipment.HasIndex(s => s.Tracking).IsUnique();
        shipment.HasIndex(s => s.SenderId);
        shipment.HasIndex(s => s.CourierId);
        shipment.HasOne<AppUser>().WithMany().HasForeignKey(s => s.SenderId).OnDelete(DeleteBehavior.Restrict);
        shipment.HasOne<AppUser>().WithMany().HasForeignKey(s => s.CourierId).OnDelete(DeleteBehavior.Restrict);
        shipment.HasOne<Tariff>().WithMany().HasForeignKey(s => s.Zone).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<ShipmentEvent>().HasOne<Shipment>().WithMany()
            .HasForeignKey(e => e.ShipmentId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<Tariff>().HasData(
            new Tariff { Id = 1, BaseCost = 100, PerKg = 20 },
            new Tariff { Id = 2, BaseCost = 200, PerKg = 30 });
        builder.Entity<IdentityRole<Guid>>().HasData(
            new IdentityRole<Guid> { Id = Guid.Parse("10000000-0000-0000-0000-000000000004"), Name = RoleNames.Admin, NormalizedName = "ADMIN", ConcurrencyStamp = "admin-v1" },
            new IdentityRole<Guid> { Id = Guid.Parse("10000000-0000-0000-0000-000000000001"), Name = RoleNames.Sender, NormalizedName = "SENDER", ConcurrencyStamp = "sender-v1" },
            new IdentityRole<Guid> { Id = Guid.Parse("10000000-0000-0000-0000-000000000002"), Name = RoleNames.Courier, NormalizedName = "COURIER", ConcurrencyStamp = "courier-v1" },
            new IdentityRole<Guid> { Id = Guid.Parse("10000000-0000-0000-0000-000000000003"), Name = RoleNames.Dispatcher, NormalizedName = "DISPATCHER", ConcurrencyStamp = "dispatcher-v1" });
    }
}
