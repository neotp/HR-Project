using System.Globalization;
using System.Text.Json;
using HrProject.Api.Controllers;
using HrProject.Shared.Models;
using Npgsql;
using NpgsqlTypes;

namespace HrProject.Api.Services;

public sealed partial class DataImportService
{
    private static async Task<List<ImportChangeDto>> EmployeeChanges(NpgsqlConnection c,NpgsqlTransaction t,long? id,
        Dictionary<string,string> values,bool overwriteBlank,CancellationToken token)
    {
        var changes=new List<ImportChangeDto>();
        foreach(var group in EmployeeFields.GroupBy(f=>f.Table))
        {
            JsonElement? existing=null;
            if(id.HasValue)
            {
                await using var cmd=new NpgsqlCommand($"SELECT to_jsonb(item)::text FROM public.{group.Key} item WHERE employee_id=@id",c,t);
                cmd.Parameters.AddWithValue("id",id.Value);
                var json=(string?)await cmd.ExecuteScalarAsync(token);
                if(json is not null) existing=JsonSerializer.Deserialize<JsonElement>(json);
            }
            foreach(var field in group.Where(f=>values.ContainsKey(f.Key)))
            {
                var after=Value(values,field.Key);
                if(after.Length==0 && !overwriteBlank)continue;
                var before=existing.HasValue && existing.Value.TryGetProperty(field.Column,out var cell) && cell.ValueKind!=JsonValueKind.Null ? cell.ToString() : "";
                if(before!=after) changes.Add(new(field.Key,before,after));
            }
        }
        return changes;
    }

    internal static string Snapshot(ImportPreviewDto preview) => Hash(JsonSerializer.Serialize(new
    {
        rows=preview.Rows.Select(r=>new {r.RowNumber,r.Key,r.Action,values=r.Values.OrderBy(x=>x.Key).ToArray(),changes=r.Changes.OrderBy(x=>x.Field).ToArray()}),
        issues=preview.Issues.OrderBy(x=>x.RowNumber).ThenBy(x=>x.Field).ThenBy(x=>x.Message).ToArray(),
        preview.QuotaImpact,preview.SkipErrorRows,preview.ErrorRowsSkipped
    }));

