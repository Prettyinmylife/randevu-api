using RandevuApi.Booking;

namespace RandevuApi.Tests;

public class SlotCalculatorTests
{
    private static readonly DateTimeOffset Early = At("00:00");

    [Fact]
    public void Slots_follow_each_other_every_quarter_hour_until_the_last_that_fits()
    {
        Assert.Equal(["09:00", "09:15", "09:30"], Slots([Between("09:00", "10:00")], [], 30, Early));
    }

    [Fact]
    public void An_appointment_does_not_run_into_the_lunch_break()
    {
        var slots = Slots([Between("13:00", "14:00"), Between("11:00", "12:00")], [], 45, Early);
        Assert.Equal(["11:00", "11:15", "13:00", "13:15"], slots);
    }

    [Fact]
    public void Busy_periods_are_skipped_but_may_be_touched()
    {
        var slots = Slots([Between("09:00", "11:00")], [Between("09:30", "10:00")], 30, Early);
        Assert.Equal(["09:00", "10:00", "10:15", "10:30"], slots);
    }

    [Fact]
    public void Past_times_are_not_offered()
    {
        Assert.Equal(["09:30"], Slots([Between("09:00", "10:00")], [], 30, At("09:15")));
    }

    [Fact]
    public void Nothing_fits_when_the_service_is_longer_than_the_opening()
    {
        Assert.Empty(Slots([Between("09:00", "10:00")], [], 61, Early));
    }

    private static string[] Slots(Period[] openings, Period[] busy, int minutes, DateTimeOffset now) =>
        [.. SlotCalculator.FreeSlots(openings, busy, TimeSpan.FromMinutes(minutes), now).Select(s => s.ToString("HH:mm"))];

    private static Period Between(string start, string end) => new(At(start), At(end));

    private static DateTimeOffset At(string time) =>
        new(new DateOnly(2027, 1, 4), TimeOnly.Parse(time), TimeSpan.FromHours(3));
}
