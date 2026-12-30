using Npgsql;

namespace HrProject.Api.Services;

internal static class LotusNotesEmployeeOutbox
{
    internal static bool IsValidKey(string? value) => value is { Length: 13 } && value.All(char.IsAsciiDigit);

    internal static async Task<string?> FindBossNotesEmailAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        string? employeeCode, string? fullName, CancellationToken token)
    {
        var code = employeeCode?.Trim() ?? string.Empty;
        var name = fullName?.Trim() ?? string.Empty;
        if (code.Length == 0 && name.Length == 0) return null;

        const string sql = """
            SELECT CASE WHEN count(*) = 1 THEN max(NULLIF(BTRIM(basic.email_alias), '')) END
            FROM public.employees employee
            JOIN public.employee_basic_info basic ON basic.employee_id = employee.id
            WHERE (@code <> '' AND employee.employee_code = @code)
               OR (@code = '' AND @name <> '' AND employee.is_active AND (
                   LOWER(BTRIM(basic.full_name_th)) = LOWER(@name)
                   OR LOWER(BTRIM(basic.full_name_en)) = LOWER(@name)
                   OR LOWER(BTRIM(CONCAT_WS(' ', basic.first_name_th, basic.last_name_th))) = LOWER(@name)))
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("code", code);
        command.Parameters.AddWithValue("name", name);
        return await command.ExecuteScalarAsync(token) as string;
    }

    internal static async Task<bool> QueueAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, IConfiguration configuration,
        string eventType, long? preEmployeeId, long? employeeId, string employeeCode,
        string employeeName, string? externalKey, string? payload, CancellationToken token)
    {
        externalKey = externalKey?.Trim();
        if (payload is null || !IsValidKey(externalKey)) return false;

        const string sql = """
            INSERT INTO public.lotus_notes_employee_outbox
                (event_type, pre_employee_id, employee_id, employee_code, employee_name,
                 database_name, external_key, payload)
            VALUES (@event, @pre_employee_id, @employee_id, @code, @name,
                    @database, @external_key, @payload::jsonb)
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("event", eventType);
        command.Parameters.Add(new NpgsqlParameter<long?>("pre_employee_id", preEmployeeId));
        command.Parameters.Add(new NpgsqlParameter<long?>("employee_id", employeeId));
        command.Parameters.AddWithValue("code", employeeCode);
        command.Parameters.AddWithValue("name", employeeName.Trim());
        command.Parameters.AddWithValue("database",
            Environment.GetEnvironmentVariable("LOTUS_NOTES_DATABASE") ??
            configuration["LotusNotes:Database"] ?? "Employee");
        command.Parameters.AddWithValue("external_key", externalKey!);
        command.Parameters.AddWithValue("payload", payload);
        await command.ExecuteNonQueryAsync(token);
        return true;
    }
}
