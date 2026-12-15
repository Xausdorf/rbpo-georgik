using System.Security.Claims;
using GetFast.Api.Administration;
using GetFast.Api.Auth;
using GetFast.Api.Identity;

namespace GetFast.Api.Endpoints;

public static class AdminEndpoints
{
    public static void MapAdministration(this IEndpointRouteBuilder endpoints)
    {
        var admin = endpoints.MapGroup("/admin").RequireAuthorization(RoleNames.Admin)
            .AddEndpointFilter(AccountAccess.GuardWrites).WithTags("Администратор");
        admin.MapPost("/couriers", (ClaimsPrincipal actor, InviteEmployee input, EmployeeService service) =>
            service.Invite(actor.UserId(), input, RoleNames.Courier))
            .WithSummary("Пригласить курьера");
        admin.MapPost("/dispatchers", (ClaimsPrincipal actor, InviteEmployee input, EmployeeService service) =>
            service.Invite(actor.UserId(), input, RoleNames.Dispatcher))
            .WithSummary("Пригласить диспетчера");
        admin.MapPost("/users/{id:guid}/resend-invitation", (ClaimsPrincipal actor, Guid id, EmployeeService service) =>
            service.Resend(actor.UserId(), id))
            .WithSummary("Заменить приглашение. Старая ссылка перестанет действовать");
        admin.MapGet("/users", (AccountService service, string? role, AccountStatus? status, int offset = 0) =>
            service.List(role, status, null, offset))
            .WithSummary("Найти пользователей по роли и статусу");
        admin.MapPost("/users/search", async (FindAccount input, AccountService service) =>
            AuthEndpoints.ValidEmail(input.Email)
                ? await service.List(null, null, input.Email, 0) : Results.BadRequest())
            .WithSummary("Найти аккаунт по точному адресу почты");
        admin.MapGet("/users/{id:guid}", (Guid id, AccountService service) => service.Details(id))
            .WithSummary("Проверить состояние и версию доступа аккаунта");
        admin.MapPost("/users/{id:guid}/revoke-sessions", (Guid id, ClaimsPrincipal actor, RevokeSessions input, AccountService service) =>
            service.Revoke(actor.UserId(), id, input))
            .WithSummary("Завершить все сеансы пользователя без блокировки аккаунта");
        admin.MapPost("/users/{id:guid}/suspend", (Guid id, ClaimsPrincipal actor, AccountDecision input, AccountService service) =>
            service.ChangeAccess(actor.UserId(), id, input, suspend: true))
            .WithSummary("Закрыть доступ, отозвать сеансы и передать задания в очередь замены");
        admin.MapPost("/users/{id:guid}/reinstate", (Guid id, ClaimsPrincipal actor, AccountDecision input, AccountService service) =>
            service.ChangeAccess(actor.UserId(), id, input, suspend: false))
            .WithSummary("Разрешить новый вход без восстановления старых сеансов");
        admin.MapGet("/audit", (AccountService service, Guid? subjectId, Guid? caseId, Guid? actorId,
            DateTimeOffset? from, DateTimeOffset? until, int offset = 0) =>
            service.Audit(subjectId, caseId, actorId, from, until, offset))
            .WithSummary("Просмотреть действия по делу, пользователю или сотруднику за период");

        var cases = admin.MapGroup("/cases");
        cases.MapPost("", (ClaimsPrincipal actor, OpenCase input, CaseService service) =>
            service.Open(actor.UserId(), input, dispatcher: false)).WithSummary("Открыть дело");
        cases.MapGet("", (CaseService service, CaseStatus? status, Guid? subjectId, int offset = 0) =>
            service.List(status, subjectId, offset)).WithSummary("Просмотреть очередь обращений");
        cases.MapGet("/{id:guid}", (Guid id, ClaimsPrincipal actor, CaseService service) =>
            service.Details(actor.UserId(), id, events: false)).WithSummary("Прочитать назначенное дело");
        cases.MapGet("/{id:guid}/events", (Guid id, ClaimsPrincipal actor, CaseService service) =>
            service.Details(actor.UserId(), id, events: true)).WithSummary("Восстановить историю доставки по делу");
        cases.MapPost("/{id:guid}/take", (Guid id, ClaimsPrincipal actor, CaseService service) =>
            service.Take(actor.UserId(), id)).WithSummary("Взять обращение в работу");
        cases.MapPost("/{id:guid}/escalate", (Guid id, ClaimsPrincipal actor, EscalateCase input, CaseService service) =>
            service.Escalate(actor.UserId(), id, input)).WithSummary("Назначить ответственного и срок дополнительной проверки");
        cases.MapPost("/{id:guid}/resolve", (Guid id, ClaimsPrincipal actor, CaseDecision input, CaseService service) =>
            service.Resolve(actor.UserId(), id, input)).WithSummary("Закрыть дело с обоснованием решения");

        var complaints = endpoints.MapGroup("/dispatch/cases").RequireAuthorization(RoleNames.Dispatcher)
            .AddEndpointFilter(AccountAccess.GuardWrites).WithTags("Обращения диспетчера");
        complaints.MapPost("", (ClaimsPrincipal actor, OpenCase input, CaseService service) =>
            service.Open(actor.UserId(), input, dispatcher: true)).WithSummary("Передать жалобу по посылке");
        complaints.MapGet("/{id:guid}", (Guid id, ClaimsPrincipal actor, CaseService service) =>
            service.DispatchStatus(actor.UserId(), id)).WithSummary("Узнать статус своего обращения");
    }
}
