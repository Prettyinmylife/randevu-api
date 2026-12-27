using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using RandevuApi.Booking;
using RandevuApi.Data;
using RandevuApi.Domain;

namespace RandevuApi.Endpoints;

public record CreateProvider([property: Required, StringLength(100, MinimumLength = 2)] string Name);

public record CreateService(
    [property: Required, StringLength(100, MinimumLength = 2)] string Name,
    [property: Range(5, 480)] int DurationMinutes);

public record Opening(DayOfWeek Day, TimeOnly Start, TimeOnly End);

public record CreateTimeOff(DateTimeOffset StartsAt, DateTimeOffset EndsAt);

public record Created(Guid Id);

public record AppointmentRow(
    Guid Id, DateTimeOffset StartsAt, DateTimeOffset EndsAt, string Service, string CustomerName, string CustomerPhone);

/// <summary>What the business does, with its API key.</summary>
public static class ManagementEndpoints
{
    public static void MapManagement(this IEndpointRouteBuilder app, string apiKey)
    {
        var group = app.MapGroup("/management").AddEndpointFilter(async (context, next) =>
            HasKey(context.HttpContext.Request, apiKey)
                ? await next(context)
                : TypedResults.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "X-Api-Key eksik ya da yanlış."));

        group.MapPost("/providers", AddProvider);
        group.MapPost("/providers/{providerId:guid}/services", AddService);
        group.MapPut("/providers/{providerId:guid}/hours", SetHours);
        group.MapPost("/providers/{providerId:guid}/time-off", AddTimeOff);
        group.MapGet("/providers/{providerId:guid}/appointments", ListAppointments);
    }

    private static bool HasKey(HttpRequest request, string apiKey) =>
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(request.Headers["X-Api-Key"].ToString())),
            SHA256.HashData(Encoding.UTF8.GetBytes(apiKey)));

    private static async Task<Created<Created>> AddProvider(CreateProvider body, AppDbContext db, CancellationToken cancellation)
    {
        var provider = new Provider { Name = body.Name.Trim() };
        db.Providers.Add(provider);
        await db.SaveChangesAsync(cancellation);
        return TypedResults.Created($"/management/providers/{provider.Id}", new Created(provider.Id));
    }

    private static async Task<Results<Created<Created>, ProblemHttpResult>> AddService(
        Guid providerId, CreateService body, AppDbContext db, CancellationToken cancellation)
    {
        if (!await db.Providers.AnyAsync(p => p.Id == providerId, cancellation))
        {
            return UnknownProvider();
        }
        var service = new Service { ProviderId = providerId, Name = body.Name.Trim(), DurationMinutes = body.DurationMinutes };
        db.Services.Add(service);
        await db.SaveChangesAsync(cancellation);
        return TypedResults.Created($"/management/providers/{providerId}/services/{service.Id}", new Created(service.Id));
    }

    /// <summary>Replaces the whole week. Appointments already booked stay as they are.</summary>
    private static async Task<Results<NoContent, ProblemHttpResult>> SetHours(
        Guid providerId, List<Opening> body, AppDbContext db, CancellationToken cancellation)
    {
        var overlapping = body.Any(a => body.Any(b => a != b && a.Day == b.Day && a.Start < b.End && b.Start < a.End));
        if (overlapping || body.Any(o => o.Start >= o.End) || body.Distinct().Count() != body.Count)
        {
            return Invalid("Çalışma saatleri çakışmamalı ve başlangıç bitişten önce olmalı.");
        }
        await using var transaction = await db.Database.BeginTransactionAsync(cancellation);
        if (!await db.LockProviderAsync(providerId, cancellation))
        {
            return UnknownProvider();
        }
        var hours = db.Set<WorkingHours>();
        await hours.Where(h => h.ProviderId == providerId).ExecuteDeleteAsync(cancellation);
        hours.AddRange(body.Select(o => new WorkingHours { ProviderId = providerId, Day = o.Day, Start = o.Start, End = o.End }));
        await db.SaveChangesAsync(cancellation);
        await transaction.CommitAsync(cancellation);
        return TypedResults.NoContent();
    }

    private static async Task<Results<Created<Created>, ProblemHttpResult>> AddTimeOff(
        Guid providerId, CreateTimeOff body, AppDbContext db, CancellationToken cancellation)
    {
        var (start, end) = (body.StartsAt.ToUniversalTime(), body.EndsAt.ToUniversalTime());
        if (start >= end)
        {
            return Invalid("İzin başlamadan bitemez.");
        }
        await using var transaction = await db.Database.BeginTransactionAsync(cancellation);
        if (!await db.LockProviderAsync(providerId, cancellation))
        {
            return UnknownProvider();
        }
        var booked = await db.Appointments.CountAsync(
            a => a.ProviderId == providerId && a.Status == AppointmentStatus.Booked && a.StartsAt < end && a.EndsAt > start,
            cancellation);
        if (booked > 0)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict, title: $"Bu aralıkta {booked} randevu var; önce onları iptal et.");
        }
        var timeOff = new TimeOff { ProviderId = providerId, StartsAt = start, EndsAt = end };
        db.TimeOff.Add(timeOff);
        await db.SaveChangesAsync(cancellation);
        await transaction.CommitAsync(cancellation);
        return TypedResults.Created($"/management/providers/{providerId}/time-off/{timeOff.Id}", new Created(timeOff.Id));
    }

    private static async Task<Ok<List<AppointmentRow>>> ListAppointments(
        Guid providerId, DateOnly date, AppDbContext db, LocalClock clock, CancellationToken cancellation)
    {
        var from = clock.At(date, TimeOnly.MinValue).ToUniversalTime();
        var to = clock.At(date.AddDays(1), TimeOnly.MinValue).ToUniversalTime();
        var rows = await db.Appointments.AsNoTracking()
            .Where(a => a.ProviderId == providerId && a.Status == AppointmentStatus.Booked && a.StartsAt >= from && a.StartsAt < to)
            .OrderBy(a => a.StartsAt)
            .Select(a => new AppointmentRow(a.Id, a.StartsAt, a.EndsAt, a.Service!.Name, a.CustomerName, a.CustomerPhone))
            .ToListAsync(cancellation);
        return TypedResults.Ok(rows
            .Select(r => r with { StartsAt = clock.ToLocal(r.StartsAt), EndsAt = clock.ToLocal(r.EndsAt) })
            .ToList());
    }

    private static ProblemHttpResult UnknownProvider() =>
        TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, title: "Böyle bir uzman yok.");

    private static ProblemHttpResult Invalid(string title) =>
        TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: title);
}
