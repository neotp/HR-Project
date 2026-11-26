using System.Text.Json;
using HrProject.Shared.Models;
using Npgsql;

namespace HrProject.Api.Services;

public sealed partial class DataImportService
{
    internal static async Task<ImportPreviewDto> EvaluateProductTargets(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Payload payload,
        Guid batchId, CancellationToken token)
    {
        var issues = new List<ImportIssueDto>();
        var results = new List<ImportResultRowDto>();
        var employees = new List<(long Id, string Code, string Name, string Department)>();
        await using (var command = new NpgsqlCommand("""
            SELECT e.id,e.employee_code,COALESCE(NULLIF(b.full_name_th,''),b.full_name_en,''),
                   COALESCE(c.department,'')
            FROM public.employees e
            LEFT JOIN public.employee_basic_info b ON b.employee_id=e.id
            LEFT JOIN public.employee_company_info c ON c.employee_id=e.id
            ORDER BY e.id
            """, connection, transaction))
        {
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                employees.Add((reader.GetInt64(0),reader.GetString(1),reader.GetString(2),reader.GetString(3)));
        }
        var masters = new Dictionary<string, List<(long Id, string Name)>>();
        foreach (var (field, table, column) in new[] {
            ("ProductBu","product_business_units","product_business_unit_name"),
            ("Brand","brands","brand_name"), ("CommGroup","comm_groups","comm_group_name") })
        {
            var items = new List<(long Id, string Name)>();
            await using var command = new NpgsqlCommand(
                $"SELECT id,{column} FROM public.{table} WHERE is_active=TRUE ORDER BY id", connection, transaction);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) items.Add((reader.GetInt64(0),reader.GetString(1)));
            masters[field] = items;
        }
        var targetKeys = new HashSet<(string GroupId, string Key)>();
        if (payload.Rows.Any(row => !string.IsNullOrWhiteSpace(Value(row.Cells,"CommGroupTargetKey"))))
        {
            await using var command = new NpgsqlCommand("""
                SELECT comm_group_id,target_key FROM public.comm_group_target_keys
                UNION
                SELECT id,commgrp_target_key FROM public.comm_groups
                WHERE NULLIF(BTRIM(commgrp_target_key),'') IS NOT NULL
                """, connection, transaction);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                targetKeys.Add((reader.GetInt64(0).ToString(Invariant),reader.GetString(1).Trim().ToUpperInvariant()));
        }
        // Include the full existing assignment set in the snapshot so a concurrent
        // change cannot silently disappear when replacing an employee's assignments.
        var current = new Dictionary<long, List<(string Period, long Bu, long Brand, long Comm)>>();
        await using (var command = new NpgsqlCommand("""
            SELECT employee_id,period_code,product_business_unit_id,brand_id,comm_group_id
            FROM public.employee_product_targets WHERE is_current=TRUE
            ORDER BY employee_id,period_code,product_business_unit_id,brand_id,comm_group_id
            """, connection, transaction))
        {
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                var id = reader.GetInt64(0);
                if (!current.TryGetValue(id, out var items)) current[id] = items = [];
                items.Add((reader.GetString(1),reader.GetInt64(2),reader.GetInt64(3),reader.GetInt64(4)));
            }
        }
        var seen = new HashSet<string>();
        foreach (var source in payload.Rows)
        {
            var values = source.Cells.ToDictionary(item => item.Key, item => item.Value.Trim());
            void Error(string field, string message) => issues.Add(new(
                source.RowNumber,field,payload.Columns.GetValueOrDefault(field,""),
                Value(values,field),"ERROR",message));
            var code = EmployeeCodeFormat.NormalizeNew(Value(values,"EmployeeCode"));
            values["EmployeeCode"] = code;
            var matches = employees.Where(employee => EmployeeCodeFormat.Display(employee.Code) == code).ToList();
            if (!EmployeeCodeFormat.IsValid(code)) Error("EmployeeCode","รหัสพนักงานต้องเป็นตัวเลขไม่เกิน 6 หลัก");
            if (matches.Count != 1) Error("EmployeeCode","ไม่พบพนักงานที่ตรงกันเพียงคนเดียว");
            foreach (var field in masters.Keys)
            {
                var name = Value(values,field);
                var found = masters[field].Where(item =>
                    string.Equals(item.Name.Trim(),name,StringComparison.OrdinalIgnoreCase)).ToList();
                if (found.Count != 1)
                    Error(field,"ไม่พบชื่อที่เปิดใช้งานตรงกันเพียงรายการเดียว กรุณาตรวจชื่อหรือเพิ่มใน Master Data ก่อน");
                else
                {
                    values[field] = found[0].Name;
                    values["_" + field + "Id"] = found[0].Id.ToString(Invariant);
                }
            }
            var commGroupId = Value(values,"_CommGroupId");
            var sourceKey = Value(values,"CommGroupTargetKey");
            var changes = new List<ImportChangeDto>();
            if (sourceKey.Length > 200 || sourceKey.StartsWith('#') || sourceKey.Any(char.IsControl))
                Error("CommGroupTargetKey","รหัสต้นทางไม่ถูกต้องหรือยาวเกิน 200 ตัวอักษร");
            else if (sourceKey.Length > 0 && commGroupId.Length > 0)
            {
                var exists = targetKeys.Contains((commGroupId, sourceKey.ToUpperInvariant()));
                values["_targetKeyExists"] = exists.ToString();
                if (!exists)
                {
                    values["_newCommGroupTargetKey"] = sourceKey;
                    changes.Add(new("CommGroupTargetKey","",sourceKey));
                }
            }
            var key = string.Join("|", code, Value(values,"_ProductBuId"),
                Value(values,"_BrandId"),Value(values,"_CommGroupId"),sourceKey.ToUpperInvariant());
            if (!seen.Add(key)) Error("Brand","พบรหัสพนักงาน / Product BU / Brand / Comm.grp ซ้ำในไฟล์");
            var action = "INSERT";
            if (matches.Count == 1)
            {
                var employee = matches[0];
                values["_employeeId"] = employee.Id.ToString(Invariant);
                values["_employeeName"] = employee.Name;
                values["_department"] = employee.Department;
                var existing = current.GetValueOrDefault(employee.Id) ?? [];
                values["_existingAssignments"] = JsonSerializer.Serialize(existing.Select(item =>
                    new { item.Period, item.Bu, item.Brand, item.Comm }));
                var exists = existing.Any(item => item.Period == payload.ProductPeriod &&
                    item.Bu.ToString(Invariant) == Value(values,"_ProductBuId") &&
                    item.Brand.ToString(Invariant) == Value(values,"_BrandId") &&
                    item.Comm.ToString(Invariant) == Value(values,"_CommGroupId"));
                if (payload.ProductMode == "ADD" && exists)
                    action = changes.Count == 0 ? "SKIP" : "UPDATE";
                if (payload.ProductMode == "REPLACE" && existing.Count > 0)
                {
                    action = "UPDATE";
                    changes.Add(new("Assignments",$"{existing.Count} รายการปัจจุบัน",
                        "แทนที่ด้วยทุกรายการของพนักงานคนนี้ในไฟล์"));
                }
            }
            values["Period"] = payload.ProductPeriod;
            results.Add(new(source.RowNumber,code,action,values,changes));
        }
        return new(batchId,results.Count,results.Count(row => row.Action=="INSERT"),
            results.Count(row => row.Action=="UPDATE"),results.Count(row => row.Action=="SKIP"),
            issues,results,[]);
    }

    private static async Task<long> WriteProductTarget(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ImportResultRowDto row,
        Payload payload, string actor, CancellationToken token)
    {
        var values = row.Values;
        var commGroupId = long.Parse(Value(values,"_CommGroupId"),Invariant);
        var targetKey = Value(values,"_newCommGroupTargetKey");
        if (targetKey.Length > 0)
        {
            await using var saveKey = new NpgsqlCommand("""
                INSERT INTO public.comm_group_target_keys(comm_group_id,target_key,created_by)
                VALUES (@id,@key,@actor) ON CONFLICT DO NOTHING
                """, connection, transaction);
            saveKey.Parameters.AddWithValue("key",targetKey);
            saveKey.Parameters.AddWithValue("actor",actor);
            saveKey.Parameters.AddWithValue("id",commGroupId);
            await saveKey.ExecuteNonQueryAsync(token);
        }
        await using var command = new NpgsqlCommand("""
            INSERT INTO public.employee_product_targets
                (period_code,employee_id,product_business_unit_id,brand_id,comm_group_id,
                 department_snapshot,is_current,assigned_by)
            VALUES (@period,@employee,@bu,@brand,@comm,@department,TRUE,@actor)
            ON CONFLICT (period_code,employee_id,product_business_unit_id,brand_id,comm_group_id)
            DO UPDATE SET is_current=TRUE,department_snapshot=EXCLUDED.department_snapshot,
                          assigned_by=EXCLUDED.assigned_by,assigned_at=CURRENT_TIMESTAMP
            RETURNING id
            """, connection, transaction);
        command.Parameters.AddWithValue("period",payload.ProductPeriod);
        command.Parameters.AddWithValue("employee",long.Parse(Value(values,"_employeeId"),Invariant));
        command.Parameters.AddWithValue("bu",long.Parse(Value(values,"_ProductBuId"),Invariant));
        command.Parameters.AddWithValue("brand",long.Parse(Value(values,"_BrandId"),Invariant));
        command.Parameters.AddWithValue("comm",commGroupId);
        command.Parameters.AddWithValue("department",Value(values,"_department"));
        command.Parameters.AddWithValue("actor",actor);
        return (long)(await command.ExecuteScalarAsync(token))!;
    }
}
