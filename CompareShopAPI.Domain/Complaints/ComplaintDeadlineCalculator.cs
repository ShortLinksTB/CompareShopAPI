namespace CompareShopAPI.Domain.Complaints;

/// <summary>Internal reminder measurement only; this is not a legal interpretation of "three working days".</summary>
public static class ComplaintDeadlineCalculator
{
    private static readonly TimeZoneInfo Vietnam = TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh");

    public static DateTime Calculate(DateTime createdAtUtc, IReadOnlySet<DateOnly>? holidays = null)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(createdAtUtc, DateTimeKind.Utc), Vietnam);
        var date = DateOnly.FromDateTime(local);
        var counted = 0;
        while (counted < 3)
        {
            date = date.AddDays(1);
            if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || holidays?.Contains(date) == true) continue;
            counted++;
        }
        var localDeadline = date.ToDateTime(TimeOnly.FromDateTime(local), DateTimeKind.Unspecified);
        return TimeZoneInfo.ConvertTimeToUtc(localDeadline, Vietnam);
    }
}
