using System.Globalization;
using System.Text.Json;
using HrProject.Shared.Models;
using Npgsql;

namespace HrProject.Api.Services;

public sealed partial class DataImportService
{
    private sealed record ExistingQuota(long Id, decimal Total, decimal Opening, string Notes, string Status);
    private sealed record QuotaUsage(decimal Hours, string Snapshot);

    private static async Task<ImportPreviewDto> EvaluateQuotas(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Payload payload,
        Guid batchId, CancellationToken token)
    {
        var people = new List<(long Id, string Code, string Name)>();
        await using (var command = new NpgsqlCommand("""
            SELECT e.id,e.employee_code,COALESCE(NULLIF(b.full_name_th,''),b.full_name_en,'')
            FROM public.employees e LEFT JOIN public.employee_basic_info b ON b.employee_id=e.id
            ORDER BY e.id
            """,connection,transaction))
        {
            await using var reader = await command.ExecuteReaderAsync(token);
            while(await reader.ReadAsync(token))
                people.Add((reader.GetInt64(0),reader.GetString(1),reader.GetString(2)));
        }
        var types = new Dictionary<string,long>();
        await using (var command = new NpgsqlCommand("""
            SELECT code,id FROM public.leave_types WHERE is_active AND code IN ('SICK','VACATION','PERSONAL')
            """,connection,transaction))
        {
            await using var reader = await command.ExecuteReaderAsync(token);
            while(await reader.ReadAsync(token)) types.Add(reader.GetString(0),reader.GetInt64(1));
        }
        var existing = new Dictionary<(string Code,long Type,int Year),ExistingQuota>();
        await using (var command = new NpgsqlCommand("""
            SELECT employee_id,leave_type_id,quota_year,id,quota_hours,opening_used_hours,COALESCE(notes,''),quota_status
            FROM public.leave_quotas
            """,connection,transaction))
        {
            await using var reader = await command.ExecuteReaderAsync(token);
            while(await reader.ReadAsync(token))
                existing.Add((reader.GetString(0),reader.GetInt64(1),reader.GetInt16(2)),
                    new(reader.GetInt64(3),reader.GetDecimal(4),reader.GetDecimal(5),reader.GetString(6),reader.GetString(7)));
        }
        var usage = new Dictionary<(string Code,long Type,int Year),QuotaUsage>();
        await using (var command = new NpgsqlCommand("""
            SELECT employee_id,leave_type_id,year,SUM(allocated_hours),
                   string_agg(id::text||':'||allocated_hours::text,',' ORDER BY id)
            FROM public.leave_document_quota_allocations a
            CROSS JOIN LATERAL (SELECT DISTINCT unnest(ARRAY[a.source_quota_year,a.leave_year]) AS year) years
            WHERE released_at IS NULL
            GROUP BY employee_id,leave_type_id,year
            """,connection,transaction))
        {
            await using var reader = await command.ExecuteReaderAsync(token);
            while(await reader.ReadAsync(token))
                usage.Add((reader.GetString(0),reader.GetInt64(1),reader.GetInt16(2)),
                    new(reader.GetDecimal(3),reader.GetString(4)));
        }
        var issues = new List<ImportIssueDto>();
        var results = new List<ImportResultRowDto>();
        var seen = new HashSet<(string,int)>();
        var thisYear = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(
            DateTimeOffset.UtcNow,OperatingSystem.IsWindows()?"SE Asia Standard Time":"Asia/Bangkok").Year;
        foreach (var source in payload.Rows)
        {
            void Issue(string field,string message) => issues.Add(new(source.RowNumber,field,
                payload.Columns.GetValueOrDefault(field,""),Value(source.Cells,field),"ERROR",message));
            var code = EmployeeCodeFormat.NormalizeNew(Value(source.Cells,"EmployeeCode"));
            var matches = people.Where(person => EmployeeCodeFormat.Display(person.Code)==code).ToList();
            var validEmployee = EmployeeCodeFormat.IsValid(code) && matches.Count==1;
            if (!validEmployee) Issue("EmployeeCode","ไม่พบรหัสพนักงานที่ตรงกันเพียงคนเดียว");
            var validYear = int.TryParse(Value(source.Cells,"QuotaYear"),out var year) && year>=2000 && year<=thisYear;
            if (!validYear) Issue("QuotaYear","ปีโควต้าต้องเป็น ค.ศ. ตั้งแต่ 2000 ถึงปีปัจจุบัน");
            if (!seen.Add((code,year))) Issue("EmployeeCode","รหัสพนักงานและปีโควต้าซ้ำในไฟล์");
            foreach (var (prefix,typeCode,label) in new[] {
                ("Sick","SICK","ลาป่วย"),("Vacation","VACATION","พักร้อน"),("Personal","PERSONAL","ลากิจ/ไม่รับเงินเดือน") })
            {
                var values = new Dictionary<string,string> {
                    ["EmployeeCode"]=code,["EmployeeName"]=Value(source.Cells,"EmployeeName"),
                    ["QuotaYear"]=year.ToString(Invariant),["LeaveType"]=label,
                    ["SourceReference"]=Value(source.Cells,"SourceReference")
                };
                bool Hours(string suffix,out decimal amount)
                {
                    var field=prefix+suffix;
                    var valid=decimal.TryParse(Value(source.Cells,field),NumberStyles.AllowDecimalPoint,
                        Invariant,out amount) && amount>=0 && amount<=999999.99m &&
                        decimal.Round(amount,2)==amount;
                    if (!valid) Issue(field,"ระบุชั่วโมงตั้งแต่ 0 และทศนิยมไม่เกิน 2 ตำแหน่ง");
                    values[suffix]=amount.ToString(Invariant);
                    return valid;
                }
                var validAmounts=Hours("Total",out var total);
                validAmounts=Hours("Used",out var used) && validAmounts;
                validAmounts=Hours("Remaining",out var remaining) && validAmounts;
                if (validAmounts && total-used!=remaining) Issue(prefix+"Remaining","ยอดทั้งหมด − ยอดใช้ไม่ตรงยอดคงเหลือ");
                if (!types.TryGetValue(typeCode,out var typeId)) Issue(prefix+"Total","ไม่พบประเภทลาที่เปิดใช้งาน");
                var action="INSERT";
                var changes=new List<ImportChangeDto>();
                if (validEmployee && validYear && typeId>0)
                {
                    var person=matches[0];
                    values["EmployeeCode"]=person.Code;
                    values["_employeeId"]=person.Id.ToString(Invariant);
                    values["_employeeName"]=person.Name;
                    values["_typeId"]=typeId.ToString(Invariant);
                    var key=(person.Code,typeId,year);
                    var documentUsage=usage.GetValueOrDefault(key) ?? new QuotaUsage(0,"");
                    values["_documentUsage"]=documentUsage.Snapshot;
                    values["DocumentUsed"]=documentUsage.Hours.ToString(Invariant);
                    var opening=used-documentUsage.Hours;
                    values["OpeningUsed"]=opening.ToString(Invariant);
                    if (validAmounts && opening<0)
                        Issue(prefix+"Used",$"{label}: ใบลาที่หักอยู่ใน HR ใช้ {documentUsage.Hours:0.##} ชม. มากกว่ายอดใช้ในไฟล์ ต้องตรวจรายการที่รวมในยอดก่อน");
                    var old=existing.GetValueOrDefault(key);
                    values["_previousQuota"]=JsonSerializer.Serialize(old);
                    action=old is null?"INSERT":"UPDATE";
                    if (old?.Total!=total) changes.Add(new("Total",old?.Total.ToString(Invariant)??"",total.ToString(Invariant)));
                    if (old?.Opening!=opening) changes.Add(new("OpeningUsed",old?.Opening.ToString(Invariant)??"",opening.ToString(Invariant)));
                    if (old is not null && changes.Count==0 && old.Status=="FINALIZED") action="SKIP";
                }
                results.Add(new(source.RowNumber,$"{code} / {label} / {year}",action,values,changes));
            }
        }
        return new(batchId,results.Count,results.Count(row=>row.Action=="INSERT"),
            results.Count(row=>row.Action=="UPDATE"),results.Count(row=>row.Action=="SKIP"),issues,results,[]);
    }

