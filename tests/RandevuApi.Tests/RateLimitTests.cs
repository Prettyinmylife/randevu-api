using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace RandevuApi.Tests;

public class RateLimitTests(ApiFixture api)
{
    private const string Proxy = "10.1.0.5";

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task One_address_is_stopped_and_told_when_to_come_back()
    {
        using var client = Client();
        Assert.Equal([404, 404, 429], await SendAsync(client, 3, HttpMethod.Post, "192.0.2.1"));

        var refused = await client.SendAsync(Request(HttpMethod.Post, "192.0.2.1"), Cancellation);
        Assert.InRange(refused.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 1, 30);
        Assert.Equal("application/problem+json", refused.Content.Headers.ContentType!.MediaType);
    }

    [Fact]
    public async Task Other_addresses_and_reading_are_not_affected()
    {
        using var client = Client();
        Assert.Equal([404, 404, 429], await SendAsync(client, 3, HttpMethod.Post, "192.0.2.1"));
        Assert.Equal([404], await SendAsync(client, 1, HttpMethod.Post, "192.0.2.2"));
        Assert.Equal([404, 404, 404, 404, 429], await SendAsync(client, 5, HttpMethod.Get, "192.0.2.1"));
    }

    [Fact]
    public async Task The_forwarded_address_counts_only_when_the_trusted_proxy_sends_it()
    {
        using var client = Client(trustedProxy: "10.1.0.0/24");
        for (var customer = 1; customer <= 4; customer++)
        {
            Assert.Equal([404], await SendAsync(client, 1, HttpMethod.Post, Proxy, forwardedFor: $"192.0.2.{customer}"));
        }
        Assert.Equal([404, 429], await SendAsync(client, 2, HttpMethod.Post, Proxy, forwardedFor: "192.0.2.1"));

        // Someone who reaches the service directly cannot pass as many people.
        var statuses = new List<int>();
        for (var pretended = 1; pretended <= 3; pretended++)
        {
            statuses.AddRange(await SendAsync(client, 1, HttpMethod.Post, "198.51.100.7", forwardedFor: $"203.0.113.{pretended}"));
        }
        Assert.Equal([404, 404, 429], statuses);
    }

    [Theory]
    [InlineData("192.0.2.1", "::ffff:192.0.2.1", true)]
    [InlineData("2001:db8:0:1::1", "2001:db8:0:1:ffff::9", true)]
    [InlineData("2001:db8:0:1::1", "2001:db8:0:2::1", false)]
    [InlineData("192.0.2.1", "192.0.2.2", false)]
    public void Addresses_of_one_customer_count_together(string first, string second, bool same)
    {
        Assert.Equal(same, RateLimits.ClientOf(IPAddress.Parse(first)) == RateLimits.ClientOf(IPAddress.Parse(second)));
    }

    /// <summary>A service of its own with small limits; the shared one must not run into them.</summary>
    private HttpClient Client(string trustedProxy = "") =>
        api.WithSettings(host =>
        {
            host.UseSetting("RateLimit:ReadsPerMinute", "4");
            host.UseSetting("RateLimit:WritesPerMinute", "2");
            host.UseSetting("TrustedProxy", trustedProxy);
            host.ConfigureServices(services => services.AddSingleton<IStartupFilter, SenderAddress>());
        }).CreateClient();

    private static async Task<List<int>> SendAsync(
        HttpClient client, int count, HttpMethod method, string sender, string? forwardedFor = null)
    {
        var statuses = new List<int>();
        for (var i = 0; i < count; i++)
        {
            statuses.Add((int)(await client.SendAsync(Request(method, sender, forwardedFor), Cancellation)).StatusCode);
        }
        return statuses;
    }

    /// <summary>Asks for something that does not exist: what matters is whether the request gets through.</summary>
    private static HttpRequestMessage Request(HttpMethod method, string sender, string? forwardedFor = null)
    {
        var nobody = Guid.Empty;
        var request = method == HttpMethod.Get
            ? new HttpRequestMessage(method, $"/providers/{nobody}/slots?serviceId={nobody}&date=2027-01-04")
            : new HttpRequestMessage(method, "/appointments")
            {
                Content = JsonContent.Create(new
                {
                    providerId = nobody,
                    serviceId = nobody,
                    startsAt = ApiFixture.Now,
                    customerName = "Deniz Örnek",
                    customerPhone = "05550000000",
                }),
            };
        request.Headers.Add(SenderAddress.Header, sender);
        if (forwardedFor is not null)
        {
            request.Headers.Add("X-Forwarded-For", forwardedFor);
        }
        return request;
    }

    /// <summary>The test server has no network, so the sender's address is given in a header.</summary>
    private sealed class SenderAddress : IStartupFilter
    {
        public const string Header = "X-Test-Sender";

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, following) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(context.Request.Headers[Header].ToString());
                return following(context);
            });
            next(app);
        };
    }
}
