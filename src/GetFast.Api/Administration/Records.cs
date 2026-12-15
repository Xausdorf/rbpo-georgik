using System.ComponentModel.DataAnnotations;

namespace GetFast.Api.Administration;

// У одного сотрудника может быть только одно действующее приглашение.
public sealed class EmployeeInvitation
{
    [Key] public Guid UserId { get; init; }
    public required string TokenHash { get; set; }
    public DateTime ExpiresUtc { get; set; }
}

public enum CaseStatus { Open, InReview, Escalated, Resolved }

public sealed class ModerationCase
{
    public Guid Id { get; init; } = Guid.NewGuid();
    [Timestamp] public uint Version { get; set; }
    public Guid ReporterId { get; init; }
    public Guid SubjectId { get; init; }
    public Guid? ShipmentId { get; init; }
    public Guid? PreviousCaseId { get; init; }
    public string? EscalationNote { get; set; }
    public DateTime? ReviewByUtc { get; set; }
    public required string Category { get; init; }
    public required string Description { get; init; }
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
    public CaseStatus Status { get; set; }
    public Guid? ReviewerId { get; set; }
    public string? Decision { get; set; }
    public string? Conclusion { get; set; }
    public DateTime? ResolvedUtc { get; set; }
}

public sealed class AdminAuditEvent
{
    public long Id { get; init; }
    public DateTime AtUtc { get; init; } = DateTime.UtcNow;
    public Guid ActorId { get; init; }
    public Guid SubjectId { get; init; }
    public Guid? CaseId { get; init; }
    public Guid? OperationId { get; init; }
    public required string Action { get; init; }
    public string? Reason { get; init; }
    public long? AccessVersion { get; init; }
    public int AffectedShipments { get; init; }
}
