using Microsoft.EntityFrameworkCore;
using Npgsql;
using RandevuApi.Data;
using RandevuApi.Domain;

namespace RandevuApi.Booking;

public record BookingRequest(
    Guid ProviderId,
    Guid ServiceId,
    DateTimeOffset StartsAt,
    string CustomerName,
    string CustomerPhone,
    string? IdempotencyKey);

public enum BookingOutcome
{
    Booked,
    Repeated,
    KeyReused,
    UnknownService,
    NotOffered,
    Taken,
}

public record BookingResult(BookingOutcome Outcome, Appointment? Appointment = null);

public class BookingService(AppDbContext db, LocalClock clock)
{
    private const int BookableDays = 90;

    public async Task<List<DateTimeOffset>?> FreeSlotsAsync(
        Guid providerId, Guid serviceId, DateOnly date, CancellationToken cancellation)
    {
        var service = await db.Services.AsNoTracking()
            .SingleOrDefaultAsync(s => s.Id == serviceId && s.ProviderId == providerId, cancellation);
        if (service is null)
        {
            return null;
        }
        if (!IsBookable(date))
        {
            return [];
        }
        var openings = await OpeningsAsync(providerId, date, cancellation);
        var busy = await BusyAsync(providerId, date, cancellation);
        return [.. SlotCalculator.FreeSlots(openings, busy, Duration(service), clock.Now)];
    }

    public async Task<BookingResult> BookAsync(BookingRequest request, CancellationToken cancellation)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellation);
        if (!await db.LockProviderAsync(request.ProviderId, cancellation))
        {
            return new(BookingOutcome.UnknownService);
        }

        // A client that got no answer sends the same request again; it must not lose its slot to itself.
        if (request.IdempotencyKey is not null)
        {
            var earlier = await db.Appointments.AsNoTracking().SingleOrDefaultAsync(
                a => a.ProviderId == request.ProviderId && a.IdempotencyKey == request.IdempotencyKey, cancellation);
            if (earlier is not null)
            {
                return IsSameBooking(earlier, request)
                    ? new(BookingOutcome.Repeated, earlier)
                    : new(BookingOutcome.KeyReused);
            }
        }

        var service = await db.Services.AsNoTracking().SingleOrDefaultAsync(
            s => s.Id == request.ServiceId && s.ProviderId == request.ProviderId, cancellation);
        if (service is null)
        {
            return new(BookingOutcome.UnknownService);
        }

        var date = DateOnly.FromDateTime(clock.ToLocal(request.StartsAt).DateTime);
        var openings = await OpeningsAsync(request.ProviderId, date, cancellation);
        var offered = SlotCalculator.FreeSlots(openings, [], Duration(service), clock.Now);
        if (!IsBookable(date) || !offered.Contains(request.StartsAt))
        {
            return new(BookingOutcome.NotOffered);
        }

        var period = new Period(request.StartsAt, request.StartsAt + Duration(service));
        if ((await BusyAsync(request.ProviderId, date, cancellation)).Any(period.Overlaps))
        {
            return new(BookingOutcome.Taken);
        }

        var appointment = new Appointment
        {
            ProviderId = request.ProviderId,
            ServiceId = request.ServiceId,
            StartsAt = period.Start.ToUniversalTime(),
            EndsAt = period.End.ToUniversalTime(),
            CustomerName = request.CustomerName,
            CustomerPhone = request.CustomerPhone,
            IdempotencyKey = request.IdempotencyKey,
            CreatedAt = clock.Now.ToUniversalTime(),
        };
        db.Appointments.Add(appointment);
        try
        {
            await db.SaveChangesAsync(cancellation);
            await transaction.CommitAsync(cancellation);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.ExclusionViolation })
        {
            // Something wrote to the table without taking the lock; the constraint still holds.
            return new(BookingOutcome.Taken);
        }
        return new(BookingOutcome.Booked, appointment);
    }

    private bool IsBookable(DateOnly date)
    {
        var today = DateOnly.FromDateTime(clock.Now.DateTime);
        return date >= today && date <= today.AddDays(BookableDays);
    }

    private async Task<List<Period>> OpeningsAsync(Guid providerId, DateOnly date, CancellationToken cancellation)
    {
        var hours = await db.Set<WorkingHours>().AsNoTracking()
            .Where(h => h.ProviderId == providerId && h.Day == date.DayOfWeek)
            .ToListAsync(cancellation);
        return [.. hours.Select(h => new Period(clock.At(date, h.Start), clock.At(date, h.End)))];
    }

    private async Task<List<Period>> BusyAsync(Guid providerId, DateOnly date, CancellationToken cancellation)
    {
        var from = clock.At(date, TimeOnly.MinValue).ToUniversalTime();
        var to = clock.At(date.AddDays(1), TimeOnly.MinValue).ToUniversalTime();
        var appointments = db.Appointments
            .Where(a => a.ProviderId == providerId && a.Status == AppointmentStatus.Booked)
            .Select(a => new { a.StartsAt, a.EndsAt });
        var timeOff = db.TimeOff
            .Where(t => t.ProviderId == providerId)
            .Select(t => new { t.StartsAt, t.EndsAt });
        var busy = await appointments.Concat(timeOff)
            .Where(b => b.StartsAt < to && b.EndsAt > from)
            .ToListAsync(cancellation);
        return [.. busy.Select(b => new Period(b.StartsAt, b.EndsAt))];
    }

    private static TimeSpan Duration(Service service) => TimeSpan.FromMinutes(service.DurationMinutes);

    private static bool IsSameBooking(Appointment earlier, BookingRequest request) =>
        earlier.ServiceId == request.ServiceId
        && earlier.StartsAt == request.StartsAt
        && earlier.CustomerName == request.CustomerName
        && earlier.CustomerPhone == request.CustomerPhone;
}
