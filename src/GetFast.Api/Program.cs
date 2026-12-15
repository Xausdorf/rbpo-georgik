using GetFast.Api.Delivery;
using GetFast.Api.Administration;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;
using Npgsql;
using System.Text.Json.Serialization;
using GetFast.Api.Auth;
using GetFast.Api.Data;
using GetFast.Api.Endpoints;
using GetFast.Api.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<GetFastDbContext>((services, options) =>
    options.UseNpgsql(services.GetRequiredService<IConfiguration>()
        .GetConnectionString("DefaultConnection")));
builder.Services.AddIdentityCore<AppUser>(options => options.User.RequireUniqueEmail = true)
    .AddRoles<IdentityRole<Guid>>()
    .AddEntityFrameworkStores<GetFastDbContext>();
builder.Services.AddEndpointsApiExplorer();
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter<Stage>());
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter<CaseStatus>());
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter<AccountStatus>());
});
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("credentials", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "local",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1) }));
});
builder.Services.AddSingleton<DevelopmentInbox>();
builder.Services.AddScoped<EmployeeService>();
builder.Services.AddScoped<AccountService>();
builder.Services.AddScoped<CaseService>();
builder.Services.AddSingleton<ReceiptCodes>();
builder.Services.AddScoped<DeliveryService>();
builder.Services.AddGetFastSwagger();
builder.Services.AddGetFastAuthentication();
builder.Services.AddGetFastAuthorization();

var app = builder.Build();

if (string.IsNullOrWhiteSpace(app.Configuration.GetConnectionString("DefaultConnection")))
{
    throw new InvalidOperationException(
        "Для ConnectionStrings:DefaultConnection задайте строку подключения в переменной ConnectionStrings__DefaultConnection.");
}

_ = app.Services.GetRequiredService<JwtSettings>();

_ = app.Services.GetRequiredService<ReceiptCodes>();

app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    try { await next(); }
    catch (DbUpdateConcurrencyException) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = StatusCodes.Status409Conflict;
    }
    catch (DbUpdateException ex) when (!context.Response.HasStarted &&
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
    {
        context.Response.StatusCode = StatusCodes.Status409Conflict;
    }
    catch (NpgsqlException ex) when (!context.Response.HasStarted && ex.IsTransient)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
    }
    catch (BadHttpRequestException ex) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = ex.StatusCode;
    }
});

if (app.Environment.IsDevelopment())
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<GetFastDbContext>().Database.MigrateAsync();
    await DevelopmentSeeder.SeedAsync(scope.ServiceProvider, app.Configuration);
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.MapHealthEndpoint();
app.MapAuthEndpoints();
app.MapRoleEndpointGroups();
app.MapAdministration();
app.Run();

public partial class Program;
