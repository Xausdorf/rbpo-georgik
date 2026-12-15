using System.Net.Http.Json;
using System.Text.Json;
using GetFast.Api.Administration;
using GetFast.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static System.Net.HttpStatusCode;

namespace GetFast.Api.Tests;

// Те же участники, перехватчик записи и настоящая база, что и у сценариев доставки.
public sealed partial class DeliveryTests
{
    private Task<HttpClient> Admin() => Login(root.AdminEmail, root.AdminPassword);

    private static async Task<Guid> Find(HttpClient admin, string email) =>
        (await Post(admin, "/admin/users/search", new { email }, OK))[0].GetProperty("id").GetGuid();

    [Theory]
    [InlineData("couriers", "Courier", "/courier/tasks")]
    [InlineData("dispatchers", "Dispatcher", "/dispatch/shipments")]
    public async Task Invite_EmployeeSetsPasswordOnce(string route, string role, string allowed)
    {
        using var admin = await Admin();
        var email = AuthTestData.Email();
        var password = AuthTestData.Password();
        var path = "/admin/" + route;
        await Post(dispatcher, path, new { email }, Forbidden);
        await Post(admin, path, new { email, role = "Admin" }, BadRequest);
        await Post(admin, path, new { email, password }, BadRequest);
        var created = await Post(admin, path, new { email }, Created);
        var userId = created.GetProperty("id").GetGuid();
        var file = DevelopmentInbox.FileName(userId);
        try
        {
            var old = await File.ReadAllTextAsync(file);
            Assert.DoesNotContain(old, created.GetRawText());
            Assert.Equal(role, created.GetProperty("role").GetString());
            await Post(admin, path, new { email = email.ToUpperInvariant() }, Conflict);
            await Post(guest, "/auth/login", new { email, password }, Unauthorized);
            var user = $"/admin/users/{userId}";
            Assert.Equal("Invited", (await Get(admin, user)).GetProperty("status").GetString());
            await using var scope = server.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<GetFastDbContext>();
            var invitation = await db.Invitations.SingleAsync(i => i.UserId == userId);
            Assert.NotEqual(old, invitation.TokenHash);
            invitation.ExpiresUtc = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
            await Post(guest, "/auth/activate", new { userId, token = old, password }, BadRequest);
            await Post(admin, user + "/resend-invitation", new { });
            var token = await File.ReadAllTextAsync(file);
            Assert.NotEqual(old, token);
            await Post(guest, "/auth/activate", new { userId, token = old, password }, BadRequest);
            await Post(guest, "/auth/activate", new { userId, token, password = "weak" }, BadRequest);
            var input = new { userId, token, password };
            var results = await Task.WhenAll(guest.PostAsJsonAsync("/auth/activate", input),
                guest.PostAsJsonAsync("/auth/activate", input));
            Assert.Equal([NoContent, BadRequest], results.Select(r => r.StatusCode).Order());
            Assert.False(File.Exists(file));
            Assert.False(await db.Invitations.AnyAsync(i => i.UserId == userId));
            await Post(admin, user + "/resend-invitation", new { }, Conflict);
            using var employee = await Login(email, password);
            Assert.Equal(OK, (await employee.GetAsync(allowed)).StatusCode);
            Assert.Equal(Forbidden, (await employee.GetAsync("/admin/audit")).StatusCode);
            var data = (await Get(admin, user)).GetRawText() + (await Get(admin, $"/admin/audit?subjectId={userId}")).GetRawText();
            foreach (var secret in new[] { old, token, password, "passwordHash", "securityStamp", "tokenHash" })
                Assert.DoesNotContain(secret, data);
            Assert.Contains("Activated", data);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task RevokeAndSuspend_InvalidatesEverySessionIncludingAfterReinstatement()
    {
        using var admin = await Admin();
        var id = await Find(admin, root.DispatcherEmail);
        var actor = await Find(admin, root.AdminEmail);
        var path = $"/admin/users/{id}";
        var end = new { expectedVersion = 1, reason = "EmploymentEnded" };
        await Post(admin, $"/admin/users/{actor}/suspend", end, Forbidden);
        await Post(admin, $"/admin/users/{actor}/revoke-sessions", new { expectedVersion = 1 }, Forbidden);
        using var session = await Login(root.DispatcherEmail, root.DispatcherPassword);
        await Post(admin, path + "/revoke-sessions", new { expectedVersion = 1 });
        foreach (var client in new[] { dispatcher, session })
            Assert.Equal(Unauthorized, (await client.GetAsync("/dispatch/shipments")).StatusCode);
        using var fresh = await Login(root.DispatcherEmail, root.DispatcherPassword);
        await Post(admin, path + "/suspend", end, Conflict);
        await Post(admin, path + "/suspend", new { expectedVersion = 2, reason = "Abuse" }, BadRequest);
        await Post(admin, path + "/suspend", new { expectedVersion = 2, reason = "EmploymentEnded" }, OK);
        await Post(guest, "/auth/login", new { email = root.DispatcherEmail, password = root.DispatcherPassword }, Unauthorized);
        Assert.Equal(Unauthorized, (await fresh.GetAsync("/dispatch/shipments")).StatusCode);
        await Post(admin, path + "/reinstate", new { expectedVersion = 3, reason = "AppealAccepted" });
        Assert.Equal(Unauthorized, (await fresh.GetAsync("/dispatch/shipments")).StatusCode);
        using var restored = await Login(root.DispatcherEmail, root.DispatcherPassword);
        Assert.Equal(OK, (await restored.GetAsync("/dispatch/shipments")).StatusCode);
        var audit = await Get(admin, $"/admin/audit?subjectId={id}&actorId={actor}");
        Assert.Equal(["Reinstated", "Suspended", "SessionsRevoked"],
            audit.EnumerateArray().Select(e => e.GetProperty("action").GetString()));
    }

    [Fact]
    public async Task Case_AssignedReviewerOnly_NoDeliverySecretsOrUnrelatedShipments()
    {
        using var admin = await Admin();
        await using var another = new GetFastApiFactory(postgres.ConnectionString, settings:
            new Dictionary<string, string?> { ["Jwt:SigningKey"] = root.SigningKey });
        using var reviewer = another.CreateClient();
        var token = await Post(reviewer, "/auth/login",
            new { email = another.AdminEmail, password = another.AdminPassword }, OK);
        reviewer.DefaultRequestHeaders.Authorization = new("Bearer", token.GetProperty("accessToken").GetString());
        var p = await EnRoute();
        await Post(k1, $"/courier/tasks/{p.Id}/deliver", new { p.Code });
        var complaint = new { shipmentId = p.Id, subjectId = first, category = "DeliveryDisputed", description = "Private text" };
        await Post(dispatcher, "/dispatch/cases", complaint with { subjectId = second }, NotFound);
        var item = await Post(dispatcher, "/dispatch/cases", complaint, Created);
        var id = item.GetProperty("id").GetGuid();
        var path = $"/admin/cases/{id}";
        Assert.Equal(NotFound, (await admin.GetAsync(path + "/events")).StatusCode);
        await Post(admin, path + "/take", new { });
        await Post(reviewer, path + "/take", new { }, Conflict);
        Assert.Equal(NotFound, (await reviewer.GetAsync(path)).StatusCode);
        Assert.Equal(NotFound, (await reviewer.GetAsync(path + "/events")).StatusCode);
        var events = (await Get(admin, path + "/events")).GetRawText();
        Assert.Contains("Delivered", events);
        foreach (var field in new[] { "phone", "address", "recipient", "tracking", "codeMac", "\"code\"" })
            Assert.DoesNotContain(field, events);
        var details = await Get(admin, path);
        Assert.Equal(complaint.description, details.GetProperty("description").GetString());
        var ban = new { expectedVersion = 1, reason = "Abuse", caseId = id };
        await Post(reviewer, $"/admin/users/{first}/suspend", ban, NotFound);
        await Post(admin, $"/admin/users/{second}/suspend", ban, NotFound);
        var operation = new { ban.expectedVersion, ban.reason, ban.caseId, operationId = Guid.NewGuid() };
        var firstResponse = await Post(admin, $"/admin/users/{first}/suspend", operation, OK);
        var replay = await Post(admin, $"/admin/users/{first}/suspend", operation, OK);
        Assert.Equal(firstResponse.GetRawText(), replay.GetRawText());
        await Post(admin, $"/admin/users/{first}/suspend", operation with { reason = "Investigation" }, Conflict);
        var expectedVersion = details.GetProperty("version").GetUInt32();
        var escalation = new { expectedVersion, reviewerId = await Find(admin, another.AdminEmail),
            reviewByUtc = DateTimeOffset.UtcNow.AddDays(1), conclusion = "Additional review" };
        await Post(admin, path + "/escalate", escalation with { reviewerId = second }, NotFound);
        await Post(admin, path + "/escalate", escalation with { reviewByUtc = DateTimeOffset.UtcNow.AddDays(-1) }, BadRequest);
        await Post(admin, path + "/escalate", escalation);
        var close = new { expectedVersion, decision = "ViolationConfirmed", conclusion = "Private decision" };
        await Post(admin, path + "/resolve", close, NotFound);
        await Post(reviewer, path + "/resolve", close, Conflict);
        close = close with { expectedVersion = (await Get(reviewer, path)).GetProperty("version").GetUInt32() };
        var race = await Task.WhenAll(reviewer.PostAsJsonAsync(path + "/resolve", close),
            reviewer.PostAsJsonAsync(path + "/resolve", close with { decision = "InsufficientEvidence" }));
        Assert.Equal([NoContent, Conflict], race.Select(r => r.StatusCode).Order());
        await Post(reviewer, path + "/resolve", close, Conflict);
        Assert.Equal(escalation.conclusion, (await Get(reviewer, path)).GetProperty("escalationNote").GetString());
        var followUp = new { previousCaseId = id, complaint.subjectId, complaint.shipmentId, complaint.category, complaint.description };
        await Post(admin, "/admin/cases", followUp, NotFound);
        await Post(reviewer, "/admin/cases", followUp, Created);
        var summary = await Get(dispatcher, $"/dispatch/cases/{id}");
        Assert.Equal("Resolved", summary.GetProperty("status").GetString());
        var audit = await Get(admin, $"/admin/audit?caseId={id}");
        Assert.Single(audit.EnumerateArray(), a => a.GetProperty("action").GetString() == "CaseResolved");
        Assert.Single(audit.EnumerateArray(), a => a.GetProperty("action").GetString() == "Suspended");
        Assert.Contains("ShipmentHistoryViewed", audit.GetRawText());
        Assert.DoesNotContain("Private", audit.GetRawText() + summary.GetRawText() +
            (await Get(reviewer, $"/admin/cases?subjectId={first}")).GetRawText());
    }
    [Fact]
    public async Task Suspend_QueuesOnlyLiveAssignments_AndPreservesCodeLimit()
    {
        using var admin = await Admin();
        var p = await EnRoute();
        var task = $"/courier/tasks/{p.Id}";
        for (var i = 0; i < 4; i++) await Post(k1, task + "/deliver", new { code = Wrong(p.Code) }, BadRequest);
        var q = await Create();
        await Assign(q.Id, first);
        var returned = await EnRoute();
        await Post(k1, $"/courier/tasks/{returned.Id}/failed", new { reason = "Absent" });
        await Post(dispatcher, $"/dispatch/shipments/{returned.Id}/return", new { courierId = first, reason = "Refused" });
        var result = await Post(admin, $"/admin/users/{first}/suspend",
            new { expectedVersion = 1, reason = "EmploymentEnded" }, OK);
        Assert.Equal(3, result.GetProperty("needsReassignment").GetInt32());
        await Post(k1, task + "/deliver", new { p.Code }, Unauthorized);
        Assert.DoesNotContain(first.ToString(), (await Get(dispatcher, "/dispatch/couriers")).GetRawText());
        var queue = await Get(dispatcher, "/dispatch/shipments?needsReassignment=true");
        foreach (var parcel in new[] { p, q, returned })
        {
            var row = queue.EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == parcel.Id);
            Assert.Equal(JsonValueKind.Null, row.GetProperty("courierId").ValueKind);
            var path = $"/dispatch/shipments/{parcel.Id}";
            var version = row.GetProperty("version").GetUInt32();
            var swap = new { courierId = second, expectedVersion = version, handoverConfirmed = parcel != q };
            await Post(dispatcher, path + "/assign", new { courierId = second }, Conflict);
            await Post(admin, path + "/reassign", swap, Forbidden);
            await Post(dispatcher, path + "/reassign", swap with { expectedVersion = 0 }, Conflict);
            await Post(dispatcher, path + "/reassign", swap with { courierId = first }, Conflict);
            if (parcel != q) await Post(dispatcher, path + "/reassign", swap with { handoverConfirmed = false }, Conflict);
            await Post(dispatcher, path + "/reassign", swap);
            await Post(dispatcher, path + "/reassign", swap, Conflict);
            var history = await History(parcel.Id);
            Assert.Equal("AssignmentSuspended", history[history.GetArrayLength() - 2].GetProperty("action").GetString());
            Assert.Equal("Reassigned", history[history.GetArrayLength() - 1].GetProperty("action").GetString());
        }
        await Post(k2, $"/courier/tasks/{q.Id}/pickup", new { });
        await Post(k2, $"/courier/tasks/{returned.Id}/return", new { });
        await Post(k2, task + "/deliver", new { code = Wrong(p.Code) }, BadRequest);
        await Post(k2, task + "/deliver", new { p.Code }, Conflict);
    }

    [Fact]
    public async Task AuditWriteFailure_RollsBackSuspensionAndInvitation()
    {
        using var admin = await Admin();
        var p = await EnRoute();
        var email = AuthTestData.Email();
        pause.FailAudit = true;
        await Post(admin, "/admin/couriers", new { email }, Conflict);
        await Post(admin, $"/admin/users/{first}/suspend", new { expectedVersion = 1, reason = "Compromised" }, Conflict);
        pause.FailAudit = false;
        Assert.Empty((await Post(admin, "/admin/users/search", new { email }, OK)).EnumerateArray());
        Assert.Empty((await Get(admin, $"/admin/audit?subjectId={first}")).EnumerateArray());
        Assert.DoesNotContain("AssignmentSuspended", (await History(p.Id)).GetRawText());
        await Post(k1, $"/courier/tasks/{p.Id}/deliver", new { p.Code });
    }

    [Fact]
    public async Task SuspendDuringPickup_OrdersCommandsAndDeniesSubsequentAssignment()
    {
        using var admin = await Admin();
        var p = await Create();
        await Assign(p.Id, first);
        pause.Target = p.Id;
        var pickup = Post(k1, $"/courier/tasks/{p.Id}/pickup", new { });
        await pause.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var suspend = Post(admin, $"/admin/users/{first}/suspend",
            new { expectedVersion = 1, reason = "EmploymentEnded" }, OK);
        pause.Continue.TrySetResult();
        await pickup;
        Assert.Equal(0, (await suspend).GetProperty("needsReassignment").GetInt32());
        await Post(dispatcher, $"/dispatch/shipments/{p.Id}/assign", new { courierId = first }, Conflict);
        await Assign(p.Id, second);
        await Post(k2, $"/courier/tasks/{p.Id}/deliver", new { p.Code });
    }
    [Fact]
    public async Task BanBeforeWrite_RechecksAlreadyValidatedRequestAndPreservesQueueAfterRestart()
    {
        using var admin = await Admin();
        var p = await Create();
        await Assign(p.Id, first);
        beforeWrite.Target = first;
        var pickup = Post(k1, $"/courier/tasks/{p.Id}/pickup", new { }, Unauthorized);
        await beforeWrite.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await Post(admin, $"/admin/users/{first}/suspend",
                new { expectedVersion = 1, reason = "EmploymentEnded" }, OK);
        }
        finally { beforeWrite.Continue.TrySetResult(); }
        await pickup;
        Assert.DoesNotContain("PickedUp", (await History(p.Id)).GetRawText());
        await using var restarted = new GetFastApiFactory(postgres.ConnectionString, settings:
            new Dictionary<string, string?>
            {
                ["Seed:CourierEmail"] = root.CourierEmail, ["Seed:CourierPassword"] = root.CourierPassword
            });
        using var client = restarted.CreateClient();
        await Post(client, "/auth/login", new { email = root.CourierEmail, password = root.CourierPassword }, Unauthorized);
        await Post(admin, $"/admin/users/{first}/reinstate", new { expectedVersion = 2, reason = "AppealAccepted" });
        using var restored = await Login(root.CourierEmail, root.CourierPassword);
        Assert.Equal(NotFound, (await restored.GetAsync($"/courier/tasks/{p.Id}")).StatusCode);
        await Post(owner, $"/shipments/{p.Id}/cancel", new { });
        var queue = await Get(dispatcher, "/dispatch/shipments?needsReassignment=true");
        Assert.DoesNotContain(p.Id.ToString(), queue.GetRawText());
    }

