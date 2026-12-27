using System.Net;
using System.Net.Http.Json;

namespace RandevuApi.Tests;

public class ManagementTests(ApiFixture api)
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Management_is_closed_without_the_key()
    {
        var (provider, _) = await api.OpenShopAsync();
        var list = await api.Customer.GetAsync($"/management/providers/{provider}/appointments?date=2027-01-04", Cancellation);
        var create = await api.Customer.PostAsJsonAsync("/management/providers", new { name = "Deneme" }, Cancellation);
        Assert.Equal(HttpStatusCode.Unauthorized, list.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, create.StatusCode);
    }

    [Fact]
    public async Task Time_off_closes_the_slots_but_not_over_an_appointment()
    {
        var (provider, service) = await api.OpenShopAsync();
        var booking = new
        {
            providerId = provider,
            serviceId = service,
            startsAt = "2027-01-04T09:00:00+03:00",
            customerName = "Deniz Örnek",
            customerPhone = "05550000000",
        };
        (await api.Customer.PostAsJsonAsync("/appointments", booking, Cancellation)).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.Conflict, await TimeOffAsync(provider, "09:15", "10:00"));
        Assert.Equal(HttpStatusCode.Created, await TimeOffAsync(provider, "09:30", "11:30"));

        var slots = await api.Customer.GetStringAsync($"/providers/{provider}/slots?serviceId={service}&date=2027-01-04", Cancellation);
        Assert.Equal("""{"date":"2027-01-04","slots":["2027-01-04T11:30:00+03:00"]}""", slots);
    }

    [Fact]
    public async Task Working_hours_must_not_overlap()
    {
        var (provider, _) = await api.OpenShopAsync();
        object[] overlapping = [Opening("09:00", "12:00"), Opening("11:00", "14:00")];
        object[] backwards = [Opening("12:00", "09:00")];
        foreach (var hours in new[] { overlapping, backwards })
        {
            var response = await api.Business.PutAsJsonAsync($"/management/providers/{provider}/hours", hours, Cancellation);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }

    [Fact]
    public async Task A_service_must_have_a_sensible_length()
    {
        var (provider, _) = await api.OpenShopAsync();
        var response = await api.Business.PostAsJsonAsync(
            $"/management/providers/{provider}/services", new { name = "Boya", durationMinutes = 0 }, Cancellation);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static object Opening(string start, string end) => new { day = "Monday", start, end };

    private async Task<HttpStatusCode> TimeOffAsync(Guid provider, string start, string end)
    {
        var body = new { startsAt = $"2027-01-04T{start}:00+03:00", endsAt = $"2027-01-04T{end}:00+03:00" };
        return (await api.Business.PostAsJsonAsync($"/management/providers/{provider}/time-off", body, Cancellation)).StatusCode;
    }
}
