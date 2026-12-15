using System.Data.Common;
using System.Numerics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using GetFast.Api.Data;
using GetFast.Api.Delivery;
using GetFast.Api.Identity;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static System.Net.HttpStatusCode;

namespace GetFast.Api.Tests;

public sealed partial class DeliveryTests(PostgreSqlFixture postgres) : IClassFixture<PostgreSqlFixture>, IAsyncLifetime
{
    private readonly GetFastApiFactory root = new(postgres.ConnectionString);
    private WebApplicationFactory<Program> server = null!;
    private HttpClient owner = null!, other = null!, dispatcher = null!, k1 = null!, k2 = null!, guest = null!;
    private Guid first, second;
    private readonly PickupPause pause = new();
    private readonly BeforeWritePause beforeWrite = new();

    // JWT уже проверен. Приостанавливаем команду до блокировки строки пользователя.
    private sealed class BeforeWritePause : DbCommandInterceptor
    {
        public Guid Target { get; set; }
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (Target != Guid.Empty && command.CommandText.Contains("FOR SHARE") &&
                command.Parameters.Cast<DbParameter>().Any(p => p.Value is Guid id && id == Target))
            {
                Waiting.TrySetResult();
                await Continue.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            }
            return result;
        }
    }

    // K1 уже прочитал назначение. Дадим диспетчеру сменить курьера до записи.
    private sealed class PickupPause : SaveChangesInterceptor
    {
        public bool FailAudit { get; set; }
        public Guid Target { get; set; }
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (FailAudit && eventData.Context!.ChangeTracker.Entries<Administration.AdminAuditEvent>().Any())
                throw new DbUpdateConcurrencyException("Тест отказа записи аудита");
            if (Target != Guid.Empty && eventData.Context!.ChangeTracker.Entries<Shipment>()
                .Any(e => e.Entity.Id == Target && e.Entity.Status == Stage.PickedUp))
            {
                Waiting.TrySetResult();
                await Continue.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            }
            return result;
        }
    }

    public async Task InitializeAsync()
    {
        server = root.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.ConfigureDbContext<GetFastDbContext>(options => options.AddInterceptors(pause, beforeWrite))));
        guest = server.CreateClient();
        await using var scope = server.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var email = AuthTestData.Email();
        var password = AuthTestData.Password();
        var employee = new AppUser { Id = Guid.NewGuid(), Email = email, UserName = email };
        Assert.True((await users.CreateAsync(employee, password)).Succeeded);
        Assert.True((await users.AddToRoleAsync(employee, RoleNames.Courier)).Succeeded);
        first = (await users.FindByEmailAsync(root.CourierEmail))!.Id;
        second = employee.Id;
        k1 = await Login(root.CourierEmail, root.CourierPassword);
        k2 = await Login(email, password);
        dispatcher = await Login(root.DispatcherEmail, root.DispatcherPassword);
        owner = await Login(AuthTestData.Email(), AuthTestData.Password(), true);
        other = await Login(AuthTestData.Email(), AuthTestData.Password(), true);
    }

    public async Task DisposeAsync()
    {
        if (server != null) await server.DisposeAsync();
        await root.DisposeAsync();
    }

    private async Task<HttpClient> Login(string email, string password, bool register = false)
    {
        var c = server.CreateClient();
        if (register) await Post(c, "/auth/register", new { email, password }, Created);
        var body = await Post(c, "/auth/login", new { email, password }, OK);
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.GetProperty("accessToken").GetString());
        return c;
    }

    private static async Task<JsonElement> Post(HttpClient c, string url, object data, HttpStatusCode expected = NoContent)
    {
        using var r = await c.PostAsJsonAsync(url, data);
        Assert.Equal(expected, r.StatusCode);
        return expected is OK or Created ? await r.Content.ReadFromJsonAsync<JsonElement>() : default;
    }

    private static async Task<JsonElement> Get(HttpClient c, string url) => await c.GetFromJsonAsync<JsonElement>(url);

    private static Dictionary<string, object> Form() => new()
    {
        ["pickup"] = "test-a", ["recipient"] = "test-b", ["address"] = "test-c", ["phone"] = "00000001234",
        ["weight"] = 2, ["zone"] = 1, ["dimensions"] = "1x2x3", ["declaredValue"] = 500
    };

    private record Parcel(Guid Id, string Tracking, string Code, decimal Cost);
    private async Task<Parcel> Create(HttpClient? c = null) =>
        (await Post(c ?? owner, "/shipments", Form(), Created)).Deserialize<Parcel>(JsonSerializerOptions.Web)!;
    private Task Assign(Guid id, Guid courierId) => Post(dispatcher, $"/dispatch/shipments/{id}/assign", new { courierId });
    private Task<JsonElement> History(Guid id) => Get(dispatcher, $"/dispatch/shipments/{id}/events");
    private static string Wrong(string code) => code == "123456" ? "654321" : "123456";

    private async Task<Parcel> EnRoute()
    {
        var p = await Create();
        await Assign(p.Id, first);
        await Post(k1, $"/courier/tasks/{p.Id}/pickup", new { });
        await Assign(p.Id, first);
        return p;
    }

    [Fact]
    public async Task RealGuid_DistinguishesFallbackFromRoleAndOwnership()
    {
        var p = await Create();
        var url = $"/shipments/{p.Id}";
        foreach (var address in new[] { "/shipments/{id:guid}", "/missing", url })
            Assert.Equal(Unauthorized, (await guest.GetAsync(address)).StatusCode);
        Assert.Equal(NotFound, (await owner.GetAsync("/shipments/{id:guid}")).StatusCode);
        Assert.Equal(OK, (await owner.GetAsync(url)).StatusCode);
        Assert.Equal(Forbidden, (await k1.GetAsync(url)).StatusCode);
        foreach (var id in new[] { p.Id, Guid.NewGuid() })
        {
            var path = $"/shipments/{id}";
            foreach (var read in new[] { path, path + "/events" })
            {
                using var result = await other.GetAsync(read);
                Assert.Equal(NotFound, result.StatusCode);
                Assert.Empty(await result.Content.ReadAsByteArrayAsync());
            }
            await Post(other, path + "/code", new { }, NotFound);
            await Post(other, path + "/cancel", new { }, NotFound);
        }
        Assert.Equal(1, (await History(p.Id)).GetArrayLength());
        var own = await Create(other);
        Assert.Equal(own.Id, (await Get(other, "/shipments/my")).EnumerateArray().Single().GetProperty("id").GetGuid());
        await Post(other, $"/shipments/{own.Id}/cancel", new { });
        await Post(other, $"/shipments/{own.Id}/code", new { }, Conflict);
        await Assign(p.Id, first);
        await Post(k1, $"/courier/tasks/{p.Id}/pickup", new { });
        await Assign(p.Id, first);
        await Post(k1, $"/courier/tasks/{p.Id}/deliver", new { p.Code });
    }

    [Fact]
    public async Task ServerTariff_StrictInputAndImmutableCost()
    {
        var initial = (await Get(dispatcher, "/dispatch/shipments")).GetArrayLength();
        foreach (var (key, value) in new (string, object)[] { ("senderId", Guid.NewGuid()), ("cost", 1),
                 ("tariff", 0), ("zone", -1), ("weight", -1), ("weight", 0), ("weight", 30.01) })
        {
            var form = Form();
            form[key] = value;
            await Post(owner, "/shipments", form, BadRequest);
        }
        Assert.Equal(initial, (await Get(dispatcher, "/dispatch/shipments")).GetArrayLength());
        var quote = await Post(owner, "/shipments/quote", new { weight = 2, zone = 1 }, OK);
        Assert.Equal(140m, quote.GetProperty("cost").GetDecimal());
        var p = await Create();
        Assert.Equal(140m, p.Cost);
        var max = Form();
        max["weight"] = 30;
        Assert.Equal(700m, (await Post(owner, "/shipments", max, Created)).GetProperty("cost").GetDecimal());
        foreach (var c in new[] { owner, dispatcher, k1 })
            Assert.False((await c.PutAsJsonAsync($"/shipments/{p.Id}", new { cost = 1 })).IsSuccessStatusCode);
        Assert.Equal(140m, (await Get(owner, $"/shipments/{p.Id}")).GetProperty("cost").GetDecimal());
    }

    private static async Task AssertTaskHidden(HttpClient courier, string path)
    {
        using var response = await courier.GetAsync(path);
        Assert.Equal(NotFound, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task DispatchAndCourier_OnlyActiveAssignmentAllowsWork()
    {
        var p = await Create();
        var url = $"/courier/tasks/{p.Id}";
        var d = $"/dispatch/shipments/{p.Id}";
        foreach (var c in new[] { owner, k1 })
        {
            await Post(c, d + "/assign", new { courierId = first }, Forbidden);
            await Post(c, d + "/return", new { courierId = first, reason = "Refused" }, Forbidden);
        }
        await Post(dispatcher, d + "/assign", new { courierId = Guid.NewGuid() }, BadRequest);
        Assert.Equal(1, (await History(p.Id)).GetArrayLength());
        await Assign(p.Id, first);
        await AssertTaskHidden(k2, url);
        await AssertTaskHidden(k2, $"/courier/tasks/{Guid.NewGuid()}");
        await Post(k2, url + "/pickup", new { }, NotFound);
        await Post(k1, url + "/deliver", new { p.Code }, Conflict);
        Assert.Equal(2, (await History(p.Id)).GetArrayLength());
        await Post(k1, url + "/pickup", new { });
        await AssertTaskHidden(k1, url);
        await Post(owner, $"/shipments/{p.Id}/cancel", new { }, Conflict);
        Assert.False((await owner.PutAsJsonAsync($"/shipments/{p.Id}", new { address = "changed" })).IsSuccessStatusCode);
        await Assign(p.Id, first);
        var task = await Get(k1, url);
        Assert.Equal("test-c", task.GetProperty("address").GetString());
        Assert.Equal("00000001234", task.GetProperty("phone").GetString());
        await Post(k2, url + "/deliver", new { p.Code }, NotFound);
        await Post(k2, url + "/failed", new { reason = "Absent" }, NotFound);
        await Post(dispatcher, d + "/return", new { courierId = first, reason = "Refused" }, Conflict);
        Assert.Equal(4, (await History(p.Id)).GetArrayLength());
        await Post(k1, url + "/failed", new { reason = "Refused" });
        await Post(dispatcher, d + "/return", new { courierId = second, reason = "Refused" });
        await Post(owner, $"/shipments/{p.Id}/code", new { }, Conflict);
        await Post(k1, url + "/return", new { }, NotFound);
        await Post(k2, url + "/return", new { });
        await Post(owner, $"/shipments/{p.Id}/code", new { }, Conflict);
        await AssertTaskHidden(k2, url);
        Assert.Equal("Returned", (await Get(owner, $"/shipments/{p.Id}")).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Reassignment_WhileOldCourierIsSaving_RollsBackStaleEvent()
    {
        var p = await Create();
        await Assign(p.Id, first);
        var url = $"/courier/tasks/{p.Id}";
        pause.Target = p.Id;
        var pending = k1.PostAsJsonAsync(url + "/pickup", new { });
        try
        {
            await pause.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(12));
            await Assign(p.Id, second);
        }
        finally { pause.Continue.TrySetResult(); }
        Assert.Equal(Conflict, (await pending).StatusCode);
        await AssertTaskHidden(k1, url);
        Assert.Empty((await Get(k1, "/courier/tasks")).EnumerateArray());
        var events = await History(p.Id);
        Assert.Equal(3, events.GetArrayLength());
        Assert.Equal(second, events[2].GetProperty("newCourier").GetGuid());
        Assert.Equal("AwaitingPickup", events[2].GetProperty("newStatus").GetString());
        Assert.Equal(OK, (await k2.GetAsync(url)).StatusCode);
        await Post(k2, url + "/pickup", new { });
        Assert.Equal(4, (await History(p.Id)).GetArrayLength());
    }

    [Fact]
    public async Task ReissueRevokesPreviousCode_DeliveryConsumesMac_AuditIsAppendOnly()
    {
        var p = await EnRoute();
        var url = $"/courier/tasks/{p.Id}/deliver";
        var reissue = $"/shipments/{p.Id}/code";
        var code = (await Post(owner, reissue, new { }, OK)).GetProperty("code").GetString()!;
        Assert.NotEqual(code, p.Code);
        await Post(k1, url, new { p.Code }, BadRequest);
        for (var i = 0; i < 3; i++)
            await Post(k1, url, new { code = Wrong(code) }, BadRequest);
        await using var scope = server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GetFastDbContext>();
        var row = await db.Shipments.AsNoTracking().SingleAsync(s => s.Id == p.Id);
        Assert.Equal(4, row.WrongCodes);
        Assert.Equal(32, row.CodeMac!.Length);
        Assert.True(server.Services.GetRequiredService<ReceiptCodes>().Matches(row, code));
        Assert.False(server.Services.GetRequiredService<ReceiptCodes>().Matches(row, p.Code));
        await Post(k1, url, new { code });
        await Post(k1, url, new { code }, NotFound);
        await Post(owner, reissue, new { }, Conflict);
        Assert.Null((await db.Shipments.AsNoTracking().SingleAsync(s => s.Id == p.Id)).CodeMac);
        var events = await History(p.Id);
        var last = events[events.GetArrayLength() - 1];
        Assert.Equal("Delivered", last.GetProperty("action").GetString());
        Assert.Equal(first, last.GetProperty("actorId").GetGuid());
        Assert.Equal("Courier", last.GetProperty("role").GetString());
        Assert.Equal("InTransit", last.GetProperty("oldStatus").GetString());
        Assert.Equal("Dispatcher", events[1].GetProperty("role").GetString());
        Assert.True(events[1].GetProperty("at").GetDateTime() <= last.GetProperty("at").GetDateTime());
        foreach (var c in new[] { dispatcher, k1, owner })
        {
            var path = $"/dispatch/shipments/{p.Id}/events/{last.GetProperty("id").GetInt64()}";
            Assert.False((await c.DeleteAsync(path)).IsSuccessStatusCode);
            Assert.False((await c.PutAsJsonAsync(path, new { action = "other" })).IsSuccessStatusCode);
        }
        Assert.Equal(events.GetRawText(), (await History(p.Id)).GetRawText());
    }

    [Fact]
    public async Task QuotaSurvivesReissueAndReassignment()
    {
        var p = await EnRoute();
        var url = $"/courier/tasks/{p.Id}/deliver";
        var reissue = $"/shipments/{p.Id}/code";
        for (var i = 0; i < 4; i++)
            await Post(k1, url, new { code = Wrong(p.Code) }, BadRequest);
        var code = (await Post(owner, reissue, new { }, OK)).GetProperty("code").GetString()!;
        await Assign(p.Id, second);
        await Post(k1, url, new { code }, NotFound);
        await Post(k2, url, new { code = Wrong(code) }, BadRequest);
        await Post(k2, url, new { code }, Conflict);
        await Post(owner, reissue, new { }, Conflict);
        var events = await History(p.Id);
        Assert.Equal("Blocked", events[events.GetArrayLength() - 1].GetProperty("action").GetString());
    }

    [Fact]
    public async Task TenConcurrentWrongCodes_ExactlyFiveRecorded()
    {
        var p = await EnRoute();
        var url = $"/courier/tasks/{p.Id}/deliver";
        var responses = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => k1.PostAsJsonAsync(url, new { code = Wrong(p.Code) })));
        Assert.Equal(5, responses.Count(r => r.StatusCode == BadRequest));
        Assert.Equal(5, responses.Count(r => r.StatusCode == Conflict));
        await Post(k1, url, new { p.Code }, Conflict);
        var events = (await History(p.Id)).EnumerateArray().Select(e => e.GetProperty("action").GetString()).ToArray();
        Assert.Equal(4, events.Count(action => action == "WrongCode"));
        Assert.Single(events, action => action == "Blocked");
        await using var scope = server.Services.CreateAsyncScope();
        var row = await scope.ServiceProvider.GetRequiredService<GetFastDbContext>().Shipments.FindAsync(p.Id);
        Assert.Equal(5, row!.WrongCodes);
        Assert.Equal(Stage.InTransit, row.Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConflictingTransitions_OnlyOneEvent(bool pickup)
    {
        var p = pickup ? await Create() : await EnRoute();
        if (pickup) await Assign(p.Id, first);
        var url = $"/courier/tasks/{p.Id}";
        var before = (await History(p.Id)).GetArrayLength();
        var results = pickup
            ? await Task.WhenAll(k1.PostAsJsonAsync(url + "/pickup", new { }),
                owner.PostAsJsonAsync($"/shipments/{p.Id}/cancel", new { }))
            : await Task.WhenAll(k1.PostAsJsonAsync(url + "/deliver", new { p.Code }),
                k1.PostAsJsonAsync(url + "/failed", new { reason = "Absent" }));
        Assert.Single(results, r => r.StatusCode == NoContent);
        Assert.Single(results, r => r.StatusCode is Conflict or NotFound);
        var after = await History(p.Id);
        Assert.Equal(before + 1, after.GetArrayLength());
        var expected = pickup ? (results[0].IsSuccessStatusCode ? "PickedUp" : "Cancelled")
            : (results[0].IsSuccessStatusCode ? "Delivered" : "Failed");
        Assert.Equal(expected, after[before].GetProperty("newStatus").GetString());
        Assert.Equal(expected, (await Get(owner, $"/shipments/{p.Id}")).GetProperty("status").GetString());
        await AssertTaskHidden(k1, url);
    }

    [Fact]
    public async Task PublicView_OnlyThreeFields_BoundedReschedulingAndDispatcherRecovery()
    {
        var sample = new List<BigInteger>();
        for (var i = 0; i < 8; i++)
        {
            var number = (await Create()).Tracking;
            Assert.Matches("^[A-F0-9]{32}$", number);
            sample.Add(new BigInteger(Convert.FromHexString(number), isUnsigned: true, isBigEndian: true));
        }
        Assert.Equal(8, sample.Distinct().Count());
        var steps = sample.Zip(sample.Skip(1), (left, right) => right - left).ToArray();
        Assert.DoesNotContain(steps, step => BigInteger.Abs(step).IsOne);
        Assert.True(steps.Distinct().Skip(1).Any(), "У всех трек-номеров один и тот же шаг.");
        var p = await EnRoute();
        var path = $"/track/{p.Tracking}";
        var body = await Get(guest, path);
        Assert.Equal(new[] { "attempts", "expected", "status" }, body.EnumerateObject().Select(v => v.Name).Order().ToArray());
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(3);
        var move = path + "/reschedule";
        await Post(guest, move, new { lastFour = "1234", expected = day }, Conflict);
        await Post(k1, $"/courier/tasks/{p.Id}/failed", new { reason = "Absent" });
        await Post(guest, move, new { lastFour = "1234", expected = day });
        await Post(guest, move, new { lastFour = "1234", expected = day.AddDays(1) });
        await Post(guest, move, new { lastFour = "1234", expected = day.AddDays(2) }, Conflict);
        Assert.Equal(day.AddDays(1), (await Get(guest, path)).GetProperty("expected").Deserialize<DateOnly>());
        await Assign(p.Id, second);
        await Post(k2, $"/courier/tasks/{p.Id}/deliver", new { p.Code });

        var q = await EnRoute();
        await Post(k1, $"/courier/tasks/{q.Id}/failed", new { reason = "Absent" });
        var track = $"/track/{q.Tracking}";
        var prior = await Get(guest, track);
        for (var i = 0; i < 3; i++)
            await Post(guest, track + "/reschedule", new { lastFour = "9999", expected = day }, BadRequest);
        await Post(guest, track + "/reschedule", new { lastFour = "1234", expected = day }, Conflict);
        Assert.Equal(prior.GetRawText(), (await Get(guest, track)).GetRawText());
        await Post(dispatcher, $"/dispatch/shipments/{q.Id}/assign", new { courierId = first, expected = day });
        Assert.Equal(day, (await Get(guest, track)).GetProperty("expected").Deserialize<DateOnly>());
    }

    [Fact]
    public async Task CancellationRevokesAssignmentAndCode_EvenIfCourierHadReadTheTask()
    {
        var p = await Create();
        await Assign(p.Id, first);
        var task = $"/courier/tasks/{p.Id}";
        Assert.Equal(OK, (await k1.GetAsync(task)).StatusCode);
        await Post(owner, $"/shipments/{p.Id}/cancel", new { });
        await AssertTaskHidden(k1, task);
        await Post(k1, task + "/pickup", new { }, NotFound);
        await Post(owner, $"/shipments/{p.Id}/code", new { }, Conflict);
        var log = await History(p.Id);
        Assert.Equal(3, log.GetArrayLength());
        Assert.Equal("Cancelled", log[2].GetProperty("newStatus").GetString());
        Assert.Equal(JsonValueKind.Null, log[2].GetProperty("newCourier").ValueKind);
    }

    [Fact]
    public async Task ReissueInEachOpenStage_LastCodeWorksOnRetry()
    {
        var p = await Create();
        var path = $"/shipments/{p.Id}/code";
        var task = $"/courier/tasks/{p.Id}";
        async Task<string> Next(string old)
        {
            var next = (await Post(owner, path, new { }, OK)).GetProperty("code").GetString()!;
            Assert.Matches("^[0-9]{6}$", next);
            Assert.NotEqual(old, next);
            return next;
        }
        var code = await Next(p.Code);
        await Assign(p.Id, first);
        code = await Next(code);
        await Post(k1, task + "/pickup", new { });
        code = await Next(code);
        await Assign(p.Id, first);
        code = await Next(code);
        await Post(k1, task + "/failed", new { reason = "Absent" });
        var latest = await Next(code);
        await Assign(p.Id, second);
        await Post(k2, task + "/deliver", new { code }, BadRequest);
        await Post(k2, task + "/deliver", new { code = latest });
        Assert.Equal(2, (await Get(guest, $"/track/{p.Tracking}")).GetProperty("attempts").GetInt32());
    }
}