    public async Task<ImportPreviewDto> Commit(Guid id,string actor,bool acceptWarnings,CancellationToken token)
    {
        await using var c=await dataSource.OpenConnectionAsync(token);
        await using var t=await c.BeginTransactionAsync(System.Data.IsolationLevel.Serializable,token);
        await using(var gate=new NpgsqlCommand("SELECT pg_advisory_xact_lock(1279411287,1)",c,t)) await gate.ExecuteNonQueryAsync(token);
        Payload payload;ImportPreviewDto previous;string status;DateTimeOffset created;
        await using(var cmd=new NpgsqlCommand("SELECT payload::text,preview::text,status,created_at FROM public.data_import_batches WHERE id=@id AND actor=@actor FOR UPDATE",c,t))
        {
            cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("actor",actor);
            await using var reader=await cmd.ExecuteReaderAsync(token);
            if(!await reader.ReadAsync(token))throw new InvalidDataException("ไม่พบพรีวิวของบัญชีนี้");
            payload=JsonSerializer.Deserialize<Payload>(reader.GetString(0))!;
            previous=JsonSerializer.Deserialize<ImportPreviewDto>(reader.GetString(1))!;
            status=reader.GetString(2);created=reader.GetFieldValue<DateTimeOffset>(3);
        }
        if(status=="COMPLETED")return previous;
        if(created<DateTimeOffset.UtcNow.AddHours(-2))throw new InvalidDataException("พรีวิวหมดอายุ กรุณาตรวจไฟล์ใหม่");
        var preview=await Evaluate(c,t,payload,id,token);
        if(!preview.CanCommit)throw new InvalidDataException("ข้อมูลมีข้อผิดพลาด กรุณาตรวจไฟล์ใหม่");
        if(Snapshot(preview)!=Snapshot(previous))throw new InvalidDataException("ข้อมูลในระบบเปลี่ยนหลังพรีวิว กรุณาตรวจไฟล์ใหม่ก่อนยืนยัน");
        if(preview.Issues.Any(i=>i.Severity=="WARNING") && !acceptWarnings)throw new InvalidDataException("กรุณาตรวจและยืนยันคำเตือนก่อนนำเข้า");
        var numbers=new Dictionary<string,(int Year,int Number,int Item)>();
        if (payload.Kind == "PRODUCT_TARGET" && payload.ProductMode == "REPLACE")
        {
            await using var clear = new NpgsqlCommand("""
                UPDATE public.employee_product_targets SET is_current=FALSE
                WHERE employee_id = ANY(@ids) AND is_current=TRUE
                """, c, t);
            clear.Parameters.AddWithValue("ids", preview.Rows.Select(row => long.Parse(Value(row.Values,"_employeeId"),Invariant)).Distinct().ToArray());
            await clear.ExecuteNonQueryAsync(token);
        }
        foreach(var row in preview.Rows.Where(r=>r.Action!="SKIP"))
        {
            long target;
            try
            {
                target = payload.Kind switch
                {
                    "EMPLOYEE" => await WriteEmployee(c,t,row,payload,actor,token),
                    "QUOTA" => await WriteQuota(c,t,row,actor,token),
                    "PRODUCT_TARGET" => await WriteProductTarget(c,t,row,payload,actor,token),
                    _ => await WriteLeave(c,t,row,payload,actor,numbers,token)
                };
            }
            catch(PostgresException ex) when(ex.SqlState is "23505" or "23514" or "23503" or "P0001" or "22023" or "22001")
            {
                // All changes, including quota movements and audit rows, roll back with this transaction.
                throw new InvalidDataException($"แถว {row.RowNumber}: บันทึกไม่สำเร็จ เนื่องจากข้อมูลซ้ำ/ความสัมพันธ์/กติกาโควต้า กรุณาตรวจไฟล์ใหม่ ({ex.SqlState})");
            }
            if(payload.Kind=="LEAVE")
            {
                await using var item=new NpgsqlCommand("""
                    INSERT INTO public.data_import_items(batch_id,row_number,kind,source_system,source_key,fingerprint,target_id)
                    VALUES(@batch,@row,'LEAVE',@system,@key,@hash,@target)
                    """,c,t);
                item.Parameters.AddWithValue("batch",id);item.Parameters.AddWithValue("row",row.RowNumber);
                item.Parameters.AddWithValue("system",payload.SourceSystem);item.Parameters.AddWithValue("key",Value(row.Values,"_sourceKey"));
                item.Parameters.AddWithValue("hash",Fingerprint(row.Values));item.Parameters.AddWithValue("target",target);
                await item.ExecuteNonQueryAsync(token);
            }
        }
        await using(var done=new NpgsqlCommand("UPDATE public.data_import_batches SET status='COMPLETED',committed_at=CURRENT_TIMESTAMP WHERE id=@id",c,t))
        {done.Parameters.AddWithValue("id",id);await done.ExecuteNonQueryAsync(token);}
        await t.CommitAsync(token);
        return preview;
    }