    private static async Task<long> WriteQuota(
        NpgsqlConnection connection,NpgsqlTransaction transaction,ImportResultRowDto row,string actor,CancellationToken token)
    {
        var values=row.Values;
        var total=decimal.Parse(Value(values,"Total"),Invariant);
        var opening=decimal.Parse(Value(values,"OpeningUsed"),Invariant);
        await using var command=new NpgsqlCommand("""
            INSERT INTO public.leave_quotas
                (employee_id,leave_type_id,quota_year,quota_hours,opening_used_hours,used_hours,
                 new_entitlement_hours,carried_forward_hours,annual_excess_hours,quota_status,finalized_at,
                 notes,created_by,created_by_name,updated_by,updated_by_name)
            VALUES(@code,@type,@year,@total,@opening,@used,@total,0,0,'FINALIZED',CURRENT_TIMESTAMP,
                   @notes,@actor,@actor,@actor,@actor)
            ON CONFLICT(employee_id,leave_type_id,quota_year) DO UPDATE
            SET quota_hours=EXCLUDED.quota_hours,opening_used_hours=EXCLUDED.opening_used_hours,
                used_hours=EXCLUDED.used_hours,new_entitlement_hours=EXCLUDED.new_entitlement_hours,
                carried_forward_hours=0,annual_excess_hours=0,quota_status='FINALIZED',
                finalized_at=COALESCE(leave_quotas.finalized_at,CURRENT_TIMESTAMP),
                updated_by=@actor,updated_by_name=@actor,updated_at=CURRENT_TIMESTAMP
            RETURNING id
            """,connection,transaction);
        command.Parameters.AddWithValue("code",Value(values,"EmployeeCode"));
        command.Parameters.AddWithValue("type",long.Parse(Value(values,"_typeId"),Invariant));
        command.Parameters.AddWithValue("year",int.Parse(Value(values,"QuotaYear"),Invariant));
        command.Parameters.AddWithValue("total",total);
        command.Parameters.AddWithValue("opening",opening);
        command.Parameters.AddWithValue("used",decimal.Parse(Value(values,"Used"),Invariant));
        command.Parameters.AddWithValue("notes","ยอดตั้งต้นจากไฟล์สรุปโควต้า");
        command.Parameters.AddWithValue("actor",actor);
        var id=(long)(await command.ExecuteScalarAsync(token))!;
        await using var history=new NpgsqlCommand("""
            INSERT INTO public.leave_quota_history(leave_quota_id,action,details_text,before_data,after_data,action_by,action_by_name)
            VALUES(@id,@action,@details,CAST(@before AS jsonb),CAST(@after AS jsonb),@actor,@actor)
            """,connection,transaction);
        history.Parameters.AddWithValue("id",id);
        history.Parameters.AddWithValue("action",row.Action=="INSERT"?"CREATE":"UPDATE");
        history.Parameters.AddWithValue("details",$"นำเข้าโควต้าจากแถว {row.RowNumber}; ยอดคงเหลือ {Value(values,"Remaining")} ชม.");
        history.Parameters.AddWithValue("before",Value(values,"_previousQuota"));
        history.Parameters.AddWithValue("after",JsonSerializer.Serialize(values.Where(item=>!item.Key.StartsWith('_')).ToDictionary(item=>item.Key,item=>item.Value)));
        history.Parameters.AddWithValue("actor",actor);
        await history.ExecuteNonQueryAsync(token);
        return id;
    }
}
