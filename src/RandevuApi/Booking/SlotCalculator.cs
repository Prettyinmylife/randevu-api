namespace RandevuApi.Booking;

public readonly record struct Period(DateTimeOffset Start, DateTimeOffset End)
{
    public bool Overlaps(Period other) => Start < other.End && other.Start < End;
}

public static class SlotCalculator
{
    public static readonly TimeSpan Step = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Start times at which an appointment of the given length fits: inside one opening, not in the past
    /// and clear of every busy period.
    /// </summary>
    public static IEnumerable<DateTimeOffset> FreeSlots(
        IEnumerable<Period> openings,
        IReadOnlyCollection<Period> busy,
        TimeSpan duration,
        DateTimeOffset now)
    {
        foreach (var opening in openings.OrderBy(o => o.Start))
        {
            for (var start = opening.Start; start + duration <= opening.End; start += Step)
            {
                var slot = new Period(start, start + duration);
                if (start > now && !busy.Any(slot.Overlaps))
                {
                    yield return start;
                }
            }
        }
    }
}
