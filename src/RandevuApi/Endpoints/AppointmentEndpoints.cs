using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using RandevuApi.Booking;
using RandevuApi.Data;
using RandevuApi.Domain;

namespace RandevuApi.Endpoints;

public record BookAppointment(
    Guid ProviderId,
    Guid ServiceId,
    DateTimeOffset StartsAt,
    [property: Required, StringLength(100, MinimumLength = 2)] string CustomerName,
    [property: Required, RegularExpression(@"^\+?[0-9 ]{10,16}$")] string CustomerPhone);

public record MoveAppointment(DateTimeOffset StartsAt);

public record BookedAppointment(Guid Id, DateTimeOffset StartsAt, DateTimeOffset EndsAt, string CancelToken);

public record FreeSlots(DateOnly Date, IReadOnlyList<DateTimeOffset> Slots);

/// <summary>What a customer can do without an account.</summary>
public static class AppointmentEndpoints
{
    public static void MapAppointments(this IEndpointRouteBuilder app)
    {
        app.MapGet("/providers/{providerId:guid}/slots", GetSlots).RequireRateLimiting(RateLimits.Read);
        app.MapPost("/appointments", Book).RequireRateLimiting(RateLimits.Write);
        app.MapPut("/appointments/{id:guid}", Move).RequireRateLimiting(RateLimits.Write);
        app.MapDelete("/appointments/{id:guid}", Cancel).RequireRateLimiting(RateLimits.Write);
    }

    private static async Task<Results<Ok<FreeSlots>, ProblemHttpResult>> GetSlots(
        Guid providerId, Guid serviceId, DateOnly date, BookingService booking, CancellationToken cancellation)
    {
        var slots = await booking.FreeSlotsAsync(providerId, serviceId, date, cancellation);
        return slots is null ? UnknownService() : TypedResults.Ok(new FreeSlots(date, slots));
    }

    private static async Task<Results<Created<BookedAppointment>, Ok<BookedAppointment>, ProblemHttpResult>> Book(
        BookAppointment body,
        [FromHeader(Name = "Idempotency-Key"), StringLength(100, MinimumLength = 8)] string? idempotencyKey,
        BookingService booking,
        CancelTokens tokens,
        LocalClock clock,
        CancellationToken cancellation)
    {
        var request = new BookingRequest(
            body.ProviderId, body.ServiceId, body.StartsAt, body.CustomerName.Trim(), body.CustomerPhone.Trim(), idempotencyKey);
        var (outcome, appointment) = await booking.BookAsync(request, cancellation);
        return outcome switch
        {
            BookingOutcome.Booked => TypedResults.Created(
                $"/appointments/{appointment!.Id}", Describe(appointment, tokens, clock)),
            BookingOutcome.Repeated => TypedResults.Ok(Describe(appointment!, tokens, clock)),
            BookingOutcome.Taken => Problem(StatusCodes.Status409Conflict, "Bu saat dolu."),
            BookingOutcome.NotOffered => Problem(StatusCodes.Status422UnprocessableEntity, "Bu saatte randevu verilmiyor."),
            BookingOutcome.KeyReused => Problem(
                StatusCodes.Status422UnprocessableEntity, "Bu Idempotency-Key başka bir randevu için kullanılmış."),
            _ => UnknownService(),
        };
    }

    private static async Task<Results<Ok<BookedAppointment>, ProblemHttpResult>> Move(
        Guid id,
        MoveAppointment body,
        [FromHeader(Name = "X-Cancel-Token")] string? token,
        BookingService booking,
        CancelTokens tokens,
        LocalClock clock,
        CancellationToken cancellation)
    {
        if (!tokens.Matches(id, token))
        {
            return UnknownAppointment();
        }
        var (outcome, appointment) = await booking.MoveAsync(id, body.StartsAt, cancellation);
        return outcome switch
        {
            MoveOutcome.Moved => TypedResults.Ok(Describe(appointment!, tokens, clock)),
            MoveOutcome.Cancelled => Problem(StatusCodes.Status409Conflict, "İptal edilmiş randevu taşınamaz."),
            MoveOutcome.Started => Problem(StatusCodes.Status409Conflict, "Başlamış randevu taşınamaz."),
            MoveOutcome.Taken => Problem(StatusCodes.Status409Conflict, "Bu saat dolu, randevun eski saatinde duruyor."),
            MoveOutcome.NotOffered => Problem(StatusCodes.Status422UnprocessableEntity, "Bu saatte randevu verilmiyor."),
            _ => UnknownAppointment(),
        };
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> Cancel(
        Guid id,
        [FromHeader(Name = "X-Cancel-Token")] string? token,
        AppDbContext db,
        CancelTokens tokens,
        LocalClock clock,
        CancellationToken cancellation)
    {
        // A wrong token and an unknown id get the same answer, so ids cannot be probed.
        var appointment = tokens.Matches(id, token)
            ? await db.Appointments.SingleOrDefaultAsync(a => a.Id == id, cancellation)
            : null;
        if (appointment is null)
        {
            return UnknownAppointment();
        }
        if (appointment.Status == AppointmentStatus.Booked)
        {
            if (appointment.StartsAt <= clock.Now)
            {
                return Problem(StatusCodes.Status409Conflict, "Başlamış randevu iptal edilemez.");
            }
            appointment.Status = AppointmentStatus.Cancelled;
            await db.SaveChangesAsync(cancellation);
        }
        return TypedResults.NoContent();
    }

    private static BookedAppointment Describe(Appointment a, CancelTokens tokens, LocalClock clock) =>
        new(a.Id, clock.ToLocal(a.StartsAt), clock.ToLocal(a.EndsAt), tokens.For(a.Id));

    private static ProblemHttpResult UnknownAppointment() => Problem(StatusCodes.Status404NotFound, "Randevu bulunamadı.");

    private static ProblemHttpResult UnknownService() =>
        Problem(StatusCodes.Status404NotFound, "Bu uzmanın böyle bir hizmeti yok.");

    private static ProblemHttpResult Problem(int status, string title) => TypedResults.Problem(statusCode: status, title: title);
}