    private static async Task<long> WriteEmployee(NpgsqlConnection c,NpgsqlTransaction t,ImportResultRowDto row,Payload payload,string actor,CancellationToken token)
    {
        var v=row.Values;long id;
        if(row.Action=="INSERT")
        {
            await using var insert=new NpgsqlCommand("INSERT INTO public.employees(employee_code,source_system,source_row) VALUES(@code,'DATA_IMPORT',@row) RETURNING id",c,t);
            insert.Parameters.AddWithValue("code",Value(v,"EmployeeCode"));insert.Parameters.AddWithValue("row",row.RowNumber);
            id=(long)(await insert.ExecuteScalarAsync(token))!;
        }
        else id=long.Parse(Value(v,"_employeeId"),Invariant);
        foreach(var group in EmployeeFields.GroupBy(f=>f.Table))
        {
            var fields=group.Where(f=>row.Changes.Any(change=>change.Field==f.Key)).ToList();
            if(row.Action!="INSERT" && fields.Count==0)continue;
            await using var ensure=new NpgsqlCommand($"INSERT INTO public.{group.Key}(employee_id) VALUES(@id) ON CONFLICT(employee_id) DO NOTHING",c,t);
            ensure.Parameters.AddWithValue("id",id);await ensure.ExecuteNonQueryAsync(token);
            if(fields.Count==0)continue;
            var setters=new List<string>();
            await using var update=new NpgsqlCommand {Connection=c,Transaction=t};update.Parameters.AddWithValue("id",id);
            foreach(var f in fields)
            {
                setters.Add(f.Column+"=@"+f.Key);
                var value=Value(v,f.Key);
                if(f.Type=="date") update.Parameters.Add(new NpgsqlParameter(f.Key,NpgsqlDbType.Date){Value=value.Length==0?DBNull.Value:DateOnly.ParseExact(value,"yyyy-MM-dd",Invariant)});
                else update.Parameters.Add(new NpgsqlParameter(f.Key,NpgsqlDbType.Text){Value=value.Length==0?DBNull.Value:value});
                if(f.Key is "SupervisorCode" or "LeaveApproverCode")
                {
                    var column=f.Key=="SupervisorCode"?"supervisor_name":"leave_approver_name";
                    setters.Add(column+"=@"+f.Key+"Name");update.Parameters.AddWithValue(f.Key+"Name",Value(v,"_"+f.Key+"Name"));
                }
                if(f.Key is "FullNameTh" or "FullNameEn")
                {
                    var parts=value.Split(' ',2,StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
                    var language=f.Key=="FullNameTh"?"th":"en";
                    setters.Add($"first_name_{language}=@first_{language}");setters.Add($"last_name_{language}=@last_{language}");
                    update.Parameters.AddWithValue("first_"+language,parts.FirstOrDefault()??"");update.Parameters.AddWithValue("last_"+language,parts.Length>1?parts[1]:"");
                }
            }
            update.CommandText=$"UPDATE public.{group.Key} SET {string.Join(',',setters)},updated_at=CURRENT_TIMESTAMP WHERE employee_id=@id";
            await update.ExecuteNonQueryAsync(token);
        }
        if(row.Action=="INSERT")
        {
            foreach(var table in new[]{"employee_family_info","employee_accounting_info"})
            {await using var empty=new NpgsqlCommand($"INSERT INTO public.{table}(employee_id) VALUES(@id) ON CONFLICT DO NOTHING",c,t);empty.Parameters.AddWithValue("id",id);await empty.ExecuteNonQueryAsync(token);}
            var start=DateOnly.ParseExact(Value(v,"StartDate"),"yyyy-MM-dd",Invariant);
            var year=TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTimeOffset.UtcNow,OperatingSystem.IsWindows()?"SE Asia Standard Time":"Asia/Bangkok").Year;
            await InitialLeaveQuotaService.CreateForNewEmployee(c,t,Value(v,"EmployeeCode"),start.Year<year?new DateOnly(year,1,1):start,actor,actor,token,"DATA_IMPORT");
        }
        await using var activity=new NpgsqlCommand("""
            INSERT INTO public.employee_activity_history(employee_id,action_key,details_text,changes_json,action_by,action_by_name)
            VALUES(@id,'DATA_IMPORT',@detail,CAST(@changes AS jsonb),@actor,@actor)
            """,c,t);
        activity.Parameters.AddWithValue("id",id);activity.Parameters.AddWithValue("detail",$"นำเข้าข้อมูล {payload.SourceSystem} แถว {row.RowNumber} ({row.Action})");
        activity.Parameters.AddWithValue("changes",JsonSerializer.Serialize(row.Changes.Select(x=>new EmployeeFieldChangeDto(x.Field,x.Field,x.Before,x.After))));
        activity.Parameters.AddWithValue("actor",actor);await activity.ExecuteNonQueryAsync(token);
        return id;
    }

