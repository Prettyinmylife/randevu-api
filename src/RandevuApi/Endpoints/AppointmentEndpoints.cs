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

public record BookedAppointment(Guid Id, DateTimeOffset StartsAt, DateTimeOffset EndsAt, string CancelToken);

public record FreeSlots(DateOnly Date, IReadOnlyList<DateTimeOffset> Slots);

/// <summary>What a customer can do without an account.</summary>
public static class AppointmentEndpoints
{
    public static void MapAppointments(this IEndpointRouteBuilder app)
    {
        app.MapGet("/providers/{providerId:guid}/slots", GetSlots);
        app.MapPost("/appointments", Book);
        app.MapDelete("/appointments/{id:guid}", Cancel);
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
            BookingOutcome.Booked => TypedResults.Created($"/appointments/{appointment!.Id}", Describe(appointment)),
            BookingOutcome.Repeated => TypedResults.Ok(Describe(appointment!)),
            BookingOutcome.Taken => Problem(StatusCodes.Status409Conflict, "Bu saat dolu."),
            BookingOutcome.NotOffered => Problem(StatusCodes.Status422UnprocessableEntity, "Bu saatte randevu verilmiyor."),
            BookingOutcome.KeyReused => Problem(
                StatusCodes.Status422UnprocessableEntity, "Bu Idempotency-Key başka bir randevu için kullanılmış."),
            _ => UnknownService(),
        };

        BookedAppointment Describe(Appointment a) =>
            new(a.Id, clock.ToLocal(a.StartsAt), clock.ToLocal(a.EndsAt), tokens.For(a.Id));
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
            return Problem(StatusCodes.Status404NotFound, "Randevu bulunamadı.");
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

    private static ProblemHttpResult UnknownService() =>
        Problem(StatusCodes.Status404NotFound, "Bu uzmanın böyle bir hizmeti yok.");

    private static ProblemHttpResult Problem(int status, string title) => TypedResults.Problem(statusCode: status, title: title);
}
