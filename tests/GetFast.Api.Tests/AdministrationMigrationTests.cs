using GetFast.Api.Data;
using GetFast.Api.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace GetFast.Api.Tests;

public sealed class AdministrationMigrationTests(PostgreSqlFixture postgres) : IClassFixture<PostgreSqlFixture>
{
    [Fact]
    public async Task Upgrade_PreservesSenderShipmentAndHistory()
    {
        await using var db = new GetFastDbContext(new DbContextOptionsBuilder<GetFastDbContext>()
            .UseNpgsql(postgres.ConnectionString).Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261213080304_ShipmentLifecycle");
        var sender = Guid.NewGuid();
        var parcel = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "AspNetUsers" ("Id","EmailConfirmed","PhoneNumberConfirmed","TwoFactorEnabled",
                "LockoutEnabled","AccessFailedCount") VALUES ({sender},false,false,false,false,0);
            INSERT INTO "AspNetUserRoles" ("UserId","RoleId") SELECT {sender},"Id" FROM "AspNetRoles" WHERE "Name"='Sender';
            INSERT INTO "Shipments" ("Id","SenderId","Tracking","Pickup","Address","Recipient","Phone","Dimensions",
                "DeclaredValue","Weight","Zone","Cost","Status","Expected","WrongCodes","Attempts","Reschedules","WrongPhones")
                VALUES ({parcel},{sender},'old','a','b','c','00000000000','1x1x1',100,2,1,140,0,CURRENT_DATE,0,0,0,0);
            INSERT INTO "Events" ("ShipmentId","ActorId","Role","At","Action","NewStatus","NewDate")
                VALUES ({parcel},{sender},'Sender',now(),'Created',0,CURRENT_DATE);
            """);
        await migrator.MigrateAsync();
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        var user = await db.Users.SingleAsync();
        Assert.Equal(AccountStatus.Active, user.AccountStatus);
        Assert.Equal(1, user.AccessVersion);
        Assert.Equal("Sender", await (from l in db.UserRoles join r in db.Roles on l.RoleId equals r.Id
                                    where l.UserId == sender select r.Name).SingleAsync());
        Assert.True(await db.Roles.AnyAsync(r => r.Name == "Admin"));
        var shipment = await db.Shipments.SingleAsync();
        Assert.Equal(sender, shipment.SenderId);
        Assert.False(shipment.NeedsReassignment);
        Assert.Equal(parcel, (await db.Events.SingleAsync()).ShipmentId);
    }
}
