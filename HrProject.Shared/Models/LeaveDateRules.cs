namespace HrProject.Shared.Models;

public static class LeaveDateRules
{
    public static DateOnly BangkokToday => DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7));

    public static DateOnly EarliestRetroactiveDate(DateOnly today)
    {
        var quarterStartMonth = ((today.Month - 1) / 3 * 3) + 1;
        return new DateOnly(today.Year, quarterStartMonth, 1).AddMonths(-3);
    }

    public static TimeOnly CalculateEndTime(TimeOnly startTime, decimal leaveHours, TimeOnly? breakStart, TimeOnly? breakEnd)
    {
        var lunchStart = breakStart ?? new TimeOnly(12, 0);
        var lunchEnd = breakEnd ?? new TimeOnly(13, 0);
        var current = startTime >= lunchStart && startTime < lunchEnd ? lunchEnd : startTime;
        var remainingMinutes = (double)leaveHours * 60;

        if (current < lunchStart)
        {
            var minutesUntilLunch = (lunchStart.ToTimeSpan() - current.ToTimeSpan()).TotalMinutes;
            if (remainingMinutes > minutesUntilLunch)
            {
                remainingMinutes -= minutesUntilLunch;
                current = lunchEnd;
            }
        }

        return current.AddMinutes(remainingMinutes);
    }
}