    private static async Task<long> WriteLeave(NpgsqlConnection c,NpgsqlTransaction t,ImportResultRowDto row,Payload payload,string actor,
        Dictionary<string,(int Year,int Number,int Item)> numbers,CancellationToken token)
    {
        var v=row.Values;var created=DateTimeOffset.Parse(Value(v,"CreatedDate"),Invariant);
        var reference=Value(v,"EmployeeCode")+"|"+(Value(v,"SourceReference").Length>0?Value(v,"SourceReference"):Value(v,"CreatedDate"));
        if(!numbers.TryGetValue(reference,out var number)) number=(created.Year+543,
            await LeaveDocumentsController.ReserveNextDocumentGroupNumber(c,t,created.Year+543,token),0);
        number.Item++;numbers[reference]=number;
        var documentNo=LeaveDocumentsController.FormatDocumentNumber(number.Year,number.Number,number.Item);
        await using var cmd=new NpgsqlCommand("""
            INSERT INTO public.leave_documents(document_no,creator_employee_id,creator_name,creator_department,
                approver_employee_id,approver_name,leave_type_id,leave_kind,leave_date,start_time,leave_hours,
                leave_reason,status,created_at,updated_at,approved_at,has_medical_certificate,quota_exempt)
            SELECT @number,e.employee_code,COALESCE(b.full_name_th,b.full_name_en,''),COALESCE(company.department,''),
                @approver,@approverName,@type,@kind,@date,@time,@hours,@reason,@status,@created,@created,@approved,@certificate,@quotaExempt
            FROM public.employees e LEFT JOIN public.employee_basic_info b ON b.employee_id=e.id
            LEFT JOIN public.employee_company_info company ON company.employee_id=e.id
            WHERE e.id=@employee RETURNING id
            """,c,t);
        cmd.Parameters.AddWithValue("number",documentNo);cmd.Parameters.AddWithValue("employee",long.Parse(Value(v,"_employeeId"),Invariant));
        cmd.Parameters.AddWithValue("quotaExempt",payload.LeaveHistoryOnly);
        cmd.Parameters.Add(new NpgsqlParameter("approver",NpgsqlDbType.Text){Value=Value(v,"ApproverCode").Length>0?Value(v,"ApproverCode"):DBNull.Value});
        cmd.Parameters.AddWithValue("approverName",Value(v,"ApproverName"));cmd.Parameters.AddWithValue("type",long.Parse(Value(v,"_typeId"),Invariant));
        cmd.Parameters.AddWithValue("kind",Value(v,"LeaveKind"));cmd.Parameters.AddWithValue("date",DateOnly.ParseExact(Value(v,"LeaveDate"),"yyyy-MM-dd",Invariant));
        cmd.Parameters.AddWithValue("time",TimeOnly.Parse(Value(v,"StartTime"),Invariant));cmd.Parameters.AddWithValue("hours",decimal.Parse(Value(v,"LeaveHours"),Invariant));
        cmd.Parameters.AddWithValue("reason",Value(v,"Reason"));cmd.Parameters.AddWithValue("status",Value(v,"Status"));cmd.Parameters.AddWithValue("created",created.ToUniversalTime());
        cmd.Parameters.Add(new NpgsqlParameter("approved",NpgsqlDbType.TimestampTz){Value=TryTimestamp(Value(v,"ApprovedDate"),out var approved)?approved.ToUniversalTime():DBNull.Value});
        cmd.Parameters.Add(new NpgsqlParameter("certificate",NpgsqlDbType.Boolean){Value=Value(v,"LeaveType")=="SICK"&&bool.TryParse(Value(v,"HasMedicalCertificate"),out var certificate)?certificate:DBNull.Value});
        var id=(long)(await cmd.ExecuteScalarAsync(token))!;
        await LeaveDocumentsController.ApplyDefaultBonusDeduction(c,t,id,true,token);
        await using var history=new NpgsqlCommand("""
            INSERT INTO public.leave_document_history(leave_document_id,action,details_text,action_by,action_by_name)
            VALUES(@id,'DATA_IMPORT',@details,@actor,@actor)
            """,c,t);
        history.Parameters.AddWithValue("id",id);history.Parameters.AddWithValue("actor",actor);
        var quotaNote = payload.LeaveHistoryOnly ? "โหมดประวัติอย่างเดียว ไม่คิดโควต้า; " : "";
        history.Parameters.AddWithValue("details",$"นำเข้าประวัติจาก {payload.SourceSystem} แถว {row.RowNumber}; ต้นทาง: {reference}; {quotaNote}" +
            $"หมายเหตุหัวหน้า: {Value(v,"BossComment")}; ประวัติแก้ไข: {Value(v,"RevisedDate")} {Value(v,"RevisedBy")}");
        await history.ExecuteNonQueryAsync(token);
        // No mail, comment notifications or Outlook synchronization is queued for imported history.
        return id;
    }
}
