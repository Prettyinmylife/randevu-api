using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using RandevuApi.Endpoints;
using RandevuApi.Tests;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(ApiFixture))]

namespace RandevuApi.Tests;

/// <summary>The real API on a real PostgreSQL; only the clock is replaced.</summary>
public class ApiFixture : IAsyncLifetime
{
    public const string ApiKey = "test-icin-uzun-bir-yonetim-anahtari-01";

    /// <summary>Monday, 08:00 in Istanbul.</summary>
    public static readonly DateTimeOffset Now = new(2027, 1, 4, 8, 0, 0, TimeSpan.FromHours(3));

    private readonly PostgreSqlContainer _database = new PostgreSqlBuilder("postgres:18-alpine").Build();
    private WebApplicationFactory<Program> _app = null!;

    public string ConnectionString => _database.GetConnectionString();
    public HttpClient Customer { get; private set; } = null!;
    public HttpClient Business { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        await _database.StartAsync();
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseSetting("ConnectionStrings:Database", ConnectionString);
            host.UseSetting("CancelTokenKey", "test-icin-uzun-bir-iptal-anahtari-0001");
            host.UseSetting("ApiKey", ApiKey);
            host.UseSetting("MigrateOnStart", "true");
            host.UseSetting("RateLimit:ReadsPerMinute", "100000");
            host.UseSetting("RateLimit:WritesPerMinute", "100000");
            host.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(new FakeTimeProvider(Now)));
        });
        Customer = _app.CreateClient();
        Business = _app.CreateClient();
        Business.DefaultRequestHeaders.Add("X-Api-Key", ApiKey);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        await _database.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    /// <summary>The same API and database, started once more with other settings.</summary>
    public WebApplicationFactory<Program> WithSettings(Action<IWebHostBuilder> settings) => _app.WithWebHostBuilder(settings);

    /// <summary>A provider of its own for each test, open on Mondays from 09:00 to 12:00.</summary>
    public async Task<(Guid Provider, Guid Service)> OpenShopAsync(int minutes = 30)
    {
        var provider = await CreateAsync("/management/providers", new { name = "Ayşe Usta" });
        var service = await CreateAsync($"/management/providers/{provider}/services", new { name = "Saç kesimi", durationMinutes = minutes });
        var hours = await Business.PutAsJsonAsync(
            $"/management/providers/{provider}/hours", new[] { new { day = "Monday", start = "09:00", end = "12:00" } });
        hours.EnsureSuccessStatusCode();
        return (provider, service);
    }

    private async Task<Guid> CreateAsync(string path, object body)
    {
        var response = await Business.PostAsJsonAsync(path, body);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<Created>())!.Id;
    }
}
