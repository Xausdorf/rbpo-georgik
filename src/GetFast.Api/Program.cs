using GetFast.Api.Delivery;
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
});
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

app.UseAuthentication();
app.UseAuthorization();
app.MapHealthEndpoint();
app.MapAuthEndpoints();
app.MapRoleEndpointGroups();
app.Run();

public partial class Program;
