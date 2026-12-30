using System.Text.Json;
using System.Globalization;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace HrProject.AttendanceWorker;

public sealed class AttendanceProcessor(
    NpgsqlDataSource dataSource,
    IOptions<AttendanceWorkerOptions> options,
    HistoricalAttendanceSources historicalSources,
    ILogger<AttendanceProcessor> logger)
{
    private const string MiddayLeaveReviewReason = "รอตรวจสอบข้อมูลลาระหว่างวัน";
    private readonly AttendanceWorkerOptions settings = options.Value;
    private bool initializedReviewMaintenance;

    public async Task RecalculateAsync(HashSet<AttendanceKey> affected, CancellationToken token)
    {
        var minimumWorkDate = GetMinimumWorkDate();
        if (!initializedReviewMaintenance)
        {
            await ClearLegacyMiddayReviewFlags(minimumWorkDate, token);
            await ClosePreviouslyResolvedDisputes(minimumWorkDate, token);
            initializedReviewMaintenance = true;
        }

        var queued = await AddQueuedRecalculations(affected, minimumWorkDate, token);
        var today = DateOnly.FromDateTime(LocalNow());
        var yesterday = today.AddDays(-1);
        // Attendance is a result of an elapsed work day. Calendar changes may
        // queue future dates, but those dates must not become absent/late yet.
        await DeleteFutureDailyRecords(today, token);
        // Rebuild today on every cycle and yesterday for all employees so that
        // a stopped worker can safely resume before final daily calculation.
        await AddEmployeesWithScans(affected, today, token);
        if (minimumWorkDate is null || yesterday >= minimumWorkDate)
            await AddAllActiveEmployees(affected, yesterday, token);
        // Old status values are recalculated once and disappear from this query.
        await AddLegacyStatusRecords(affected, token);
        await KeepEligibleEmployeesOnly(affected, token);
        if (minimumWorkDate is not null)
            affected.RemoveWhere(key => key.WorkDate < minimumWorkDate);
        if (settings.RawScanCutoff(today) is { } cutoff)
            affected.RemoveWhere(key => key.WorkDate < cutoff && !queued.ContainsKey(key));

        foreach (var (key, requestedAt) in queued.Where(item => !affected.Contains(item.Key)))
            await CompleteQueuedRecalculation(key, requestedAt, token);

        foreach (var key in affected.OrderBy(x => x.WorkDate).ThenBy(x => x.EmployeeId))
        {
            var isQueued = queued.TryGetValue(key, out var requestedAt);
            try
            {
                await RecalculateOne(key, token);
                if (isQueued)
                    await CompleteQueuedRecalculation(key, requestedAt, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                logger.LogError(exception, "Attendance calculation failed for {EmployeeId} on {WorkDate}",
                    key.EmployeeId, key.WorkDate);
                if (isQueued)
                    await FailQueuedRecalculation(key, requestedAt, exception.Message, token);
            }
        }
    }

    private async Task ClosePreviouslyResolvedDisputes(DateOnly? minimumWorkDate, CancellationToken token)
    {
        // Reuse the saved result for older normal days; queued days use the fresh calculation.
        const string sql = """
            WITH resolved AS MATERIALIZED (
                SELECT daily.id
                FROM public.attendance_daily_records daily
                WHERE daily.calculated_status = 'PRESENT' AND daily.final_status = 'PRESENT'
                  AND daily.calculated_late_minutes = 0 AND daily.calculated_missing_minutes = 0
                  AND daily.late_minutes = 0 AND daily.missing_minutes = 0
                  AND daily.work_date < @today AND (@minimum_date IS NULL OR daily.work_date >= @minimum_date)
                  AND EXISTS (
                      SELECT 1 FROM public.attendance_responses response
                      JOIN public.attendance_response_issues issue ON issue.attendance_response_id = response.id
                      WHERE response.attendance_daily_id = daily.id AND response.status = 'SUBMITTED'
                        AND issue.status = 'SUBMITTED'
                  )
                  AND NOT EXISTS (
                      SELECT 1 FROM public.attendance_recalculation_queue queue
                      WHERE queue.employee_id = daily.employee_id AND queue.work_date = daily.work_date
                  )
                ORDER BY daily.id
                FOR UPDATE OF daily
            )
            UPDATE public.attendance_daily_records daily
            SET requires_review = public.sync_attendance_disputes(daily.id, 'PRESENT', 'PRESENT', 0, 0),
                review_reason = CASE WHEN daily.review_reason = 'มีข้อโต้แย้งรอตรวจสอบ'
                    THEN 'มาปกติ' ELSE daily.review_reason END,
                updated_at = CURRENT_TIMESTAMP
            FROM resolved
            WHERE daily.id = resolved.id
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("today", DateOnly.FromDateTime(LocalNow()));
        command.Parameters.Add(new NpgsqlParameter<DateOnly?>("minimum_date", minimumWorkDate)
            { NpgsqlDbType = NpgsqlDbType.Date });
        await command.ExecuteNonQueryAsync(token);
    }

    private async Task ClearLegacyMiddayReviewFlags(DateOnly? minimumWorkDate, CancellationToken token)
    {
        // Correct the old review flag in place so historical attendance can keep its original scan data.
        const string sql = """
            UPDATE public.attendance_daily_records daily
            SET requires_review = FALSE,
                review_reason = COALESCE(NULLIF(REPLACE(REPLACE(daily.review_reason,
                    ' · ' || @midday_reason, ''), @midday_reason, ''), ''), 'มาปกติ'),
                calculation_detail = CASE
                    WHEN strpos(daily.calculation_detail->>'Reason', @midday_reason) > 0
                    THEN jsonb_set(daily.calculation_detail, '{Reason}', to_jsonb(COALESCE(NULLIF(REPLACE(REPLACE(
                        daily.calculation_detail->>'Reason', ' · ' || @midday_reason, ''), @midday_reason, ''), ''), 'มาปกติ')))
                    ELSE daily.calculation_detail END,
                updated_at = CURRENT_TIMESTAMP
            WHERE daily.requires_review AND daily.final_status = 'PRESENT'
              AND NOT EXISTS (
                  SELECT 1 FROM public.local_pgs_sales_promoter_employees excluded
                  WHERE excluded.employee_id = daily.employee_id
              )
              AND (@minimum_date IS NULL OR daily.work_date >= @minimum_date)
              AND daily.late_minutes = 0 AND daily.missing_minutes = 0
              AND strpos(daily.review_reason, @midday_reason) > 0
              AND NOT EXISTS (
                  SELECT 1 FROM public.attendance_responses response
                  WHERE response.attendance_daily_id = daily.id AND response.status = 'SUBMITTED'
              )
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("midday_reason", MiddayLeaveReviewReason);
        command.Parameters.Add("minimum_date", NpgsqlDbType.Date).Value = (object?)minimumWorkDate ?? DBNull.Value;
        var cleared = await command.ExecuteNonQueryAsync(token);
        logger.LogInformation("Cleared midday-leave review flags for {Count} normal attendance records", cleared);
    }

    public async Task RecalculateDateOnlyAsync(DateOnly workDate, CancellationToken token)
    {
        var today = DateOnly.FromDateTime(LocalNow());
        if (workDate != today)
            throw new InvalidOperationException("One-day rebuild is limited to the current Bangkok work date.");
        var affected = new HashSet<AttendanceKey>();
        await AddEmployeesWithScans(affected, workDate, token);
        await KeepEligibleEmployeesOnly(affected, token);
        var failed = 0;
        foreach (var key in affected.OrderBy(key => key.EmployeeId))
        {
            try { await RecalculateOne(key, token); }
            catch (Exception exception)
            {
                failed++;
                logger.LogError(exception, "One-day attendance rebuild failed for {EmployeeId} on {WorkDate}",
                    key.EmployeeId, workDate);
            }
        }
        logger.LogInformation("Rebuilt attendance for {Count} employees on {WorkDate}; failures={Failures}",
            affected.Count - failed, workDate, failed);
        if (failed > 0)
            throw new InvalidOperationException($"One-day attendance rebuild failed for {failed} employees.");
    }

    public async Task RecalculateImportedCameraScansAsync(
        HashSet<AttendanceKey> affected, CancellationToken token)
    {
        if (GetMinimumWorkDate() is { } minimumWorkDate)
            affected.RemoveWhere(key => key.WorkDate < minimumWorkDate);
        await KeepEligibleEmployeesOnly(affected, token);
        var failures = 0;
        foreach (var key in affected.OrderBy(key => key.WorkDate).ThenBy(key => key.EmployeeId))
        {
            try { await RecalculateOne(key, token); }
            catch (Exception exception)
            {
                failures++;
                logger.LogError(exception,
                    "Dahua attendance recalculation failed for {EmployeeId} on {WorkDate}",
                    key.EmployeeId, key.WorkDate);
            }
        }
        if (failures > 0)
            throw new InvalidOperationException(
                $"Dahua attendance recalculation failed for {failures} employee-days.");
    }

    public async Task FinalizeExistingDateAsync(DateOnly workDate, CancellationToken token)
    {
        if (GetMinimumWorkDate() is { } minimumWorkDate && workDate < minimumWorkDate)
            throw new InvalidOperationException("Attendance before MinimumWorkDate is preserved from the historical import.");
        if (workDate >= DateOnly.FromDateTime(LocalNow()))
            throw new InvalidOperationException("Existing attendance can only be finalized after its Bangkok work date has ended.");

        // Deliberately select only persisted, scanned daily documents. Loading all
        // active employees here would recreate the no-scan absence rows cleared by
        // the test reset.
        var affected = new HashSet<AttendanceKey>();
        await using (var command = dataSource.CreateCommand("""
            SELECT employee_id
            FROM public.attendance_daily_records
            WHERE work_date = @work_date AND scan_count > 0
            ORDER BY employee_id
            """))
        {
            command.Parameters.AddWithValue("work_date", workDate);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                affected.Add(new AttendanceKey(reader.GetString(0), workDate));
        }

        var existingCount = affected.Count;
        await KeepEligibleEmployeesOnly(affected, token);
        var failures = 0;
        foreach (var key in affected.OrderBy(key => key.EmployeeId))
        {
            try { await RecalculateOne(key, token); }
            catch (Exception exception)
            {
                failures++;
                logger.LogError(exception, "Existing attendance finalization failed for {EmployeeId} on {WorkDate}",
                    key.EmployeeId, workDate);
            }
        }

        logger.LogInformation(
            "Finalized existing attendance on {WorkDate}: existing scanned rows={ExistingCount}, eligible rows={EligibleCount}, succeeded={SucceededCount}, failures={Failures}",
            workDate, existingCount, affected.Count, affected.Count - failures, failures);
        if (failures > 0)
            throw new InvalidOperationException($"Existing attendance finalization failed for {failures} employees.");
    }

    private DateOnly? GetMinimumWorkDate()
    {
        if (string.IsNullOrWhiteSpace(settings.MinimumWorkDate)) return null;
        if (DateOnly.TryParseExact(settings.MinimumWorkDate, "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return date;
        throw new InvalidOperationException("AttendanceWorker:MinimumWorkDate must be yyyy-MM-dd.");
    }

    private async Task<Dictionary<AttendanceKey, DateTime>> AddQueuedRecalculations(
        HashSet<AttendanceKey> affected, DateOnly? minimumWorkDate, CancellationToken token)
    {
        await using var command = dataSource.CreateCommand("""
            WITH discarded AS (
                DELETE FROM public.attendance_recalculation_queue WHERE work_date < @minimum_date
            )
            SELECT employee_id, work_date, requested_at
            FROM public.attendance_recalculation_queue
            WHERE (@minimum_date IS NULL OR work_date >= @minimum_date)
              AND (attempts < 10 OR (
                @historical_enabled AND requested_at <= CURRENT_TIMESTAMP - INTERVAL '15 minutes'
              ))
            ORDER BY requested_at, employee_id, work_date
            LIMIT 1000
            """);
        command.Parameters.Add("minimum_date", NpgsqlDbType.Date).Value = (object?)minimumWorkDate ?? DBNull.Value;
        command.Parameters.AddWithValue("historical_enabled", settings.RawScanRetentionDays.HasValue);
        var queued = new Dictionary<AttendanceKey, DateTime>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var key = new AttendanceKey(reader.GetString(0), reader.GetFieldValue<DateOnly>(1));
            queued.Add(key, reader.GetDateTime(2));
            affected.Add(key);
        }
        return queued;
    }

    private async Task CompleteQueuedRecalculation(
        AttendanceKey key, DateTime requestedAt, CancellationToken token)
    {
        await using var command = dataSource.CreateCommand("""
            DELETE FROM public.attendance_recalculation_queue
            WHERE employee_id = @employee_id AND work_date = @work_date AND requested_at = @requested_at
            """);
        command.Parameters.AddWithValue("employee_id", key.EmployeeId);
        command.Parameters.AddWithValue("work_date", key.WorkDate);
        command.Parameters.AddWithValue("requested_at", requestedAt);
        await command.ExecuteNonQueryAsync(token);
    }

    private async Task FailQueuedRecalculation(
        AttendanceKey key, DateTime requestedAt, string error, CancellationToken token)
    {
        await using var command = dataSource.CreateCommand("""
            UPDATE public.attendance_recalculation_queue
            SET attempts = attempts + 1, last_error = @error,
                requested_at = CURRENT_TIMESTAMP
            WHERE employee_id = @employee_id AND work_date = @work_date AND requested_at = @requested_at
            """);
        command.Parameters.AddWithValue("employee_id", key.EmployeeId);
        command.Parameters.AddWithValue("work_date", key.WorkDate);
        command.Parameters.AddWithValue("requested_at", requestedAt);
        command.Parameters.AddWithValue("error", error.Length > 4000 ? error[..4000] : error);
        await command.ExecuteNonQueryAsync(token);
    }

    private async Task AddEmployeesWithScans(
        HashSet<AttendanceKey> affected, DateOnly workDate, CancellationToken token)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT source_employee_id
            FROM public.attendance_camera_scans
            WHERE captured_at >= @work_date::date::timestamp
              AND captured_at < (@work_date::date + 1)::timestamp
            UNION
            SELECT wifi.employee_id
            FROM public.attendance_wifi_connections wifi
            JOIN public.employees employee ON employee.employee_code = wifi.employee_id
            JOIN public.employee_company_info company ON company.employee_id = employee.id
            WHERE regexp_replace(lower(company.mac_address), '[^0-9a-f]', '', 'g') = wifi.mac_address
              AND wifi.start_at >= (@work_date::date::timestamp AT TIME ZONE 'Asia/Bangkok')
              AND wifi.start_at < ((@work_date::date + 1)::timestamp AT TIME ZONE 'Asia/Bangkok')
            """);
        command.Parameters.AddWithValue("work_date", workDate);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            affected.Add(new AttendanceKey(reader.GetString(0), workDate));
    }

    private async Task AddAllActiveEmployees(
        HashSet<AttendanceKey> affected, DateOnly workDate, CancellationToken token)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT employee.employee_code
            FROM public.employees employee
            LEFT JOIN public.employee_company_info company ON company.employee_id = employee.id
            WHERE employee.is_active = TRUE
              AND COALESCE(company.exclude_attendance_calculation, FALSE) = FALSE
              AND NOT EXISTS (
                  SELECT 1 FROM public.local_pgs_sales_promoter_employees excluded
                  WHERE excluded.employee_id = employee.employee_code
              )
            """);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            affected.Add(new AttendanceKey(reader.GetString(0), workDate));
    }

    private async Task AddLegacyStatusRecords(HashSet<AttendanceKey> affected, CancellationToken token)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT employee_id, work_date
            FROM public.attendance_daily_records
            WHERE calculated_status IN ('LEAVE','INCOMPLETE','REVIEW_REQUIRED','NO_DATA')
            """);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            affected.Add(new AttendanceKey(reader.GetString(0), reader.GetFieldValue<DateOnly>(1)));
    }

    private async Task KeepEligibleEmployeesOnly(HashSet<AttendanceKey> affected, CancellationToken token)
    {
        if (affected.Count == 0)
            return;

        await using var command = dataSource.CreateCommand("""
            SELECT employee.employee_code
            FROM public.employees employee
            LEFT JOIN public.employee_company_info company ON company.employee_id = employee.id
            WHERE employee.is_active = TRUE
              AND COALESCE(company.exclude_attendance_calculation, FALSE) = FALSE
              AND NOT EXISTS (
                  SELECT 1 FROM public.local_pgs_sales_promoter_employees excluded
                  WHERE excluded.employee_id = employee.employee_code
              )
            """);
        var eligible = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            eligible.Add(reader.GetString(0));

        // Raw scans are retained for audit, but unknown, inactive, and explicitly
        // excluded employees must never produce attendance daily documents.
        affected.RemoveWhere(key => !eligible.Contains(key.EmployeeId));
    }

    private async Task RecalculateOne(AttendanceKey key, CancellationToken token)
    {
        var minimumWorkDate = GetMinimumWorkDate();
        if (minimumWorkDate is not null && key.WorkDate < minimumWorkDate)
            return;
        var today = DateOnly.FromDateTime(LocalNow());
        if (key.WorkDate > today)
        {
            await DeleteDailyRecord(key, token);
            return;
        }

        var historicalDay = settings.RawScanCutoff(today) is { } cutoff && key.WorkDate < cutoff
            ? await historicalSources.ReadAsync(key, token)
            : null;
        var dayContext = await LoadDayContext(key, historicalDay, token);
        if (!dayContext.IsWorkDay)
        {
            // Keep the existing daily record and its responses/history for audit
            // when a schedule or calendar change makes this a non-working day.
            return;
        }

        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);

        string? statusBefore = null;
        long? dailyIdBefore = null;
        TimeOnly? adjustedStart = null;
        TimeOnly? adjustedEnd = null;
        int? adjustedLateMinutes = null;
        int? adjustedMissingMinutes = null;
        const string existingSql = """
            SELECT id, calculated_status, adjusted_start_time, adjusted_end_time,
                   adjusted_late_minutes, adjusted_missing_minutes
            FROM public.attendance_daily_records
            WHERE employee_id = @employee_id AND work_date = @work_date
            FOR UPDATE
            """;
        await using (var existing = new NpgsqlCommand(existingSql, connection, transaction))
        {
            existing.Parameters.AddWithValue("employee_id", key.EmployeeId);
            existing.Parameters.AddWithValue("work_date", key.WorkDate);
            await using var reader = await existing.ExecuteReaderAsync(token);
            if (await reader.ReadAsync(token))
            {
                dailyIdBefore = reader.GetInt64(0);
                statusBefore = reader.GetString(1);
                adjustedStart = reader.IsDBNull(2) ? null : reader.GetFieldValue<TimeOnly>(2);
                adjustedEnd = reader.IsDBNull(3) ? null : reader.GetFieldValue<TimeOnly>(3);
                adjustedLateMinutes = reader.IsDBNull(4) ? null : reader.GetInt32(4);
                adjustedMissingMinutes = reader.IsDBNull(5) ? null : reader.GetInt32(5);
            }
        }

        var approvedLate = false;
        var approvedAbsent = false;
        var hasDisputesToSync = false;
        const string decisionsSql = """
            SELECT
                daily.manual_waive_late OR EXISTS (
                    SELECT 1 FROM public.attendance_response_issues issue
                    JOIN public.attendance_responses response
                      ON response.id = issue.attendance_response_id
                    WHERE response.attendance_daily_id = @daily_id
                      AND issue.issue_type = 'LATE' AND issue.status = 'APPROVED'
                ),
                daily.manual_waive_absent OR EXISTS (
                    SELECT 1 FROM public.attendance_response_issues issue
                    JOIN public.attendance_responses response
                      ON response.id = issue.attendance_response_id
                    WHERE response.attendance_daily_id = @daily_id
                      AND issue.issue_type = 'ABSENT' AND issue.status = 'APPROVED'
                ),
                EXISTS (
                    SELECT 1 FROM public.attendance_responses response
                    JOIN public.attendance_response_issues issue ON issue.attendance_response_id = response.id
                    WHERE response.attendance_daily_id = @daily_id
                      AND response.status <> 'CANCELLED'
                      AND issue.status IN ('SUBMITTED', 'AUTO_CLOSED')
                )
            FROM public.attendance_daily_records daily
            WHERE daily.id = @daily_id
            """;
        if (statusBefore is not null)
        {
            await using var decisions = new NpgsqlCommand(decisionsSql, connection, transaction);
            decisions.Parameters.AddWithValue("daily_id", dailyIdBefore!.Value);
            await using var reader = await decisions.ExecuteReaderAsync(token);
            await reader.ReadAsync(token);
            approvedLate = reader.GetBoolean(0);
            approvedAbsent = reader.GetBoolean(1);
            hasDisputesToSync = reader.GetBoolean(2);
        }

        var result = Calculate(key.WorkDate, dayContext, adjustedStart, adjustedEnd);
        var finalResult = AttendanceDecisionPolicy.Resolve(
            result.Status, result.LateMinutes, result.MissingMinutes,
            approvedLate, approvedAbsent, adjustedLateMinutes, adjustedMissingMinutes);
        var hasPendingResponse = false;
        if (hasDisputesToSync)
        {
            await using var sync = new NpgsqlCommand("""
                SELECT public.sync_attendance_disputes(
                    @daily_id, @calculated_status, @final_status, @late_minutes, @missing_minutes)
                """, connection, transaction);
            sync.Parameters.AddWithValue("daily_id", dailyIdBefore!.Value);
            sync.Parameters.AddWithValue("calculated_status", result.Status);
            sync.Parameters.AddWithValue("final_status", finalResult.Status);
            sync.Parameters.AddWithValue("late_minutes", Math.Min(result.LateMinutes, finalResult.LateMinutes));
            sync.Parameters.AddWithValue("missing_minutes", Math.Min(result.MissingMinutes, finalResult.MissingMinutes));
            hasPendingResponse = (bool)(await sync.ExecuteScalarAsync(token))!;
        }
        var reviewReason = finalResult.Status == "PRESENT"
            ? result.Reason.Replace($" · {MiddayLeaveReviewReason}", string.Empty, StringComparison.Ordinal)
            : result.Reason;

        const string upsertSql = """
            INSERT INTO public.attendance_daily_records
                (employee_id, work_date, first_scan_at, last_scan_at, scan_count,
                 calculated_status, final_status, late_minutes, missing_minutes,
                 calculated_late_minutes, calculated_missing_minutes,
                 requires_review, review_reason, calculation_detail, calculated_at, updated_at)
            VALUES
                (@employee_id, @work_date, @first_scan, @last_scan, @scan_count,
                 @status, @final_status, @final_late_minutes, @final_missing_minutes,
                 @calculated_late_minutes, @calculated_missing_minutes,
                 @requires_review, @review_reason, CAST(@detail AS jsonb),
                 clock_timestamp(), CURRENT_TIMESTAMP)
            ON CONFLICT (employee_id, work_date) DO UPDATE SET
                first_scan_at = EXCLUDED.first_scan_at, last_scan_at = EXCLUDED.last_scan_at,
                scan_count = EXCLUDED.scan_count, calculated_status = EXCLUDED.calculated_status,
                calculated_late_minutes = EXCLUDED.calculated_late_minutes,
                calculated_missing_minutes = EXCLUDED.calculated_missing_minutes,
                final_status = EXCLUDED.final_status,
                late_minutes = EXCLUDED.late_minutes,
                missing_minutes = EXCLUDED.missing_minutes,
                requires_review = EXCLUDED.requires_review,
                review_reason = EXCLUDED.review_reason,
                calculation_detail = EXCLUDED.calculation_detail,
                calculated_at = clock_timestamp(), updated_at = CURRENT_TIMESTAMP
            RETURNING id
            """;
        long dailyId;
        await using (var upsert = new NpgsqlCommand(upsertSql, connection, transaction))
        {
            upsert.Parameters.AddWithValue("employee_id", key.EmployeeId);
            upsert.Parameters.AddWithValue("work_date", key.WorkDate);
            upsert.Parameters.Add(new NpgsqlParameter<DateTime?>("first_scan", dayContext.FirstScan));
            upsert.Parameters.Add(new NpgsqlParameter<DateTime?>("last_scan", dayContext.LastScan));
            upsert.Parameters.AddWithValue("scan_count", dayContext.ScanCount);
            upsert.Parameters.AddWithValue("status", result.Status);
            upsert.Parameters.AddWithValue("final_status", finalResult.Status);
            upsert.Parameters.AddWithValue("final_late_minutes", finalResult.LateMinutes);
            upsert.Parameters.AddWithValue("final_missing_minutes", finalResult.MissingMinutes);
            upsert.Parameters.AddWithValue("calculated_late_minutes", result.LateMinutes);
            upsert.Parameters.AddWithValue("calculated_missing_minutes", result.MissingMinutes);
            upsert.Parameters.AddWithValue("requires_review", AttendanceDecisionPolicy.RequiresReview(
                finalResult, result.RequiresReview, hasPendingResponse));
            upsert.Parameters.Add(new NpgsqlParameter<string?>("review_reason", reviewReason));
            upsert.Parameters.AddWithValue("detail", JsonSerializer.Serialize(new
            {
                firstScan = dayContext.FirstScan,
                firstScanSource = dayContext.FirstScanSource,
                lastScan = dayContext.LastScan,
                dayContext.ScanCount,
                dayContext.WorkStart,
                dayContext.WorkEnd,
                dayContext.BreakStart,
                dayContext.BreakEnd,
                approvedLeaves = dayContext.Leaves,
                attendanceEvents = dayContext.Events,
                Reason = reviewReason
            }));
            dailyId = (long)(await upsert.ExecuteScalarAsync(token))!;
        }

        if (!string.Equals(statusBefore, result.Status, StringComparison.Ordinal))
        {
            const string historySql = """
                INSERT INTO public.attendance_daily_history
                    (attendance_daily_id, action, status_before, status_after,
                     details, action_by, action_by_name)
                VALUES (@id, @action, @before, @after, @details, 'SYSTEM', 'Attendance Worker')
                """;
            await using var history = new NpgsqlCommand(historySql, connection, transaction);
            history.Parameters.AddWithValue("id", dailyId);
            history.Parameters.AddWithValue("action", statusBefore is null ? "AUTO_CALCULATE" : "AUTO_RECALCULATE");
            history.Parameters.Add(new NpgsqlParameter<string?>("before", statusBefore));
            history.Parameters.AddWithValue("after", result.Status);
            history.Parameters.Add(new NpgsqlParameter<string?>("details", reviewReason));
            await history.ExecuteNonQueryAsync(token);
        }

        await transaction.CommitAsync(token);
    }

    private async Task DeleteFutureDailyRecords(DateOnly today, CancellationToken token)
    {
        await using var command = dataSource.CreateCommand("""
            DELETE FROM public.attendance_daily_records
            WHERE work_date > @today
            """);
        command.Parameters.AddWithValue("today", today);
        await command.ExecuteNonQueryAsync(token);
    }

    private async Task DeleteDailyRecord(AttendanceKey key, CancellationToken token)
    {
        await using var command = dataSource.CreateCommand("""
            DELETE FROM public.attendance_daily_records
            WHERE employee_id = @employee_id AND work_date = @work_date
            """);
        command.Parameters.AddWithValue("employee_id", key.EmployeeId);
        command.Parameters.AddWithValue("work_date", key.WorkDate);
        await command.ExecuteNonQueryAsync(token);
    }

    private const string CameraScansForDay = """
        WITH camera_scans AS (
            SELECT captured_at, source_system
            FROM public.attendance_camera_scans
            WHERE NOT @historical AND source_employee_id = @employee_id
              AND captured_at >= @work_date::date::timestamp
              AND captured_at < (@work_date::date + 1)::timestamp
            UNION ALL
            SELECT captured_at, source_system
            FROM unnest(@historical_times, @historical_sources) AS history(captured_at, source_system)
            WHERE @historical
        )

        """;

    private async Task<DayContext> LoadDayContext(
        AttendanceKey key, HistoricalAttendanceDay? history, CancellationToken token)
    {
        const string sql = CameraScansForDay + """
            SELECT
                (SELECT MIN(captured_at) FROM camera_scans),
                (SELECT MAX(captured_at) FROM camera_scans),
                (SELECT COUNT(*)::int FROM camera_scans),
                (SELECT source_system FROM camera_scans ORDER BY captured_at, source_system LIMIT 1),
                CASE WHEN @historical THEN @historical_wifi ELSE
                (SELECT MIN(start_at AT TIME ZONE 'Asia/Bangkok')
                 FROM public.attendance_wifi_connections wifi
                 JOIN public.employees employee ON employee.employee_code = wifi.employee_id
                 JOIN public.employee_company_info company ON company.employee_id = employee.id
                 WHERE wifi.employee_id = @employee_id
                   AND regexp_replace(lower(company.mac_address), '[^0-9a-f]', '', 'g') = wifi.mac_address
                   AND wifi.start_at >= (@work_date::date::timestamp AT TIME ZONE 'Asia/Bangkok')
                   AND wifi.start_at < ((@work_date::date + 1)::timestamp AT TIME ZONE 'Asia/Bangkok')) END,
                schedule.is_work_day,
                schedule.work_start,
                schedule.work_end,
                schedule.break_start,
                schedule.break_end,
                public.get_employee_full_day_leave_flag(@employee_id, @work_date)
            FROM public.get_employee_work_schedule(@employee_id, @work_date) AS schedule
            """;
        DateTime? first;
        DateTime? last;
        int count;
        string? firstSource;
        bool isWorkDay;
        bool hasWorkStart;
        bool hasWorkEnd;
        TimeOnly workStart;
        TimeOnly workEnd;
        TimeOnly? breakStart;
        TimeOnly? breakEnd;
        bool treatEightHourLeaveAsFullDay;
        await using (var command = dataSource.CreateCommand(sql))
        {
            AddScanParameters(command, key, history);
            command.Parameters.Add("historical_wifi", NpgsqlDbType.Timestamp).Value =
                (object?)history?.FirstWifi ?? DBNull.Value;
            await using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token))
                throw new InvalidOperationException($"No work schedule was returned for {key.EmployeeId} on {key.WorkDate}.");
            first = reader.IsDBNull(0) ? null : reader.GetDateTime(0);
            last = reader.IsDBNull(1) ? null : reader.GetDateTime(1);
            count = reader.GetInt32(2);
            firstSource = reader.IsDBNull(3) ? null : reader.GetString(3);
            var wifiFirst = reader.IsDBNull(4) ? (DateTime?)null : reader.GetDateTime(4);
            if (wifiFirst is not null && (first is null || wifiFirst < first))
            {
                first = wifiFirst;
                count++;
                firstSource = "WIFI";
            }
            isWorkDay = reader.GetBoolean(5);
            hasWorkStart = !reader.IsDBNull(6);
            hasWorkEnd = !reader.IsDBNull(7);
            workStart = hasWorkStart ? reader.GetFieldValue<TimeOnly>(6) : default;
            workEnd = hasWorkEnd ? reader.GetFieldValue<TimeOnly>(7) : default;
            breakStart = reader.IsDBNull(8) ? null : reader.GetFieldValue<TimeOnly>(8);
            breakEnd = reader.IsDBNull(9) ? null : reader.GetFieldValue<TimeOnly>(9);
            treatEightHourLeaveAsFullDay = reader.GetBoolean(10);
        }

        if (isWorkDay)
        {
            var invalidBreak = (breakStart is null) != (breakEnd is null) ||
                (breakStart is { } start && breakEnd is { } end &&
                 (start < workStart || start >= end || end > workEnd));
            if (!hasWorkStart || !hasWorkEnd || workStart >= workEnd || invalidBreak)
                throw new InvalidOperationException($"Invalid work schedule for {key.EmployeeId} on {key.WorkDate}.");
        }

        if (!isWorkDay)
            return new DayContext(first, last, count, firstSource, false,
                workStart, workEnd, breakStart, breakEnd, false, [], []);

        const string leaveSql = """
            SELECT start_time, leave_hours, document_no
            FROM public.leave_documents
            WHERE creator_employee_id = @employee_id AND leave_date = @work_date
              AND status IN ('APPROVED', 'EDIT_REQUESTED', 'CANCEL_REQUESTED')
            ORDER BY start_time, id
            """;
        var leaves = new List<ApprovedLeave>();
        await using (var command = dataSource.CreateCommand(leaveSql))
        {
            command.Parameters.AddWithValue("employee_id", key.EmployeeId);
            command.Parameters.AddWithValue("work_date", key.WorkDate);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                var start = reader.GetFieldValue<TimeOnly>(0);
                var hours = reader.GetDecimal(1);
                leaves.Add(new ApprovedLeave(start, AddWorkingHours(start, hours, breakStart, breakEnd),
                    hours, reader.GetString(2)));
            }
        }

        const string eventSql = CameraScansForDay + """
            SELECT event.start_time, event.end_time, event.event_type,
                   COALESCE(NULLIF(event.title, ''), event_type.name_th),
                   EXISTS
                   (
                       SELECT 1
                       FROM camera_scans scan
                       WHERE scan.captured_at::time >= event.start_time
                         AND scan.captured_at::time < event.end_time
                   ) AS has_office_scan,
                   event_type.allow_coverage_with_office_scan
            FROM public.attendance_calendar_events event
            JOIN public.attendance_event_types event_type
              ON event_type.code = event.event_type
            WHERE event.employee_id = @employee_id AND event.event_date = @work_date
              AND event_type.counts_as_work_time = TRUE
              AND event.status = 'APPROVED'
            ORDER BY event.start_time, event.id
            """;
        var events = new List<AttendanceEvent>();
        await using (var command = dataSource.CreateCommand(eventSql))
        {
            AddScanParameters(command, key, history);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                events.Add(new AttendanceEvent(reader.GetFieldValue<TimeOnly>(0),
                    reader.GetFieldValue<TimeOnly>(1), reader.GetString(2), reader.GetString(3),
                    reader.GetBoolean(4), reader.GetBoolean(5)));
        }
        return new DayContext(first, last, count, firstSource, true,
            workStart, workEnd, breakStart, breakEnd, treatEightHourLeaveAsFullDay, leaves, events);
    }

    private static void AddScanParameters(
        NpgsqlCommand command, AttendanceKey key, HistoricalAttendanceDay? history)
    {
        command.Parameters.AddWithValue("employee_id", key.EmployeeId);
        command.Parameters.AddWithValue("work_date", key.WorkDate);
        command.Parameters.AddWithValue("historical", history is not null);
        command.Parameters.AddWithValue("historical_times", NpgsqlDbType.Array | NpgsqlDbType.Timestamp,
            history?.Scans.Select(scan => scan.Time).ToArray() ?? Array.Empty<DateTime>());
        command.Parameters.AddWithValue("historical_sources", NpgsqlDbType.Array | NpgsqlDbType.Varchar,
            history?.Scans.Select(scan => scan.Source).ToArray() ?? Array.Empty<string>());
    }

    private CalculationResult Calculate(DateOnly workDate, DayContext context, TimeOnly? adjustedStart, TimeOnly? adjustedEnd)
    {
        if (context.TreatEightHourLeaveAsFullDay && context.Leaves.Any(leave => leave.Hours >= 8m))
            return new("PRESENT", 0, 0, false, "ลาเต็มวันตามประเภทเวลาทำงาน");

        var now = LocalNow();
        var isTodayBeforeEnd = workDate == DateOnly.FromDateTime(now) && TimeOnly.FromDateTime(now) < context.WorkEnd;
        var requiresReview = context.Leaves.Any(x => x.Start > context.WorkStart && x.End < context.WorkEnd);
        var coverages = context.Leaves
            .Select(item => new CoveredInterval(item.Start, item.End))
            .Concat(context.Events
                .Where(item => item.CoversAttendance)
                .Select(item => new CoveredInterval(item.Start, item.End)))
            .ToList();
        var eventSummary = BuildEventSummary(context.Events);

        if (context.ScanCount == 0 && adjustedStart is null)
        {
            if (isTodayBeforeEnd)
                return new("IN_PROGRESS", 0, 0, requiresReview,
                    AppendEventSummary(requiresReview
                        ? "ยังไม่พบข้อมูลสแกนและมีใบลาระหว่างวันที่ต้องตรวจสอบ"
                        : "ยังไม่พบข้อมูลสแกนระหว่างวันทำงาน", eventSummary));

            var absentMinutes = (int)Math.Ceiling(UncoveredWorkingMinutes(
                context.WorkStart, context.WorkEnd, context, coverages));
            return absentMinutes > 0
                ? new("ABSENT", 0, absentMinutes, requiresReview,
                    AppendEventSummary(BuildReason(0, absentMinutes, requiresReview), eventSummary))
                : new("PRESENT", 0, 0, requiresReview,
                    AppendEventSummary(BuildReason(0, 0, requiresReview), eventSummary));
        }

        var first = adjustedStart ?? TimeOnly.FromDateTime(context.FirstScan!.Value);
        var last = adjustedEnd ?? (context.LastScan is null ? context.WorkStart : TimeOnly.FromDateTime(context.LastScan.Value));
        var meetsFullOfficeScan = adjustedStart is null && context.LastScan is not null &&
            first < context.WorkStart.AddMinutes(1) && last >= context.WorkEnd;
        var uncoveredBeforeFirst = UncoveredWorkingMinutes(context.WorkStart, first, context, coverages);
        // The first complete uncovered minute after the scheduled start is late.
        var lateMinutes = uncoveredBeforeFirst >= 1
            ? Math.Max(1, (int)Math.Floor(uncoveredBeforeFirst))
            : 0;
        var missingMinutes = isTodayBeforeEnd
            ? 0
            : (int)Math.Ceiling(UncoveredWorkingMinutes(last, context.WorkEnd, context, coverages));

        var status = isTodayBeforeEnd
            ? (lateMinutes > 0 ? "LATE" : "IN_PROGRESS")
            : missingMinutes > 0
                ? "ABSENT"
                : lateMinutes > 0 ? "LATE" : "PRESENT";
        var reason = BuildReason(lateMinutes, missingMinutes, requiresReview, isTodayBeforeEnd);
        reason = meetsFullOfficeScan
            ? $"{reason} · ทำงานที่บริษัท"
            : AppendEventSummary(reason, eventSummary);
        if (!meetsFullOfficeScan && context.Events.Any(item => !item.CoversAttendance))
            reason = $"{reason} · พบสแกนในช่วง Event จึงคำนวณตามเวลาทำงานที่บริษัท";
        return new(status, lateMinutes, missingMinutes, requiresReview, reason);
    }

    private static double UncoveredWorkingMinutes(
        TimeOnly rangeStart, TimeOnly rangeEnd, DayContext context,
        IReadOnlyList<CoveredInterval> coverages)
    {
        if (rangeEnd <= rangeStart) return 0;
        if (context.BreakStart is null || context.BreakEnd is null)
            return Math.Max(0, UncoveredSegmentMinutes(
                rangeStart, rangeEnd, context.WorkStart, context.WorkEnd, coverages));

        return Math.Max(0,
            UncoveredSegmentMinutes(rangeStart, rangeEnd, context.WorkStart, context.BreakStart.Value, coverages) +
            UncoveredSegmentMinutes(rangeStart, rangeEnd, context.BreakEnd.Value, context.WorkEnd, coverages));
    }

    private static double UncoveredSegmentMinutes(
        TimeOnly rangeStart, TimeOnly rangeEnd,
        TimeOnly segmentStart, TimeOnly segmentEnd,
        IReadOnlyList<CoveredInterval> coverages)
    {
        var start = rangeStart > segmentStart ? rangeStart : segmentStart;
        var end = rangeEnd < segmentEnd ? rangeEnd : segmentEnd;
        if (end <= start) return 0;

        var covered = coverages
            .Select(coverage => (
                Start: coverage.Start > start ? coverage.Start : start,
                End: coverage.End < end ? coverage.End : end))
            .Where(interval => interval.End > interval.Start)
            .OrderBy(interval => interval.Start)
            .ToList();
        var coveredMinutes = 0d;
        TimeOnly? currentStart = null;
        TimeOnly? currentEnd = null;
        foreach (var interval in covered)
        {
            if (currentStart is null)
            {
                currentStart = interval.Start;
                currentEnd = interval.End;
            }
            else if (interval.Start <= currentEnd!.Value)
            {
                if (interval.End > currentEnd.Value) currentEnd = interval.End;
            }
            else
            {
                coveredMinutes += MinutesBetween(currentStart.Value, currentEnd!.Value);
                currentStart = interval.Start;
                currentEnd = interval.End;
            }
        }
        if (currentStart is not null)
            coveredMinutes += MinutesBetween(currentStart.Value, currentEnd!.Value);
        return MinutesBetween(start, end) - coveredMinutes;
    }

    private static double MinutesBetween(TimeOnly start, TimeOnly end) =>
        TimeSpan.FromTicks(end.Ticks - start.Ticks).TotalMinutes;

    private static string BuildReason(
        int lateMinutes, int missingMinutes, bool requiresReview, bool isInProgress = false)
    {
        var parts = new List<string>();
        if (lateMinutes > 0) parts.Add($"มาสาย {lateMinutes} นาที");
        if (missingMinutes > 0) parts.Add($"ขาดงาน {missingMinutes} นาที");
        if (parts.Count == 0) parts.Add(isInProgress ? "อยู่ในช่วงเวลาทำงาน" : "มาปกติ");
        if (requiresReview) parts.Add(MiddayLeaveReviewReason);
        return string.Join(" · ", parts);
    }

    private static string? BuildEventSummary(IReadOnlyList<AttendanceEvent> events)
    {
        if (events.Count == 0) return null;
        return string.Join(", ", events.Select(item =>
            $"{item.Title} {item.Start:HH\\:mm}–{item.End:HH\\:mm}"));
    }

    private static string AppendEventSummary(string reason, string? eventSummary) =>
        string.IsNullOrWhiteSpace(eventSummary) ? reason : $"{reason} · {eventSummary}";

    private DateTime LocalNow()
    {
        try { return TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTimeOffset.UtcNow, settings.TimeZone).DateTime; }
        catch { return DateTime.UtcNow.AddHours(7); }
    }

    private static TimeOnly AddWorkingHours(
        TimeOnly start, decimal hours, TimeOnly? breakStart, TimeOnly? breakEnd)
    {
        var remaining = (int)Math.Round(hours * 60, MidpointRounding.AwayFromZero);
        if (breakStart is null || breakEnd is null)
            return start.AddMinutes(remaining);

        var current = start >= breakStart.Value && start < breakEnd.Value ? breakEnd.Value : start;
        if (current < breakStart.Value)
        {
            var beforeBreak = (int)(breakStart.Value.ToTimeSpan() - current.ToTimeSpan()).TotalMinutes;
            if (remaining <= beforeBreak) return current.AddMinutes(remaining);
            remaining -= beforeBreak;
            current = breakEnd.Value;
        }
        return current.AddMinutes(remaining);
    }

    private sealed record DayContext(
        DateTime? FirstScan, DateTime? LastScan, int ScanCount,
        string? FirstScanSource,
        bool IsWorkDay, TimeOnly WorkStart, TimeOnly WorkEnd,
        TimeOnly? BreakStart, TimeOnly? BreakEnd,
        bool TreatEightHourLeaveAsFullDay,
        IReadOnlyList<ApprovedLeave> Leaves,
        IReadOnlyList<AttendanceEvent> Events);
    private sealed record ApprovedLeave(TimeOnly Start, TimeOnly End, decimal Hours, string DocumentNo);
    private sealed record AttendanceEvent(
        TimeOnly Start, TimeOnly End, string EventType, string Title, bool HasOfficeScan, bool AllowCoverageWithOfficeScan)
    {
        public bool CoversAttendance => !HasOfficeScan || AllowCoverageWithOfficeScan;
    }
    private sealed record CoveredInterval(TimeOnly Start, TimeOnly End);
    private sealed record CalculationResult(
        string Status, int LateMinutes, int MissingMinutes, bool RequiresReview, string Reason);
}
