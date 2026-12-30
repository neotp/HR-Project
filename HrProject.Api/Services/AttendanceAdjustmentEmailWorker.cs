using Npgsql;

namespace HrProject.Api.Services;

internal sealed class AttendanceAdjustmentEmailWorker(
    NpgsqlDataSource dataSource,
    WorkflowEmailNotificationService notificationService,
    ILogger<AttendanceAdjustmentEmailWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            do
            {
                try
                {
                    for (var index = 0; index < 20 && await SendNext(stoppingToken); index++)
                    {
                    }
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(exception, "Attendance adjustment email cycle failed");
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task<bool> SendNext(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var select = new NpgsqlCommand("""
            SELECT attendance_daily_id, adjusted_at, employee_id, reviewer_id, work_date, review_note,
                   status_before, late_before, missing_before, status_after, late_after, missing_after
            FROM public.attendance_adjustment_email_queue
            WHERE status_after IS NOT NULL AND next_attempt_at <= CURRENT_TIMESTAMP
            ORDER BY next_attempt_at, attendance_daily_id, adjusted_at
            LIMIT 1 FOR UPDATE SKIP LOCKED
            """, connection, transaction);

        long dailyId;
        DateTimeOffset adjustedAt;
        string recipient;
        string reviewer;
        string details;
        await using (var reader = await select.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) return false;
            dailyId = reader.GetInt64(0);
            adjustedAt = reader.GetFieldValue<DateTimeOffset>(1);
            recipient = reader.GetString(2);
            reviewer = reader.GetString(3);
            details = AttendanceResultEmail.DescribeChange(
                reader.GetFieldValue<DateOnly>(4), reader.GetString(6), reader.GetInt32(7), reader.GetInt32(8),
                reader.GetString(9), reader.GetInt32(10), reader.GetInt32(11));
            if (!reader.IsDBNull(5))
                details += $"\nหมายเหตุผู้ตรวจ {reader.GetString(5)}";
        }

        var completionSql = """
            DELETE FROM public.attendance_adjustment_email_queue
            WHERE attendance_daily_id = @daily_id AND adjusted_at = @adjusted_at
            """;
        try
        {
            await notificationService.SendToEmployeesAsync(reviewer, [recipient],
                "ตรวจสอบและปรับเวลาการมาทำงานแล้ว", details, $"/open/attendance/{dailyId}", cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Attendance adjustment email for day {DailyId} will be retried", dailyId);
            completionSql = """
                UPDATE public.attendance_adjustment_email_queue
                SET next_attempt_at = CURRENT_TIMESTAMP + INTERVAL '15 minutes'
                WHERE attendance_daily_id = @daily_id AND adjusted_at = @adjusted_at
                """;
        }

        await using var completion = new NpgsqlCommand(completionSql, connection, transaction);
        completion.Parameters.AddWithValue("daily_id", dailyId);
        completion.Parameters.AddWithValue("adjusted_at", adjustedAt);
        await completion.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
