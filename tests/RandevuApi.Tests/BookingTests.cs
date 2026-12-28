using System.Net;
using System.Net.Http.Json;
using Npgsql;
using RandevuApi.Endpoints;

namespace RandevuApi.Tests;

public class BookingTests(ApiFixture api)
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_booked_time_is_no_longer_offered()
    {
        var shop = await api.OpenShopAsync();
        Assert.Contains("10:00", await SlotsAsync(shop));

        var response = await BookAsync(shop, "10:00");
        var booked = await response.Content.ReadFromJsonAsync<BookedAppointment>(Cancellation);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(At("10:30"), booked!.EndsAt);
        Assert.Equal(TimeSpan.FromHours(3), booked.StartsAt.Offset);
        Assert.Equal(
            ["09:00", "09:15", "09:30", "10:30", "10:45", "11:00", "11:15", "11:30"], await SlotsAsync(shop));
    }

    [Fact]
    public async Task Fifty_requests_for_one_time_give_one_appointment()
    {
        var shop = await api.OpenShopAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => BookAsync(shop, "10:00")));

        var counts = responses.CountBy(r => r.StatusCode).ToDictionary();
        Assert.Equal(1, counts[HttpStatusCode.Created]);
        Assert.Equal(49, counts[HttpStatusCode.Conflict]);
    }

    [Fact]
    public async Task Overlapping_start_times_never_end_up_together()
    {
        var shop = await api.OpenShopAsync(minutes: 60);
        string[] times = ["09:00", "09:15", "09:30", "09:45", "10:00", "10:15", "10:30", "10:45", "11:00"];

        await Task.WhenAll(times.SelectMany(time => new[] { BookAsync(shop, time), BookAsync(shop, time) }));

        var rows = await AppointmentsAsync(shop);
        Assert.InRange(rows.Count, 2, 3);
        Assert.All(rows.Zip(rows.Skip(1)), pair => Assert.True(pair.First.EndsAt <= pair.Second.StartsAt));
    }

    [Fact]
    public async Task The_database_itself_refuses_an_overlap()
    {
        var shop = await api.OpenShopAsync();
        await BookAsync(shop, "10:00");
        await using var connection = new NpgsqlConnection(api.ConnectionString);
        await connection.OpenAsync(Cancellation);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO appointments (id, provider_id, service_id, starts_at, ends_at, customer_name, customer_phone, status, created_at)
            SELECT gen_random_uuid(), provider_id, service_id, starts_at + interval '15 minutes', ends_at + interval '15 minutes',
                   customer_name, customer_phone, status, created_at
            FROM appointments WHERE provider_id = $1
            """, connection)
        { Parameters = { new() { Value = shop.Provider } } };

        var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Cancellation));

        Assert.Equal(PostgresErrorCodes.ExclusionViolation, error.SqlState);
    }

    [Fact]
    public async Task Two_providers_can_be_booked_at_the_same_time()
    {
        Assert.Equal(HttpStatusCode.Created, (await BookAsync(await api.OpenShopAsync(), "10:00")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await BookAsync(await api.OpenShopAsync(), "10:00")).StatusCode);
    }

    [Fact]
    public async Task Repeating_a_request_with_the_same_key_returns_the_same_appointment()
    {
        var shop = await api.OpenShopAsync();
        const string key = "istek-0001";

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => BookAsync(shop, "10:00", key)));
        var bodies = await Task.WhenAll(responses.Select(r => r.Content.ReadFromJsonAsync<BookedAppointment>(Cancellation)));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
        Assert.Equal(9, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Single(bodies.Distinct());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await BookAsync(shop, "11:00", key)).StatusCode);
    }

    [Theory]
    [InlineData("08:30")] // before opening
    [InlineData("11:45")] // would end after closing
    [InlineData("10:05")] // not on a quarter hour
    public async Task Times_that_are_not_offered_are_refused(string time)
    {
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await BookAsync(await api.OpenShopAsync(), time)).StatusCode);
    }

    [Fact]
    public async Task Bookings_are_limited_to_the_next_ninety_days()
    {
        var shop = await api.OpenShopAsync();
        Assert.NotEmpty(await SlotsAsync(shop, "2027-03-29")); // 84 days ahead
        Assert.Empty(await SlotsAsync(shop, "2027-04-05")); // 91 days ahead
        Assert.Empty(await SlotsAsync(shop, "2026-12-28"));
    }

    [Fact]
    public async Task Cancelling_needs_the_token_and_frees_the_time()
    {
        var shop = await api.OpenShopAsync();
        var booked = await (await BookAsync(shop, "10:00")).Content.ReadFromJsonAsync<BookedAppointment>(Cancellation);

        Assert.Equal(HttpStatusCode.NotFound, await CancelAsync(booked!.Id, null));
        Assert.Equal(HttpStatusCode.NotFound, await CancelAsync(booked.Id, "yanlış"));
        Assert.DoesNotContain("10:00", await SlotsAsync(shop));

        Assert.Equal(HttpStatusCode.NoContent, await CancelAsync(booked.Id, booked.CancelToken));
        Assert.Equal(HttpStatusCode.NoContent, await CancelAsync(booked.Id, booked.CancelToken));
        Assert.Equal(HttpStatusCode.Created, (await BookAsync(shop, "10:00")).StatusCode);
    }

    [Fact]
    public async Task Moving_frees_the_old_time_and_takes_the_new_one()
    {
        var shop = await api.OpenShopAsync();
        var booked = await BookedAsync(shop, "10:00");

        var response = await MoveAsync(booked, "11:00");
        var moved = await response.Content.ReadFromJsonAsync<BookedAppointment>(Cancellation);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(booked with { StartsAt = At("11:00"), EndsAt = At("11:30") }, moved);
        Assert.Equal(["09:00", "09:15", "09:30", "09:45", "10:00", "10:15", "10:30", "11:30"], await SlotsAsync(shop));
        Assert.Equal(HttpStatusCode.OK, (await MoveAsync(booked, "11:00")).StatusCode);
    }

    [Fact]
    public async Task An_appointment_can_move_onto_part_of_its_own_time()
    {
        var shop = await api.OpenShopAsync(minutes: 60);
        var booked = await BookedAsync(shop, "10:00");
        Assert.Equal(HttpStatusCode.OK, (await MoveAsync(booked, "10:15")).StatusCode);
    }

    [Fact]
    public async Task A_refused_move_leaves_the_appointment_where_it_was()
    {
        var shop = await api.OpenShopAsync();
        var booked = await BookedAsync(shop, "10:00");
        await BookedAsync(shop, "11:00");

        Assert.Equal(HttpStatusCode.Conflict, (await MoveAsync(booked, "10:45")).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await MoveAsync(booked, "13:00")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await MoveAsync(booked with { CancelToken = "yanlis" }, "09:00")).StatusCode);

        Assert.Equal([At("10:00"), At("11:00")], (await AppointmentsAsync(shop)).Select(row => row.StartsAt));
    }

    [Fact]
    public async Task A_cancelled_appointment_cannot_be_moved()
    {
        var booked = await BookedAsync(await api.OpenShopAsync(), "10:00");
        Assert.Equal(HttpStatusCode.NoContent, await CancelAsync(booked.Id, booked.CancelToken));
        Assert.Equal(HttpStatusCode.Conflict, (await MoveAsync(booked, "11:00")).StatusCode);
    }

    [Fact]
    public async Task Moves_and_bookings_racing_for_one_time_give_it_to_one()
    {
        var shop = await api.OpenShopAsync();
        var waiting = new[] { await BookedAsync(shop, "09:00"), await BookedAsync(shop, "09:30"), await BookedAsync(shop, "10:00") };

        var moves = waiting.Select(booked => MoveAsync(booked, "11:00"));
        var bookings = Enumerable.Range(0, 20).Select(_ => BookAsync(shop, "11:00"));
        var responses = await Task.WhenAll(moves.Concat(bookings));

        Assert.Single(responses, r => r.IsSuccessStatusCode);
        Assert.All(responses, r => Assert.True(r.IsSuccessStatusCode || r.StatusCode == HttpStatusCode.Conflict));
        Assert.Single(await AppointmentsAsync(shop), row => row.StartsAt == At("11:00"));
    }

    [Theory]
    [InlineData("A", "0555 000 00 00")]
    [InlineData("Deniz", "telefon")]
    public async Task Customer_details_are_checked(string name, string phone)
    {
        var shop = await api.OpenShopAsync();
        var response = await api.Customer.PostAsJsonAsync("/appointments", Body(shop, "10:00", name, phone), Cancellation);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private async Task<string[]> SlotsAsync((Guid Provider, Guid Service) shop, string date = "2027-01-04")
    {
        var free = await api.Customer.GetFromJsonAsync<FreeSlots>(
            $"/providers/{shop.Provider}/slots?serviceId={shop.Service}&date={date}", Cancellation);
        return [.. free!.Slots.Select(s => s.ToString("HH:mm"))];
    }

    private async Task<List<AppointmentRow>> AppointmentsAsync((Guid Provider, Guid Service) shop) =>
        (await api.Business.GetFromJsonAsync<List<AppointmentRow>>(
            $"/management/providers/{shop.Provider}/appointments?date=2027-01-04", Cancellation))!;

    private async Task<HttpResponseMessage> BookAsync((Guid Provider, Guid Service) shop, string time, string? key = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/appointments")
        {
            Content = JsonContent.Create(Body(shop, time, "Deniz Örnek", "0555 000 00 00")),
        };
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }
        return await api.Customer.SendAsync(request, Cancellation);
    }

    private async Task<BookedAppointment> BookedAsync((Guid Provider, Guid Service) shop, string time)
    {
        var response = await BookAsync(shop, time);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<BookedAppointment>(Cancellation))!;
    }

    private async Task<HttpResponseMessage> MoveAsync(BookedAppointment booked, string time)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/appointments/{booked.Id}")
        {
            Content = JsonContent.Create(new { startsAt = At(time) }),
        };
        request.Headers.Add("X-Cancel-Token", booked.CancelToken);
        return await api.Customer.SendAsync(request, Cancellation);
    }

    private async Task<HttpStatusCode> CancelAsync(Guid id, string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, $"/appointments/{id}");
        if (token is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Cancel-Token", Uri.EscapeDataString(token));
        }
        return (await api.Customer.SendAsync(request, Cancellation)).StatusCode;
    }

    private static object Body((Guid Provider, Guid Service) shop, string time, string name, string phone) =>
        new { providerId = shop.Provider, serviceId = shop.Service, startsAt = At(time), customerName = name, customerPhone = phone };

    private static DateTimeOffset At(string time) =>
        new(new DateOnly(2027, 1, 4), TimeOnly.Parse(time), TimeSpan.FromHours(3));
}
