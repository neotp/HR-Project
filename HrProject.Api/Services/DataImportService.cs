using System.Globalization;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HrProject.Shared.Models;
using Npgsql;

namespace HrProject.Api.Services;

public sealed partial class DataImportService(NpgsqlDataSource dataSource)
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    internal sealed record EmployeeField(string Key, string Label, string Table, string Column, int Max = 200, string Type = "text");
    internal static readonly EmployeeField[] EmployeeFields =
    [
        new("FullNameTh","ชื่อ-นามสกุล (ไทย)","employee_basic_info","full_name_th",300),
        new("FullNameEn","ชื่อ-นามสกุล (อังกฤษ)","employee_basic_info","full_name_en",300),
        new("Title","คำนำหน้าชื่อ","employee_basic_info","title",30),
        new("Nickname","ชื่อเล่น","employee_basic_info","nickname",100),
        new("Email1","Email1 (Microsoft Login)","employee_basic_info","email_address",320,"email"),
        new("PersonalMobile","มือถือส่วนตัว","employee_basic_info","personal_mobile",50),
        new("Email2","Email","employee_company_info","email2",320,"email"),
        new("Company","บริษัท","employee_company_info","company_name",300),
        new("BusinessUnit","Business Unit","employee_company_info","business_unit"),
        new("Department","แผนก","employee_company_info","department"),
        new("Position","ตำแหน่ง","employee_company_info","position_name"),
        new("InternalExtension","Ext","employee_company_info","internal_extension",30),
        new("EmploymentType","ประเภทพนักงาน","employee_company_info","employment_type",100),
        new("WorkLocation","สถานที่ทำงาน","employee_company_info","work_location",300),
        new("StartDate","วันที่เริ่มงาน","employee_company_info","start_date",200,"date"),
        new("SupervisorCode","รหัสหัวหน้า","employee_company_info","supervisor_employee_id",50,"employee"),
        new("LeaveApproverCode","รหัสผู้อนุมัติลา","employee_company_info","leave_approver_employee_id",50,"employee"),
        new("NationalId","เลขบัตรประชาชน","employee_personal_info","national_id",30),
        new("BirthDate","วันเกิด","employee_personal_info","birth_date",200,"date"),
        new("CurrentAddress","ที่อยู่ปัจจุบัน","employee_personal_info","current_address",4000),
        new("Province","จังหวัด","employee_personal_info","residence_province",150),
        new("District","อำเภอ/เขต","employee_personal_info","residence_district",150),
        new("Subdistrict","ตำบล/แขวง","employee_personal_info","residence_subdistrict",150),
        new("PostalCode","รหัสไปรษณีย์","employee_personal_info","residence_postal_code",20)
    ];
    public static IReadOnlyList<ImportCatalogDto> Catalog =>
    [
        new("EMPLOYEE","Employee", [new("EmployeeCode","รหัสพนักงาน",true,"ตัวเลข 1–6 หลัก ระบบเติมศูนย์ให้ครบ 6 หลัก"),
            ..EmployeeFields.Select(f => new ImportFieldDto(f.Key,f.Label,false,f.Type == "date" ? "yyyy-MM-dd หรือ dd/MM/yyyy (ค.ศ.)" : f.Type))]),
        new("QUOTA","โควต้าวันลา", [
            new("EmployeeCode","รหัสพนักงาน",true,"เติมศูนย์ให้ครบ 6 หลักก่อนจับคู่"),
            new("EmployeeName","ชื่อพนักงาน",false,"ใช้แสดงผลประกอบ"),
            new("QuotaYear","ปีโควต้า",true,"ปี ค.ศ."),
            new("SickTotal","ลาป่วยทั้งหมด (ชม.)",true,"ชั่วโมง"),
            new("SickUsed","ลาป่วยใช้แล้ว (ชม.)",true,"ชั่วโมง"),
            new("SickRemaining","ลาป่วยเหลือ (ชม.)",true,"ชั่วโมง"),
            new("VacationTotal","พักร้อนทั้งหมด (ชม.)",true,"ชั่วโมง"),
            new("VacationUsed","พักร้อนใช้แล้ว (ชม.)",true,"ชั่วโมง"),
            new("VacationRemaining","พักร้อนเหลือ (ชม.)",true,"ชั่วโมง"),
            new("PersonalTotal","ลากิจทั้งหมด (ชม.)",true,"ชั่วโมง"),
            new("PersonalUsed","ลาไม่รับเงินเดือนใช้แล้ว (ชม.)",true,"ชั่วโมง"),
            new("PersonalRemaining","ลากิจเหลือ (ชม.)",true,"ชั่วโมง"),
            new("SourceReference","รหัสต้นทาง",false,"UNID")]),
        new("PRODUCT_TARGET","Brand / Comm.grp", [
            new("EmployeeCode","รหัสพนักงาน",true,"Code"),
            new("ProductBu","Product BU",true,"BU"),
            new("Brand","Brand",true,"Brand"),
            new("CommGroup","Comm.grp",true,"Commgrp Target"),
            new("CommGroupTargetKey","Commgrp Target Key",false,"รหัสต้นทางของ Comm.grp ไม่เกิน 200 ตัวอักษร")]),
        new("LEAVE","Leave", [
            new("EmployeeCode","รหัสพนักงาน",true,"ตัวเลข 1–6 หลัก"),
            new("CreatedDate","วันที่สร้าง",true,"yyyy-MM-dd HH:mm:ss หรือ dd/MM/yyyy HH:mm:ss (เวลาไทย)"),
            new("SourceReference","รหัสคำขอต้นทาง",false,"ถ้าไม่มี ใช้รหัสพนักงาน + วันที่สร้าง"),
            new("LineNo","ลำดับรายการต้นทาง",false,"ลำดับภายในคำขอ"),
            new("LeaveType","ประเภทการลา",true,"1=ลาป่วย, 2=ลาพักร้อน/ลากิจรับเงิน, 3=ลาไม่รับเงินเดือน, 4=ลาคลอดผู้ชาย, 5=ลาคลอดผู้หญิง, 6=บวช หรือรหัส/ชื่อในระบบ"),
            new("LeaveKind","ชนิดการลา",true,"ADVANCE / RETROACTIVE หรือ 1 / 2"),
            new("LeaveDate","วันที่ลา",true,"yyyy-MM-dd หรือ dd/MM/yyyy (ค.ศ.)"),
            new("StartTime","เวลาเริ่มลา",true,"HH:mm หรือ HH:mm:ss"),
            new("LeaveHours","ชั่วโมงลารายวัน",true,"มากกว่า 0 ถึง 24; ห้ามใช้ยอดรวมทั้งคำขอ"),
            new("Reason","เหตุผลการลา",true,"ข้อความ"),
            new("Status","สถานะ",true,"นำเข้า Approved และข้าม Cancel / Cancelled"),
            new("ApproverCode","รหัสผู้อนุมัติ",false,"รหัสพนักงาน"),
            new("ApproverName","ชื่อผู้อนุมัติ",false,"ค้นหารหัสจากชื่อที่ตรงกันเพียงคนเดียว"),
            new("ApprovedDate","วันเวลาอนุมัติจริง",false,"เว้นได้เมื่อไม่ทราบ"),
            new("HasMedicalCertificate","มีใบรับรองแพทย์",false,"1 / true = มี, 2 / false = ไม่มี, ว่าง = ไม่ทราบ"),
            new("BossComment","หมายเหตุหัวหน้า",false,"เก็บในประวัติการนำเข้า"),
            new("RevisedDate","วันเวลาแก้ไขต้นทาง",false,"เก็บข้อความเดิมในประวัติ"),
            new("RevisedBy","ผู้แก้ไขต้นทาง",false,"เก็บข้อความเดิมในประวัติ")])
    ];

    internal sealed record Payload(string Kind, string SourceSystem, string Mode, bool OverwriteBlank,
        Dictionary<string,string> Columns, List<ImportSourceRow> Rows, bool LeaveHistoryOnly = false,
        string ProductPeriod = "", string ProductMode = "", bool SkipErrorRows = false);
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static string Fingerprint(Dictionary<string,string> values) => Hash(JsonSerializer.Serialize(
        values.Where(kv => !kv.Key.StartsWith('_')).OrderBy(kv => kv.Key).ToArray()));
    private static string Value(Dictionary<string,string> values, string key) => values.GetValueOrDefault(key, "");

    // Legacy workbook codes are not database IDs. UNPAID is maternity in this system.
    internal static string NormalizeImportedLeaveType(string value) => value.Trim() switch
    {
        "1" => "SICK",
        "2" or "ลาพักร้อน" or "ลาพักร้อน/ลากิจรับเงิน" => "VACATION",
        "3" => "PERSONAL",
        "4" => "PATERNITY",
        "5" => "UNPAID",
        "6" => "ORDINATION",
        var other => other
    };

    public async Task<ImportPreviewDto> Preview(ImportPreviewRequest request, string actor, CancellationToken token)
    {
        var catalog = Catalog.FirstOrDefault(c => c.Kind == request.Kind) ?? throw new InvalidDataException("ประเภทข้อมูลไม่ถูกต้อง");
        if (request.SkipErrorRows && request.Kind is not ("LEAVE" or "QUOTA"))
            throw new InvalidDataException("การข้ามแถวที่ผิดพลาดรองรับเฉพาะการลาและโควต้าวันลา");
        if (request.Kind == "PRODUCT_TARGET")
        {
            if (string.IsNullOrWhiteSpace(request.ProductPeriod) || request.ProductPeriod.Trim().Length > 20)
                throw new InvalidDataException("กรุณาระบุรอบข้อมูลไม่เกิน 20 ตัวอักษร เช่น 2026Q3");
            if (request.ProductMode is not ("ADD" or "REPLACE"))
                throw new InvalidDataException("กรุณาเลือกวิธีนำเข้า Brand / Comm.grp");
        }
        if (Path.GetFileName(request.FileName).Length > 255) throw new InvalidDataException("ชื่อไฟล์ต้องไม่เกิน 255 ตัวอักษร");
        if (request.EmployeeMode is not ("UPDATE" or "INSERT" or "UPSERT")) throw new InvalidDataException("โหมด Employee ไม่ถูกต้อง");
        if (string.IsNullOrWhiteSpace(request.SourceSystem) || request.SourceSystem.Length > 100)
            throw new InvalidDataException("กรุณาระบุชื่อต้นทางไม่เกิน 100 ตัวอักษร");
        var sheet = DataImportWorkbook.Read(request.FileName, request.ContentBase64).FirstOrDefault(s => s.Name == request.SheetName)
            ?? throw new InvalidDataException("ไม่พบชีตที่เลือก");
        var header = sheet.Rows.FirstOrDefault(r => r.RowNumber == request.HeaderRow)
            ?? throw new InvalidDataException("ไม่พบแถวหัวตาราง");
        if (catalog.Fields.Any(f => f.Required && string.IsNullOrWhiteSpace(request.Columns.GetValueOrDefault(f.Key))))
            throw new InvalidDataException("กรุณาเลือกคอลัมน์ที่จำเป็นให้ครบ");
        var columns = request.Columns.Where(c => catalog.Fields.Any(f => f.Key == c.Key) && c.Value.Length > 0)
            .ToDictionary(c => c.Key,c => c.Value);
        foreach (var col in columns.Values)
            if (!header.Cells.TryGetValue(col,out var label) || string.IsNullOrWhiteSpace(label))
                throw new InvalidDataException($"ไม่พบคอลัมน์ {col} ในแถวหัวตาราง");
        if (request.ValueMappings is not null && (request.ValueMappings.Count > 20 || request.ValueMappings.Any(m => m.Value.Count > 100)))
            throw new InvalidDataException("กำหนดการแปลงค่ามากเกินจำนวนที่รองรับ");
        var rows = sheet.Rows.Where(r => r.RowNumber > request.HeaderRow).Select(row =>
        {
            var values = columns.ToDictionary(c => c.Key,c => row.Cells.GetValueOrDefault(c.Value, ""));
            foreach (var (field, value) in values.ToArray())
                if (request.ValueMappings?.TryGetValue(field,out var mappings) == true && mappings.TryGetValue(value,out var replacement))
                    values[field] = replacement.Trim();
            return new ImportSourceRow(row.RowNumber,values);
        }).Where(r => r.Cells.Values.Any(v => !string.IsNullOrWhiteSpace(v))).ToList();
        if (rows.Count is 0 or > 10000) throw new InvalidDataException("ต้องมีข้อมูล 1–10,000 แถว");
        var payload = new Payload(request.Kind,request.SourceSystem.Trim(),request.EmployeeMode,request.OverwriteBlank,columns,rows,
            request.Kind == "LEAVE" && request.LeaveHistoryOnly, request.ProductPeriod?.Trim() ?? "", request.ProductMode, request.SkipErrorRows);
        var id = Guid.NewGuid();
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead,token);
        var preview = await Evaluate(connection,transaction,payload,id,token);
        // Store only the mapped values and preview, never the original workbook or unmapped columns.
        await using var save = new NpgsqlCommand("""
            INSERT INTO public.data_import_batches(id,kind,file_name,sheet_name,actor,payload,preview)
            VALUES(@id,@kind,@file,@sheet,@actor,CAST(@payload AS jsonb),CAST(@preview AS jsonb))
            """,connection,transaction);
        save.Parameters.AddWithValue("id",id); save.Parameters.AddWithValue("kind",request.Kind);
        save.Parameters.AddWithValue("file",Path.GetFileName(request.FileName)); save.Parameters.AddWithValue("sheet",request.SheetName);
        save.Parameters.AddWithValue("actor",actor); save.Parameters.AddWithValue("payload",JsonSerializer.Serialize(payload));
        save.Parameters.AddWithValue("preview",JsonSerializer.Serialize(preview));
        await save.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
        return preview;
    }

    private async Task<ImportPreviewDto> Evaluate(NpgsqlConnection c, NpgsqlTransaction t, Payload payload, Guid batchId, CancellationToken token)
        => await EvaluateWithErrorSkipping(payload, p => EvaluateCore(c,t,p,batchId,token));

    internal static async Task<ImportPreviewDto> EvaluateWithErrorSkipping(Payload payload, Func<Payload,Task<ImportPreviewDto>> evaluate)
    {
        var initial=await evaluate(payload);
        if (!payload.SkipErrorRows || payload.Kind is not ("LEAVE" or "QUOTA")) return initial;
        var errorRows=initial.Issues.Where(issue=>issue.Severity=="ERROR").Select(issue=>issue.RowNumber).ToHashSet();
        var skipped=initial.Rows.Where(row=>errorRows.Contains(row.RowNumber)).Select(row=>row with {
            Action="SKIP",Changes=[],Values=new Dictionary<string,string>(row.Values) { ["_skipReason"]="ข้ามทั้งแถว Excel เนื่องจากมีข้อผิดพลาด" }
        }).ToList();
        var valid=errorRows.Count==0 ? initial : await evaluate(payload with { Rows=payload.Rows.Where(row=>!errorRows.Contains(row.RowNumber)).ToList() });
        var rows=valid.Rows.Concat(skipped).OrderBy(row=>row.RowNumber).ToList();
        var issues=initial.Issues.Where(issue=>errorRows.Contains(issue.RowNumber)).Concat(valid.Issues).Distinct().ToList();
        return valid with { Total=rows.Count,Rows=rows,Issues=issues,Skipped=valid.Skipped+skipped.Count,
            SkipErrorRows=true,ErrorRowsSkipped=skipped.Select(row=>row.RowNumber).Distinct().Count() };
    }

    private async Task<ImportPreviewDto> EvaluateCore(NpgsqlConnection c, NpgsqlTransaction t, Payload payload, Guid batchId, CancellationToken token)
    {
        if (payload.Kind == "QUOTA")
            return await EvaluateQuotas(c, t, payload, batchId, token);
        if (payload.Kind == "PRODUCT_TARGET")
            return await EvaluateProductTargets(c, t, payload, batchId, token);
        var issues = new List<ImportIssueDto>(); var results = new List<ImportResultRowDto>();
        var catalog = Catalog.First(x => x.Kind == payload.Kind);
        void Issue(int row,string field,string value,string message,bool warning=false) => issues.Add(new(
            row,field,payload.Columns.GetValueOrDefault(field,""),value,warning ? "WARNING" : "ERROR",message));
        var people = new List<Person>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT e.id,e.employee_code,COALESCE(b.full_name_th,''),COALESCE(b.full_name_en,''),COALESCE(co.department,''),
                   COALESCE(b.email_address,'') FROM public.employees e
            LEFT JOIN public.employee_basic_info b ON b.employee_id=e.id
            LEFT JOIN public.employee_company_info co ON co.employee_id=e.id ORDER BY e.id
            """,c,t))
        {
            await using var reader = await cmd.ExecuteReaderAsync(token);
            while(await reader.ReadAsync(token)) people.Add(new(reader.GetInt64(0),reader.GetString(1),reader.GetString(2),reader.GetString(3),reader.GetString(4),reader.GetString(5)));
        }
        var types = new List<(long Id,string Code,string Name)>();
        await using (var cmd = new NpgsqlCommand("SELECT id,code,name_th FROM public.leave_types WHERE is_active=TRUE ORDER BY id",c,t))
        {
            await using var reader = await cmd.ExecuteReaderAsync(token);
            while(await reader.ReadAsync(token)) types.Add((reader.GetInt64(0),reader.GetString(1),reader.GetString(2)));
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var masters = new Dictionary<string,HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        if(payload.Kind=="EMPLOYEE")
        {
            await using var master=new NpgsqlCommand("SELECT category_code,name_th FROM public.system_master_items WHERE is_active=TRUE",c,t);
            await using var reader=await master.ExecuteReaderAsync(token);
            while(await reader.ReadAsync(token))
            {
                var category=reader.GetString(0);
                if(!masters.TryGetValue(category,out var names))masters[category]=names=new(StringComparer.OrdinalIgnoreCase);
                names.Add(reader.GetString(1));
            }
        }
        var naturalSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var emailsSeen = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        var quotas = new Dictionary<(string Code,long Type,int Year),(decimal Hours,string Name)>();
        foreach (var source in payload.Rows)
        {
            var v = new Dictionary<string,string>(source.Cells); var row = source.RowNumber;
            var code = EmployeeCodeFormat.NormalizeNew(Value(v,"EmployeeCode"));
            if (payload.Kind == "LEAVE")
            {
                v["Status"] = Value(v,"Status").ToUpperInvariant() switch
                {
                    "APPROVED" or "อนุมัติ" => "APPROVED",
                    "CANCEL" or "CANCELLED" or "ยกเลิก" => "CANCELLED",
                    var status => status
                };
                if (v["Status"] == "CANCELLED")
                {
                    results.Add(new(row,code,"SKIP",v,[]));
                    continue;
                }
            }
            foreach (var field in catalog.Fields.Where(f => f.Required))
                if (string.IsNullOrWhiteSpace(Value(v,field.Key))) Issue(row,field.Key,"","จำเป็นต้องระบุค่า");
            foreach (var kv in v)
                if (kv.Value.StartsWith('#')) Issue(row,kv.Key,kv.Value,"พบสูตรหรือค่าผิดพลาด กรุณาแปลงเป็นค่าข้อมูลก่อนนำเข้า");
            v["EmployeeCode"] = code;
            if (!Regex.IsMatch(code,"^[0-9]{6}$")) Issue(row,"EmployeeCode",Value(source.Cells,"EmployeeCode"),"รหัสพนักงานต้องเป็นตัวเลข 0–9 ไม่เกิน 6 หลัก");
            var matches = people.Where(p => EmployeeCodeFormat.Display(p.Code) == code).ToList();
            if (matches.Count > 1) Issue(row,"EmployeeCode",code,"พบรหัสซ้ำหลังเติมศูนย์ในฐานข้อมูล ต้องแก้ข้อมูลก่อน");
            var person = matches.FirstOrDefault();
            if (person is not null) { v["_employeeId"] = person.Id.ToString(Invariant); v["_employeeName"]=person.Name;v["_department"]=person.Department; }
            var action = "INSERT";
            if (payload.Kind == "EMPLOYEE")
            {
                action = person is null ? "INSERT" : "UPDATE";
                if (!seen.Add(code)) Issue(row,"EmployeeCode",code,"รหัสพนักงานซ้ำในไฟล์");
                if (payload.Mode == "UPDATE" && person is null) Issue(row,"EmployeeCode",code,"ไม่พบพนักงานสำหรับอัปเดต");
                if (payload.Mode == "INSERT" && person is not null) { action="SKIP"; Issue(row,"EmployeeCode",code,"มีพนักงานแล้ว จะข้ามรายการ",true); }
                foreach(var requiredKey in new[]{"FullNameTh","Department","Position"})
                    if(person is not null && payload.OverwriteBlank && v.ContainsKey(requiredKey) && Value(v,requiredKey).Length==0)
                        Issue(row,requiredKey,"","ไม่สามารถล้างฟิลด์หลักที่จำเป็นได้ กรุณาเลือกไม่นำเข้าหรือระบุค่า");
                if (person is null)
                    foreach (var requiredKey in new[]{"FullNameTh","Department","Position","StartDate"})
                        if (Value(v,requiredKey).Length == 0) Issue(row,requiredKey,"","จำเป็นสำหรับการสร้างพนักงานใหม่");
                foreach (var field in EmployeeFields.Where(f => v.ContainsKey(f.Key)))
                {
                    var value = Value(v,field.Key);
                    if (value.Length > field.Max) Issue(row,field.Key,value,$"ยาวเกิน {field.Max} ตัวอักษร");
                    if (field.Type == "date" && value.Length > 0)
                    {
                        if (TryDate(value,out var date)) v[field.Key] = date.ToString("yyyy-MM-dd",Invariant);
                        else Issue(row,field.Key,value,"รูปแบบวันที่ไม่ถูกต้อง ใช้ yyyy-MM-dd หรือ dd/MM/yyyy (ค.ศ.)");
                    }
                    if (field.Type == "email" && value.Length > 0 && (!MailAddress.TryCreate(value,out var email) || email.Address != value))
                        Issue(row,field.Key,value,"อีเมลไม่ถูกต้อง");
                    if (field.Type == "employee" && value.Length > 0)
                    {
                        var bossCode = EmployeeCodeFormat.Display(value);
                        var boss = people.Where(p => EmployeeCodeFormat.Display(p.Code)==bossCode).ToList();
                        if (boss.Count != 1 || bossCode == code) Issue(row,field.Key,value,"ไม่พบรหัสหัวหน้าที่ตรงกันเพียงคนเดียว หรือเป็นตัวพนักงานเอง");
                        else { v[field.Key]=boss[0].Code; v["_"+field.Key+"Name"]=boss[0].Name; }
                    }
                    if(field.Key is "FullNameTh" or "FullNameEn" && value.Length>0)
                    {
                        var parts=value.Split(' ',2,StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
                        if(parts.Any(p=>p.Length>150))Issue(row,field.Key,value,"ชื่อหรือนามสกุลยาวเกิน 150 ตัวอักษร");
                        if(field.Key=="FullNameTh" && parts.Length<2)Issue(row,field.Key,value,"กรุณาระบุชื่อและนามสกุล คั่นด้วยช่องว่าง");
                    }
                }
                foreach(var masterField in new[]{("BusinessUnit","BUSINESS_UNIT"),("Department","DEPARTMENT"),("Position","POSITION"),("Company","COMPANY"),("EmploymentType","EMPLOYMENT_TYPE"),("WorkLocation","WORK_LOCATION"),("Province","PROVINCE")})
                    if(Value(v,masterField.Item1).Length>0 && (!masters.TryGetValue(masterField.Item2,out var names)||!names.Contains(Value(v,masterField.Item1))))
                        Issue(row,masterField.Item1,Value(v,masterField.Item1),"ไม่พบค่าที่เปิดใช้งานใน Master Data กรุณาตรวจชื่อหรือเพิ่ม Master ก่อน");
                var email1 = Value(v,"Email1");
                if (email1.Length>0)
                {
                    if (people.Any(p => p.Id != person?.Id && string.Equals(p.Email,email1,StringComparison.OrdinalIgnoreCase)))
                        Issue(row,"Email1",email1,"อีเมล Login ถูกใช้โดยพนักงานคนอื่นแล้ว");
                    if (emailsSeen.TryGetValue(email1,out var other) && other != code) Issue(row,"Email1",email1,"อีเมล Login ซ้ำในไฟล์");
                    emailsSeen[email1]=code;
                }
                var changes = await EmployeeChanges(c,t,person?.Id,v,payload.OverwriteBlank,token);
                if(person is not null && changes.Any(change=>change.Field=="Email1"))Issue(row,"Email1",email1,"การเปลี่ยน Email1 เปลี่ยนข้อมูลที่ใช้จับคู่ Microsoft Login",true);
                if(person is not null && changes.Any(change=>change.Field=="StartDate"))Issue(row,"StartDate",Value(v,"StartDate"),"การเปลี่ยนวันเริ่มงานอาจปรับสิทธิ์วันลาตามกติกาเดิมของระบบ",true);
                if (action=="UPDATE" && changes.Count==0) action="SKIP";
                results.Add(new(row,code,action,v,changes));
                continue;
            }
            if (person is null) Issue(row,"EmployeeCode",code,"ไม่พบรหัสพนักงานในระบบ");
            // Persist the database's existing code, even for legacy employees stored with fewer digits.
            if (person is not null) v["EmployeeCode"]=person.Code;
            var typeValue = Value(v,"LeaveType");
            var normalizedType = NormalizeImportedLeaveType(typeValue);
            var type = types.Where(x => string.Equals(x.Code,normalizedType,StringComparison.OrdinalIgnoreCase) || x.Name==normalizedType).ToList();
            if (type.Count != 1) Issue(row,"LeaveType",typeValue,"ไม่พบประเภทลาที่ชัดเจน รองรับรหัส 1–6 หรือรหัส/ชื่อประเภทในระบบ");
            else { v["LeaveType"]=type[0].Code; v["_typeId"]=type[0].Id.ToString(Invariant); }
            v["LeaveKind"] = Value(v,"LeaveKind").ToUpperInvariant() switch { "1" or "ลาล่วงหน้า" => "ADVANCE", "2" or "ลาย้อนหลัง" => "RETROACTIVE", var x=>x };
            if (Value(v,"LeaveKind") is not ("ADVANCE" or "RETROACTIVE")) Issue(row,"LeaveKind",Value(v,"LeaveKind"),"ใช้ ADVANCE/RETROACTIVE หรือ 1/2");
            if (!TryDate(Value(v,"LeaveDate"),out var leaveDate)) Issue(row,"LeaveDate",Value(v,"LeaveDate"),"วันที่ลาไม่ถูกต้อง");
            else v["LeaveDate"]=leaveDate.ToString("yyyy-MM-dd",Invariant);
            if (!TryTimestamp(Value(v,"CreatedDate"),out var created)) Issue(row,"CreatedDate",Value(v,"CreatedDate"),"วันที่สร้างไม่ถูกต้อง ใช้วันเวลา ค.ศ. ในเขตเวลาไทย");
            else { v["CreatedDate"]=created.ToString("O",Invariant); if(created > DateTimeOffset.UtcNow.AddMinutes(5)) Issue(row,"CreatedDate",Value(v,"CreatedDate"),"วันที่สร้างอยู่ในอนาคต"); }
            if(leaveDate!=default && created!=default)
            {
                var createdDay=DateOnly.FromDateTime(created.ToOffset(TimeSpan.FromHours(7)).DateTime);
                if((Value(v,"LeaveKind")=="ADVANCE"&&leaveDate<createdDay)||(Value(v,"LeaveKind")=="RETROACTIVE"&&leaveDate>createdDay))
                    Issue(row,"LeaveKind",Value(v,"LeaveKind"),"ชนิดลาล่วงหน้า/ย้อนหลังไม่สอดคล้องกับวันที่สร้างและวันที่ลา กรุณาตรวจต้นทาง",true);
            }
            var time = Value(v,"StartTime");
            if (time.Contains(' ')) time=time[(time.LastIndexOf(' ')+1)..];
            if (!TimeOnly.TryParseExact(time,new[]{"HH:mm","HH:mm:ss","H:mm","H:mm:ss"},Invariant,DateTimeStyles.None,out var start))
                Issue(row,"StartTime",Value(v,"StartTime"),"ไม่พบเวลาเริ่มลา ใช้ HH:mm");
            else v["StartTime"]=start.ToString("HH:mm:ss",Invariant);
            if (!decimal.TryParse(Value(v,"LeaveHours"),NumberStyles.AllowDecimalPoint,Invariant,out var hours) || hours<=0 || hours>24 || decimal.Round(hours,2)!=hours)
                Issue(row,"LeaveHours",Value(v,"LeaveHours"),"ชั่วโมงต้องมากกว่า 0 ไม่เกิน 24 และทศนิยมไม่เกิน 2 ตำแหน่ง");
            else v["LeaveHours"]=hours.ToString(Invariant);
            if (Value(v,"Status") != "APPROVED") Issue(row,"Status",Value(v,"Status"),"ใช้ Approved สำหรับรายการนำเข้า หรือ Cancel สำหรับรายการที่จะข้าม");
            foreach(var dateKey in new[]{"ApprovedDate"})
                if (Value(v,dateKey).Length>0)
                {
                    if(TryTimestamp(Value(v,dateKey),out var stamp)) {v[dateKey]=stamp.ToString("O",Invariant);if(stamp<created) Issue(row,dateKey,Value(v,dateKey),"เวลาอนุมัติก่อนสร้างเอกสาร");}
                    else Issue(row,dateKey,Value(v,dateKey),"วันเวลาไม่ถูกต้อง");
                }
            if(Value(v,"HasMedicalCertificate").Length>0)
            {
                v["HasMedicalCertificate"]=Value(v,"HasMedicalCertificate").ToLowerInvariant() switch {"1" or "true" or "มี"=>"true","2" or "false" or "ไม่มี"=>"false",var x=>x};
                if(Value(v,"HasMedicalCertificate") is not("true" or "false")) Issue(row,"HasMedicalCertificate",Value(v,"HasMedicalCertificate"),"ใช้ 1/2 หรือ true/false");
            }
            var approverCode = Value(v,"ApproverCode"); var approverName=Value(v,"ApproverName");
            if(approverName.Length>200)Issue(row,"ApproverName",approverName,"ชื่อผู้อนุมัติต้องไม่เกิน 200 ตัวอักษร");
            var approvers = people.Where(p => approverCode.Length>0 ? EmployeeCodeFormat.Display(p.Code)==EmployeeCodeFormat.Display(approverCode) :
                approverName.Length>0 && (string.Equals(p.Name,approverName,StringComparison.OrdinalIgnoreCase)||string.Equals(p.EnglishName,approverName,StringComparison.OrdinalIgnoreCase))).ToList();
            if(approverCode.Length>0 && approvers.Count!=1) Issue(row,"ApproverCode",approverCode,"ไม่พบรหัสผู้อนุมัติที่ตรงกันเพียงคนเดียว");
            else if(approvers.Count==1) {v["ApproverCode"]=approvers[0].Code;if(approverName.Length==0)v["ApproverName"]=approvers[0].Name;}
            else Issue(row,"ApproverName",approverName,"จับคู่รหัสผู้อนุมัติไม่ได้ จะเก็บเฉพาะชื่อต้นทาง",true);
            var reference=Value(v,"SourceReference");
            if(reference.Length==0) {reference=code+"|"+Value(v,"CreatedDate");Issue(row,"SourceReference","","ใช้รหัสพนักงานและวันที่สร้างเป็นตัวอ้างอิง ควรตรวจว่าต้นทางไม่ซ้ำกัน",true);}
            var line=Value(v,"LineNo");
            if(line.Length==0) line=Value(v,"LeaveDate")+"|"+Value(v,"StartTime");
            var key=Hash(code+"|"+reference+"|"+line); v["_sourceKey"]=key;
            if(!seen.Add(key)) Issue(row,"LineNo",line,"รหัสอ้างอิงและลำดับซ้ำในไฟล์");
            var natural=code+"|"+Value(v,"LeaveType")+"|"+Value(v,"LeaveDate")+"|"+Value(v,"StartTime");
            if(!naturalSeen.Add(natural)) Issue(row,"LeaveDate",Value(v,"LeaveDate"),"พบวัน/เวลา/ประเภทลาซ้ำของพนักงานในไฟล์");
            await using(var find=new NpgsqlCommand("SELECT fingerprint FROM public.data_import_items WHERE kind='LEAVE' AND source_system=@system AND source_key=@key",c,t))
            {
                find.Parameters.AddWithValue("system",payload.SourceSystem);find.Parameters.AddWithValue("key",key);
                var fingerprint=(string?)await find.ExecuteScalarAsync(token);
                if(fingerprint is not null)
                {
                    if(fingerprint==Fingerprint(v)) {action="SKIP";Issue(row,"SourceReference",reference,"รายการนี้นำเข้าแล้ว จะข้าม",true);}
                    else Issue(row,"SourceReference",reference,"เคยนำเข้ารหัสอ้างอิงนี้แล้วแต่ค่าต่างกัน ต้องตรวจรายการเดิม");
                }
            }
            if(action!="SKIP" && person is not null && type.Count==1 && leaveDate!=default)
            {
                await using var find=new NpgsqlCommand("""
                    SELECT COUNT(*) FROM public.leave_documents WHERE creator_employee_id=@code AND leave_type_id=@type
                    AND leave_date=@date AND start_time=@time AND status IN ('APPROVED','PENDING_APPROVAL','EDIT_REQUESTED','CANCEL_REQUESTED')
                    """,c,t);
                find.Parameters.AddWithValue("code",person.Code);find.Parameters.AddWithValue("type",type[0].Id);
                find.Parameters.AddWithValue("date",leaveDate);find.Parameters.AddWithValue("time",start);
                if((long)(await find.ExecuteScalarAsync(token))!>0) Issue(row,"LeaveDate",Value(v,"LeaveDate"),"มีใบลาเดิมวัน/เวลา/ประเภทนี้ในระบบ กรุณาตรวจรายการก่อนนำเข้า");
            }
            if(!payload.LeaveHistoryOnly && action=="INSERT" && Value(v,"Status")=="APPROVED" && type.Count==1 && leaveDate!=default && hours>0)
            {
                var q=(Value(v,"EmployeeCode"),type[0].Id,leaveDate.Year);
                var old=quotas.GetValueOrDefault(q);quotas[q]=(old.Hours+hours,type[0].Name);
            }
            results.Add(new(row,reference+" / "+line,action,v,[]));
        }
        var impacts=new List<ImportQuotaImpactDto>();
        foreach(var (key,amount) in quotas.OrderBy(x=>x.Key.Code).ThenBy(x=>x.Key.Type).ThenBy(x=>x.Key.Year))
        {
            await using var cmd=new NpgsqlCommand("""
                SELECT q.quota_hours-COALESCE((SELECT SUM(a.allocated_hours) FROM public.leave_quota_effective_allocations a
                    WHERE a.employee_id=q.employee_id AND a.leave_type_id=q.leave_type_id
                    AND a.source_quota_year=q.quota_year AND a.released_at IS NULL),0)
                FROM public.leave_quotas q WHERE q.employee_id=@code AND q.leave_type_id=@type AND q.quota_year=@year
                """,c,t);
            cmd.Parameters.AddWithValue("code",key.Code);cmd.Parameters.AddWithValue("type",key.Type);cmd.Parameters.AddWithValue("year",key.Year);
            var balance=await cmd.ExecuteScalarAsync(token);
            var available=balance is decimal d ? d : 0;
            impacts.Add(new(key.Code,amount.Name,key.Year,amount.Hours,available));
            var affected=results.Where(r=>Value(r.Values,"EmployeeCode")==key.Code && Value(r.Values,"_typeId")==key.Type.ToString(Invariant) && Value(r.Values,"LeaveDate").StartsWith(key.Year.ToString(Invariant))).ToList();
            var first=affected[0];
            if(balance is null) foreach(var row in affected) Issue(row.RowNumber,"LeaveDate",key.Year.ToString(Invariant),"ยังไม่มีโควต้าปีนี้ ต้องจัดเตรียมก่อนนำเข้าประวัติ");
            else if(amount.Hours>available) Issue(first.RowNumber,"LeaveHours",amount.Hours.ToString(Invariant),$"ชั่วโมงนำเข้ารวมเกินโควต้าคงเหลือ {available:0.##} ชั่วโมง กรุณาตรวจประวัติและยอดตั้งต้น",true);
            var currentYear=TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTimeOffset.UtcNow,OperatingSystem.IsWindows()?"SE Asia Standard Time":"Asia/Bangkok").Year;
            if(key.Year>currentYear) foreach(var row in affected) Issue(row.RowNumber,"LeaveDate",key.Year.ToString(Invariant),"รุ่นแรกนำเข้าประวัติได้ถึงปีปัจจุบัน เพื่อให้พรีวิวโควต้าตรงกับปีที่ใช้สิทธิ์");
        }
        return new(batchId,results.Count,results.Count(r=>r.Action=="INSERT"),results.Count(r=>r.Action=="UPDATE"),results.Count(r=>r.Action=="SKIP"),issues,results,impacts);
    }

    private sealed record Person(long Id,string Code,string Name,string EnglishName,string Department,string Email);
    internal static bool TryDate(string value,out DateOnly result) => DateOnly.TryParseExact(
        value,new[]{"yyyy-MM-dd","yyyy-MM-dd HH:mm:ss","dd/MM/yyyy","dd/MM/yyyy HH:mm:ss"},Invariant,DateTimeStyles.None,out result) && result.Year is >=1900 and <=2200;
    internal static bool TryTimestamp(string value,out DateTimeOffset result)
    {
        if(DateTimeOffset.TryParseExact(value,new[]{"O","yyyy-MM-dd'T'HH:mm:sszzz"},Invariant,DateTimeStyles.None,out result)) return result.Year is >=1900 and <=2200;
        if(DateTime.TryParseExact(value,new[]{"yyyy-MM-dd HH:mm:ss","yyyy-MM-dd HH:mm","yyyy-MM-dd","dd/MM/yyyy HH:mm:ss","dd/MM/yyyy HH:mm","dd/MM/yyyy"},Invariant,DateTimeStyles.None,out var d) && d.Year is >=1900 and <=2200)
        {result=new DateTimeOffset(DateTime.SpecifyKind(d,DateTimeKind.Unspecified),TimeSpan.FromHours(7));return true;}
        result=default;return false;
    }
}
