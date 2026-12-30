namespace HrProject.Api.Services;

public sealed class LeaveQuotaAnnualRolloverWorker(
    LeaveQuotaAnnualRolloverService service,
    IConfiguration configuration,
    ILogger<LeaveQuotaAnnualRolloverWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue("LeaveQuotaAnnualRollover:Enabled", true))
            return;

        int? completedYear = null;
        DateOnly? lastProjectionDate = null;
        DateOnly? lastAnniversaryDate = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = GetBangkokNow();
                var today = DateOnly.FromDateTime(now);
                var isNewYear = now.Month == 1 && now.Day == 1;
                if (completedYear != now.Year && (!isNewYear || now.TimeOfDay >= new TimeSpan(0, 1, 0)))
                {
                    var previousYearEnd = new DateOnly(now.Year - 1, 12, 31);
                    await service.PostPgsHolidayCreditsAsync(previousYearEnd, stoppingToken);
                    await service.PostAnniversaryEntitlementsAsync(previousYearEnd, stoppingToken, pgsOnly: !isNewYear);
                    var processed = await service.ProcessAsync(now.Year, stoppingToken, pgsOnly: !isNewYear);
                    completedYear = now.Year;
                    if (processed > 0)
                        logger.LogInformation(
                            "Annual leave quota rollover completed for {QuotaYear}: {ProcessedRows} employee/type rows",
                            now.Year, processed);
                }

                if ((!isNewYear || completedYear == now.Year) && lastAnniversaryDate != today)
                {
                    await service.PostPgsHolidayCreditsAsync(today, stoppingToken);
                    var posted = await service.PostAnniversaryEntitlementsAsync(today, stoppingToken);
                    lastAnniversaryDate = today;
                    if (posted > 0)
                        logger.LogInformation("Recorded {PostedRows} first-anniversary vacation entitlements through {Date}",
                            posted, today);
                }

                if ((!isNewYear || completedYear == now.Year) && lastProjectionDate != today)
                {
                    var nextYear = now.Year + 1;
                    var created = await service.CreateProjectedQuotasAsync(nextYear, stoppingToken);
                    lastProjectionDate = today;
                    if (created > 0)
                        logger.LogInformation(
                            "Projected new leave entitlements for {QuotaYear}: {CreatedRows} employee/type rows",
                            nextYear, created);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Annual leave quota rollover cycle failed");
            }

            // Retry failed jobs on the next tick and check daily jobs by the Bangkok date.
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        }
    }

    private static DateTime GetBangkokNow()
    {
        TimeZoneInfo zone;
        try { zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Bangkok"); }
        catch (TimeZoneNotFoundException) { zone = TimeZoneInfo.FindSystemTimeZoneById("SE Asia Standard Time"); }
        return TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone);
    }
}
