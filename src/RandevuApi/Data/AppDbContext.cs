using Microsoft.EntityFrameworkCore;
using RandevuApi.Domain;

namespace RandevuApi.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Provider> Providers => Set<Provider>();
    public DbSet<Service> Services => Set<Service>();
    public DbSet<TimeOff> TimeOff => Set<TimeOff>();
    public DbSet<Appointment> Appointments => Set<Appointment>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Provider>(provider =>
        {
            provider.Property(p => p.Name).HasMaxLength(100);
            provider.HasMany(p => p.Services).WithOne().HasForeignKey(s => s.ProviderId);
            provider.HasMany(p => p.Hours).WithOne().HasForeignKey(h => h.ProviderId);
        });

        model.Entity<Service>(service =>
        {
            service.Property(s => s.Name).HasMaxLength(100);
            service.ToTable(t => t.HasCheckConstraint("ck_services_duration", "duration_minutes BETWEEN 5 AND 480"));
        });

        model.Entity<WorkingHours>()
            .ToTable("working_hours", t => t.HasCheckConstraint("ck_working_hours_order", "\"start\" < \"end\""));

        model.Entity<TimeOff>(timeOff =>
        {
            timeOff.HasOne<Provider>().WithMany().HasForeignKey(t => t.ProviderId);
            timeOff.ToTable("time_off", t => t.HasCheckConstraint("ck_time_off_order", "starts_at < ends_at"));
        });

        // Two booked appointments of one provider cannot overlap. That rule is an exclusion constraint,
        // which EF Core cannot describe; it is added by hand in the first migration.
        model.Entity<Appointment>(appointment =>
        {
            appointment.HasOne<Provider>().WithMany().HasForeignKey(a => a.ProviderId);
            appointment.Property(a => a.Status).HasConversion<string>().HasMaxLength(20);
            appointment.Property(a => a.CustomerName).HasMaxLength(100);
            appointment.Property(a => a.CustomerPhone).HasMaxLength(20);
            appointment.Property(a => a.IdempotencyKey).HasMaxLength(100);
            appointment.HasIndex(a => new { a.ProviderId, a.IdempotencyKey }).IsUnique();
            appointment.HasIndex(a => new { a.ProviderId, a.StartsAt });
            appointment.ToTable(t => t.HasCheckConstraint("ck_appointments_order", "starts_at < ends_at"));
        });
    }

    /// <summary>
    /// Holds the provider's row until the transaction ends, so that bookings, time off and working hours
    /// of one provider are decided one after another. Returns false when there is no such provider.
    /// </summary>
    public async Task<bool> LockProviderAsync(Guid providerId, CancellationToken cancellation)
    {
        var found = await Database
            .SqlQuery<Guid>($"SELECT id FROM providers WHERE id = {providerId} FOR UPDATE")
            .ToListAsync(cancellation);
        return found.Count > 0;
    }

    /// <summary>Reads an appointment and holds its row, so that it cannot be cancelled while it is being moved.</summary>
    public Task<Appointment> LockAppointmentAsync(Guid id, CancellationToken cancellation) =>
        Appointments.FromSql($"SELECT * FROM appointments WHERE id = {id} FOR UPDATE").SingleAsync(cancellation);
}
