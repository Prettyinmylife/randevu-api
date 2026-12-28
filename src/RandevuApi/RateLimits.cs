using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;

namespace RandevuApi;

/// <summary>Customers need no account, so what one address may do in a minute is limited.</summary>
public static class RateLimits
{
    public const string Read = "read";
    public const string Write = "write";

    public static void AddRateLimits(this IServiceCollection services, IConfiguration configuration)
    {
        var reads = PerMinute(configuration, "RateLimit:ReadsPerMinute", 60);
        var writes = PerMinute(configuration, "RateLimit:WritesPerMinute", 10);
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = RejectAsync;
            options.AddPolicy(Read, context => Bucket(context, reads));
            options.AddPolicy(Write, context => Bucket(context, writes));
        });
    }

    /// <summary>
    /// Behind a proxy every request comes from the proxy's address. X-Forwarded-For is believed only when it is sent
    /// by the configured proxy; otherwise anyone could write a new address into it and never reach the limit.
    /// </summary>
    public static void UseTrustedProxy(this WebApplication app)
    {
        if (app.Configuration["TrustedProxy"] is not { Length: > 0 } setting)
        {
            return;
        }
        var options = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor };
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        options.KnownIPNetworks.Add(ParseNetwork(setting));
        app.UseForwardedHeaders(options);
    }

    /// <summary>One IPv6 customer is usually given a whole /64, so that is what counts as one address.</summary>
    public static string ClientOf(IPAddress? address)
    {
        if (address is null)
        {
            return "unknown";
        }
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        return address.AddressFamily == AddressFamily.InterNetworkV6
            ? Convert.ToHexString(address.GetAddressBytes().AsSpan(0, 8))
            : address.ToString();
    }

    /// <summary>The whole minute can be used at once; after that the requests come back one by one.</summary>
    private static RateLimitPartition<string> Bucket(HttpContext context, int perMinute) =>
        RateLimitPartition.GetTokenBucketLimiter(ClientOf(context.Connection.RemoteIpAddress), _ => new()
        {
            TokenLimit = perMinute,
            TokensPerPeriod = 1,
            ReplenishmentPeriod = TimeSpan.FromMinutes(1) / perMinute,
        });

    private static async ValueTask RejectAsync(OnRejectedContext context, CancellationToken cancellation)
    {
        var http = context.HttpContext;
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var wait))
        {
            http.Response.Headers.RetryAfter = Math.Ceiling(wait.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        }
        await http.RequestServices.GetRequiredService<IProblemDetailsService>().WriteAsync(new()
        {
            HttpContext = http,
            ProblemDetails = { Status = StatusCodes.Status429TooManyRequests, Title = "Çok fazla istek geldi, biraz sonra yeniden dene." },
        });
    }

    private static int PerMinute(IConfiguration configuration, string name, int usual) =>
        configuration.GetValue(name, usual) is > 0 and var value
            ? value
            : throw new InvalidOperationException($"'{name}' sıfırdan büyük olmalı.");

    private static System.Net.IPNetwork ParseNetwork(string setting) =>
        IPAddress.TryParse(setting, out var address)
            ? new(address, address.GetAddressBytes().Length * 8)
            : System.Net.IPNetwork.TryParse(setting, out var network)
                ? network
                : throw new InvalidOperationException("'TrustedProxy' bir IP adresi ya da ağ olmalı, örneğin 10.0.0.0/24.");
}
