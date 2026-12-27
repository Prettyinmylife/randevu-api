namespace RandevuApi.Domain;

/// <summary>Someone who takes appointments: a hairdresser, a dietitian, a repair desk.</summary>
public class Provider
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required string Name { get; set; }
    public List<Service> Services { get; } = [];
    public List<WorkingHours> Hours { get; } = [];
}

public class Service
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid ProviderId { get; init; }
    public required string Name { get; set; }
    public int DurationMinutes { get; set; }
}

/// <summary>A weekly opening, in local time. A day with a lunch break has two of them.</summary>
public class WorkingHours
{
    public int Id { get; init; }
    public Guid ProviderId { get; init; }
    public DayOfWeek Day { get; init; }
    public TimeOnly Start { get; init; }
    public TimeOnly End { get; init; }
}

public class TimeOff
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid ProviderId { get; init; }
    public DateTimeOffset StartsAt { get; init; }
    public DateTimeOffset EndsAt { get; init; }
}

public class Appointment
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid ProviderId { get; init; }
    public Guid ServiceId { get; init; }
    public Service? Service { get; init; }
    public DateTimeOffset StartsAt { get; init; }
    public DateTimeOffset EndsAt { get; init; }
    public required string CustomerName { get; init; }
    public required string CustomerPhone { get; init; }
    public AppointmentStatus Status { get; set; }
    public string? IdempotencyKey { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

public enum AppointmentStatus
{
    Booked,
    Cancelled,
}
