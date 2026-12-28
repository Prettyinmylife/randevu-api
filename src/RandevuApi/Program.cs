using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using RandevuApi;
using RandevuApi.Booking;
using RandevuApi.Data;
using RandevuApi.Endpoints;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(Required("ConnectionStrings:Database")).UseSnakeCaseNamingConvention());
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<LocalClock>();
builder.Services.AddSingleton(_ => new CancelTokens(Secret("CancelTokenKey")));
builder.Services.AddScoped<BookingService>();

builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddValidation();
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddRateLimits(builder.Configuration);

var app = builder.Build();

app.UseTrustedProxy();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseRateLimiter();
app.MapOpenApi();
app.MapAppointments();
app.MapManagement(Secret("ApiKey"));

if (app.Configuration.GetValue<bool>("MigrateOnStart"))
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
}

await app.RunAsync();

string Required(string name) =>
    builder.Configuration[name] ?? throw new InvalidOperationException($"'{name}' ayarı eksik.");

// A short or forgotten secret should stop the start, not weaken the service quietly.
string Secret(string name) =>
    Required(name) is { Length: >= 32 } value
        ? value
        : throw new InvalidOperationException($"'{name}' en az 32 karakter olmalı.");

public partial class Program;