    [Fact]
    public async Task SenderComplaint_RequiresMatchingCaseAndCannotBeFiledAgainstAdmin()
    {
        using var admin = await Admin();
        var p = await Create();
        var row = (await Get(dispatcher, "/dispatch/shipments")).EnumerateArray()
            .Single(e => e.GetProperty("id").GetGuid() == p.Id);
        var subjectId = row.GetProperty("senderId").GetGuid();
        var path = $"/admin/users/{subjectId}/suspend";
        var complaint = new { subjectId, shipmentId = p.Id, category = "Misconduct", description = "Review" };
        await Post(admin, path, new { expectedVersion = 1, reason = "EmploymentEnded" }, BadRequest);
        await Post(dispatcher, "/dispatch/cases", complaint with { subjectId = await Find(admin, root.AdminEmail) }, NotFound);
        var id = (await Post(admin, "/admin/cases", complaint, Created)).GetProperty("id").GetGuid();
        Assert.Equal(NotFound, (await dispatcher.GetAsync($"/dispatch/cases/{id}")).StatusCode);
        await Post(admin, $"/admin/cases/{id}/take", new { });
        await Post(admin, path, new { expectedVersion = 1, reason = "Investigation", caseId = id }, OK);
        await Post(owner, $"/shipments/{p.Id}/code", new { }, Unauthorized);
        Assert.Equal(OK, (await guest.GetAsync($"/track/{p.Tracking}")).StatusCode);
    }
}
