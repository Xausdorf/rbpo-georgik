using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;

namespace GetFast.Api.Delivery;

public enum Stage { Created, AwaitingPickup, PickedUp, InTransit, Failed, Returning, Returned, Delivered, Cancelled }

public sealed class Shipment
{
    public Guid Id { get; set; } = Guid.NewGuid();
    [Timestamp] public uint Version { get; set; }
    public Guid SenderId { get; init; }
    public Guid? CourierId { get; set; }
    public bool NeedsReassignment { get; set; }
    public string Tracking { get; init; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    public required string Pickup { get; init; }
    public required string Address { get; init; }
    public required string Recipient { get; init; }
    public required string Phone { get; init; }
    public required string Dimensions { get; init; }
    public decimal DeclaredValue { get; init; }
    public decimal Weight { get; init; }
    public int Zone { get; init; }
    public decimal Cost { get; init; }
    public Stage Status { get; set; }
    public DateOnly Expected { get; set; } = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
    public byte[]? CodeMac { get; set; }
    public int WrongCodes { get; set; }
    public int Attempts { get; set; }
    public int Reschedules { get; set; }
    public int WrongPhones { get; set; }
    public Snapshot State() => new(Status, CourierId, Expected);
}

public record Snapshot(Stage Status, Guid? CourierId, DateOnly Expected);

public sealed class ShipmentEvent
{
    public long Id { get; set; }
    public Guid ShipmentId { get; init; }
    public Guid? ActorId { get; init; }
    public required string Role { get; init; }
    public DateTime At { get; init; } = DateTime.UtcNow;
    public required string Action { get; init; }
    public string? Reason { get; init; }
    public Stage? OldStatus { get; init; }
    public Stage NewStatus { get; init; }
    public Guid? OldCourier { get; init; }
    public Guid? NewCourier { get; init; }
    public DateOnly? OldDate { get; init; }
    public DateOnly NewDate { get; init; }
}

public sealed class Tariff
{
    public int Id { get; init; }
    public decimal BaseCost { get; init; }
    public decimal PerKg { get; init; }
}

public record Quote(decimal Weight, int Zone);
public record CreateShipment(string Pickup, string Recipient, string Address, string Phone,
    decimal Weight, int Zone, string Dimensions, decimal DeclaredValue);
public record Assignment(Guid CourierId, DateOnly? Expected = null);
public record Reassignment(Guid CourierId, uint ExpectedVersion, bool HandoverConfirmed);
public record ReturnOrder(Guid CourierId, string Reason);
public record Confirmation(string Code);
public record Failure(string Reason);
public record Reschedule(string LastFour, DateOnly Expected);
