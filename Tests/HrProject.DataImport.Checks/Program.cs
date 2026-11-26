using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using HrProject.Api.Services;
using HrProject.Shared.Models;

if (args.Length==2 && args[0]=="--compare-import")
{
    var connectionString=Environment.GetEnvironmentVariable("HR_IMPORT_CHECK_CONNECTION")
        ?? throw new InvalidOperationException("Set HR_IMPORT_CHECK_CONNECTION for read-only checks.");
    await using var source=Npgsql.NpgsqlDataSource.Create(connectionString);
    await using var connection=await source.OpenConnectionAsync();
    await using var transaction=await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
    await using(var command=new Npgsql.NpgsqlCommand("SET TRANSACTION READ ONLY",connection,transaction)) await command.ExecuteNonQueryAsync();
    var id=Guid.Parse(args[1]);
    DataImportService.Payload payload;ImportPreviewDto previous;
    await using(var command=new Npgsql.NpgsqlCommand("SELECT payload::text,preview::text FROM public.data_import_batches WHERE id=@id",connection,transaction))
    {
        command.Parameters.AddWithValue("id",id);
        await using var reader=await command.ExecuteReaderAsync();
        if(!await reader.ReadAsync())throw new Exception("Batch not found");
        payload=System.Text.Json.JsonSerializer.Deserialize<DataImportService.Payload>(reader.GetString(0))!;
        previous=System.Text.Json.JsonSerializer.Deserialize<ImportPreviewDto>(reader.GetString(1))!;
    }
    var service=new DataImportService(source);
    var evaluate=typeof(DataImportService).GetMethod("Evaluate",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!;
    var current=await (Task<ImportPreviewDto>)evaluate.Invoke(service,[connection,transaction,payload,id,CancellationToken.None])!;
    Console.WriteLine($"SnapshotEqual={DataImportService.Snapshot(previous)==DataImportService.Snapshot(current)}; Before={previous.Inserted}/{previous.Updated}/{previous.Skipped}; Current={current.Inserted}/{current.Updated}/{current.Skipped}");
    var diffs=new List<string>();
    void Compare(string path,System.Text.Json.Nodes.JsonNode? a,System.Text.Json.Nodes.JsonNode? b)
    {
        if(System.Text.Json.Nodes.JsonNode.DeepEquals(a,b))return;
        if(a is System.Text.Json.Nodes.JsonObject ao && b is System.Text.Json.Nodes.JsonObject bo)
            foreach(var key in ao.Select(x=>x.Key).Union(bo.Select(x=>x.Key)))Compare(path+"."+key,ao[key],bo[key]);
        else if(a is System.Text.Json.Nodes.JsonArray aa && b is System.Text.Json.Nodes.JsonArray ba && aa.Count==ba.Count)
            for(var i=0;i<aa.Count;i++)Compare(path+"["+i+"]",aa[i],ba[i]);
        else diffs.Add(path+": "+a?.ToJsonString()+" => "+b?.ToJsonString());
    }
    Compare("preview",System.Text.Json.JsonSerializer.SerializeToNode(previous),System.Text.Json.JsonSerializer.SerializeToNode(current));
    Console.WriteLine($"Differences={diffs.Count}");
    foreach(var diff in diffs.Take(25))Console.WriteLine(diff);
    await transaction.RollbackAsync();
    return;
}

if (args.Length == 2 && args[0] == "--product-target-preview")
{
    var connectionString = Environment.GetEnvironmentVariable("HR_IMPORT_CHECK_CONNECTION")
        ?? throw new InvalidOperationException("Set HR_IMPORT_CHECK_CONNECTION for read-only checks.");
    var sheets = DataImportWorkbook.Read(Path.GetFileName(args[1]),
        Convert.ToBase64String(File.ReadAllBytes(args[1])));
    var sheet = sheets[0];
    var header = sheet.Rows[0];
    var productCatalog = DataImportService.Catalog.Single(item => item.Kind == "PRODUCT_TARGET");
    var productDefaults = new Dictionary<string,string> {
        ["EmployeeCode"]="Code", ["ProductBu"]="BU", ["Brand"]="Brand", ["CommGroup"]="Commgrp Target",
        ["CommGroupTargetKey"]="Commgrp Target Key" };
    var columns = ImportColumnMatching.Match(productCatalog.Fields,productDefaults,header.Cells);
    if (productCatalog.Fields.Any(field => field.Required && string.IsNullOrEmpty(columns[field.Key])))
        throw new Exception("Product target header matching failed.");
    var rows = sheet.Rows.Skip(1).Select(row => new ImportSourceRow(row.RowNumber,
        columns.ToDictionary(column => column.Key,column => row.Cells.GetValueOrDefault(column.Value,""))))
        .Where(row => row.Cells.Values.Any(value => !string.IsNullOrWhiteSpace(value))).ToList();
    await using var connection = new Npgsql.NpgsqlConnection(connectionString);
    await connection.OpenAsync();
    await using var transaction = await connection.BeginTransactionAsync();
    await using (var readOnly = new Npgsql.NpgsqlCommand("SET TRANSACTION READ ONLY",connection,transaction))
        await readOnly.ExecuteNonQueryAsync();
    foreach (var mode in new[] {"ADD","REPLACE"})
    {
        var payload = new DataImportService.Payload("PRODUCT_TARGET","CHECK","UPDATE",false,
            columns,rows,false,"2026Q3",mode);
        var result = await DataImportService.EvaluateProductTargets(connection,transaction,payload,Guid.NewGuid(),default);
        if (result.Total != rows.Count) throw new Exception("Source rows were lost.");
        var repeat = await DataImportService.EvaluateProductTargets(connection,transaction,payload,result.BatchId,default);
        if (DataImportService.Snapshot(result) != DataImportService.Snapshot(repeat))
            throw new Exception("Unstable product target snapshot.");
        var duplicatePayload = payload with { Rows = [rows[0], rows[0] with { RowNumber = 99999 }] };
        var duplicate = await DataImportService.EvaluateProductTargets(connection,transaction,duplicatePayload,Guid.NewGuid(),default);
        if (duplicate.CanCommit) throw new Exception("Duplicate assignment must block commit.");
        Console.WriteLine($"{mode}: {result.Total} rows, {result.Issues.Count} validation errors, stable preview, duplicate blocked");
        foreach (var field in result.Issues.GroupBy(issue => issue.Field))
            Console.WriteLine($"  {field.Key}: {field.Count()} errors");
    }
    var first = rows[0];
    var anotherGroup = rows.First(row => row.Cells["CommGroup"] != first.Cells["CommGroup"]);
    var sampleKey = "CHECK-" + Guid.NewGuid().ToString("N");
    ImportSourceRow WithKey(ImportSourceRow row) => row with {
        Cells = new Dictionary<string,string>(row.Cells) { ["CommGroupTargetKey"] = sampleKey }
    };
    var keyPayload = new DataImportService.Payload("PRODUCT_TARGET","CHECK","UPDATE",false,
        columns,[WithKey(first),WithKey(anotherGroup)],false,"2026Q3","ADD");
    var keyConflict = await DataImportService.EvaluateProductTargets(
        connection,transaction,keyPayload,Guid.NewGuid(),default);
    if (keyConflict.Issues.Any(issue => issue.Field == "CommGroupTargetKey"))
        throw new Exception("A source key can be assigned to multiple named groups.");
    var multipleKeys = keyPayload with { Rows = [
        WithKey(first),
        first with { RowNumber=99999, Cells=new Dictionary<string,string>(first.Cells) { ["CommGroupTargetKey"]=sampleKey+"-SECOND" } }
    ] };
    var multiPreview = await DataImportService.EvaluateProductTargets(
        connection,transaction,multipleKeys,Guid.NewGuid(),default);
    if (multiPreview.Issues.Any(issue => issue.Field is "CommGroupTargetKey" or "Brand"))
        throw new Exception("Different source keys of the same group must remain separate source rows.");
    Console.WriteLine("Commgrp Target Key: multiple keys per group and shared keys across names supported");
    await transaction.RollbackAsync();
    return;
}

var passed=0;
void Check(bool condition,string name){if(!condition)throw new Exception("FAILED: "+name);passed++;Console.WriteLine("PASS: "+name);}
void Reject(Action action,string name){try{action();}catch(InvalidDataException){Check(true,name);return;}throw new Exception("FAILED: "+name);}
var preEmployeeValidation = typeof(HrProject.Api.Controllers.PreEmployeesController).GetMethod(
    "ValidateEmployee", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
var localLoginEmployee = new Employee {
    EmployeeCode="123123",FirstName="Test",LastName="Employee",Department="Accounting",
    Position="Account Executive",NationalId="1234567890123"
};
foreach (var optionalEmail in new[] { "", "   ", "employee@example.test" })
{
    localLoginEmployee.Email = optionalEmail;
    Check(preEmployeeValidation.Invoke(null,[localLoginEmployee]) is null,
        "pre-employee readiness accepts optional email: " + (optionalEmail.Trim().Length == 0 ? "blank" : "provided"));
}
localLoginEmployee.EmployeeCode = "";
Check(preEmployeeValidation.Invoke(null,[localLoginEmployee]) is string,
    "pre-employee readiness still requires employee code without email");
byte[] Fixture(string rows,string styles="",string workbookProperties="")
{
    var bytes=DataImportWorkbook.Template(new[]{"EmployeeCode","FullNameTh"});
    using var stream=new MemoryStream();stream.Write(bytes);
    using(var zip=new ZipArchive(stream,ZipArchiveMode.Update,true))
    {
        void Replace(string path,string text){zip.GetEntry(path)?.Delete();using var w=new StreamWriter(zip.CreateEntry(path).Open(),Encoding.UTF8);w.Write(text);}
        Replace("xl/worksheets/sheet1.xml","<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>"+rows+"</sheetData></worksheet>");
        if(styles.Length>0)Replace("xl/styles.xml",styles);
        if(workbookProperties.Length>0)
        {
            using var r=new StreamReader(zip.GetEntry("xl/workbook.xml")!.Open());var xml=XDocument.Parse(r.ReadToEnd());r.Dispose();
            xml.Root!.AddFirst(XElement.Parse(workbookProperties));Replace("xl/workbook.xml",xml.ToString());
        }
    }
    return stream.ToArray();
}
var catalog=DataImportService.Catalog;
foreach(var type in catalog)
{
    var bytes=DataImportWorkbook.Template(type.Fields.Select(f=>f.Key));
    var sheets=DataImportWorkbook.Read("template.xlsx",Convert.ToBase64String(bytes));
    Check(sheets.Count==1&&sheets[0].Rows[0].RowNumber==1,"template roundtrip "+type.Kind);
    Check(sheets[0].Rows[0].Cells.Values.SequenceEqual(type.Fields.Select(f=>f.Key)),"all template headers "+type.Kind);
}
var fixture=Fixture("<row r=\"2\"><c r=\"A2\" t=\"inlineStr\"><is><t>EmployeeCode</t></is></c></row><row r=\"4\"><c r=\"A4\" t=\"inlineStr\"><is><t>0012</t></is></c><c r=\"B4\" t=\"inlineStr\"><is><t>ชื่อ นามสกุล</t></is></c></row>");
var read=DataImportWorkbook.Read("source.xlsx",Convert.ToBase64String(fixture))[0];
Check(read.Rows[1].RowNumber==4,"Excel row numbers survive blank rows");
Check(read.Rows[1].Cells["A"]=="0012","leading zero employee codes preserved");
Check(read.Rows[1].Cells["B"]=="ชื่อ นามสกุล","Thai text preserved");
fixture=Fixture("<row r=\"1\"><c r=\"A1\"><f>1+1</f><v>2</v></c></row>");
Check(DataImportWorkbook.Read("formula.xlsx",Convert.ToBase64String(fixture))[0].Rows[0].Cells["A"]=="#FORMULA!","formula caches never trusted");
fixture=Fixture("<row r=\"1\"><c r=\"A1\" s=\"0\"><v>0.375</v></c><c r=\"B1\" s=\"1\"><v>46266</v></c></row>",
    "<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><cellXfs><xf numFmtId=\"20\"/><xf numFmtId=\"14\"/></cellXfs></styleSheet>");
read=DataImportWorkbook.Read("date.xlsx",Convert.ToBase64String(fixture))[0];
Check(read.Rows[0].Cells["A"]=="09:00:00","numeric Excel time read as time");
Check(read.Rows[0].Cells["B"]==DateTime.FromOADate(46266).ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture),"numeric Excel date read using style");
Reject(()=>DataImportWorkbook.Read("source.xls",""),"legacy XLS rejected explicitly");
Reject(()=>DataImportWorkbook.Read("source.xlsx","invalid base64"),"invalid base64 rejected");
fixture=Fixture("",workbookProperties:"<workbookPr xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" date1904=\"1\"/>");
Reject(()=>DataImportWorkbook.Read("source.xlsx",Convert.ToBase64String(fixture)),"1904 date system never misinterpreted");
Check(DataImportService.TryDate("30/09/2026",out var date)&&date==new DateOnly(2026,9,30),"day-first dates parsed explicitly");
Check(!DataImportService.TryDate("31/09/2026",out _),"impossible dates rejected");
Check(!DataImportService.TryDate("30/09/2569",out _),"Buddhist year not silently treated as Gregorian");
Check(DataImportService.TryTimestamp("2026-09-01 09:00:00",out var stamp)&&stamp.UtcDateTime.Hour==2,"source timestamps use Bangkok offset");
Check(DataImportService.TryTimestamp(stamp.ToString("O"),out var again)&&again==stamp,"timestamp normalization is stable");
Check(!DataImportService.TryTimestamp("0001-01-01T00:00:00+07:00",out _),"out-of-range ISO timestamps rejected");
var preview=new ImportPreviewDto(Guid.NewGuid(),1,0,1,0,[],[
    new(4,"004193","UPDATE",new(){{"EmployeeCode","004193"},{"FullNameTh","ชื่อ นามสกุล"}},[new("FullNameTh","เดิม นามสกุล","ชื่อ นามสกุล")])],[]);
var reordered=preview with { Rows=[preview.Rows[0] with { Values=new(){{"FullNameTh","ชื่อ นามสกุล"},{"EmployeeCode","004193"}} }] };
Check(DataImportService.Snapshot(preview)==DataImportService.Snapshot(reordered),"JSONB property reordering does not invalidate preview");
var changed=preview with {Rows=[preview.Rows[0] with {Changes=[new("FullNameTh","เปลี่ยนระหว่างพรีวิว","ชื่อ นามสกุล")]}]};
Check(DataImportService.Snapshot(preview)!=DataImportService.Snapshot(changed),"concurrent employee edits invalidate preview");
var leaveCatalog=DataImportService.Catalog.Single(c=>c.Kind=="LEAVE");
foreach(var (source,target) in new[]{("1","SICK"),("2","VACATION"),("3","PERSONAL"),("4","PATERNITY"),("5","UNPAID"),("6","ORDINATION")})
    Check(DataImportService.NormalizeImportedLeaveType(source)==target,"legacy leave type "+source+" maps to "+target);
Check(DataImportService.NormalizeImportedLeaveType(" 2 ")=="VACATION","legacy leave type trims whitespace");
foreach(var value in new[]{"7","SICK","VACATION","PERSONAL","UNPAID","PATERNITY","ORDINATION","ลาป่วย","ลาคลอด","ลาบวช","vacation",""})
    Check(DataImportService.NormalizeImportedLeaveType(value)==value,"ambiguous unknown or master leave type preserved: "+value);
var defaults=ImportColumnDefaultsService.Normalize(leaveCatalog,new Dictionary<string,string>{{"CreatedDate"," Create Date "},{"EmployeeCode","Code"}});
Check(defaults["CreatedDate"]=="Create Date"&&defaults["LeaveDate"]=="LeaveDate","configured defaults trimmed and unspecified fields remain standard");
Reject(()=>ImportColumnDefaultsService.Normalize(leaveCatalog,new Dictionary<string,string>{{"EmployeeCode",""}}),"required default column cannot be blank");
Reject(()=>ImportColumnDefaultsService.Normalize(leaveCatalog,new Dictionary<string,string>{{"UnknownField","Name"}}),"unknown system field cannot be configured");
Reject(()=>ImportColumnDefaultsService.Normalize(leaveCatalog,new Dictionary<string,string>{{"Reason",new string('x',501)}}),"oversized default column rejected");
var headerMap=new Dictionary<string,string>{{"A","Code"},{"B","Create Date"},{"C","CreatedDate"},{"D","LeaveDate"}};
var columnMatch=ImportColumnMatching.Match(leaveCatalog.Fields,defaults,headerMap);
Check(columnMatch["EmployeeCode"]=="A"&&columnMatch["CreatedDate"]=="B","configured header wins over standard header when both exist");
headerMap.Remove("B");
Check(ImportColumnMatching.Match(leaveCatalog.Fields,defaults,headerMap)["CreatedDate"]=="C","standard header works if configured header missing");
headerMap["B"]="Create Date";headerMap["E"]="Create Date";
Check(ImportColumnMatching.Match(leaveCatalog.Fields,defaults,headerMap)["CreatedDate"]=="","duplicated configured header is never guessed");
headerMap.Remove("E");headerMap["B"]=" create date ";
Check(ImportColumnMatching.Match(leaveCatalog.Fields,defaults,headerMap)["CreatedDate"]=="B","header match ignores case and outer whitespace");
defaults["SourceReference"]="";headerMap["E"]="SourceReference";
Check(ImportColumnMatching.Match(leaveCatalog.Fields,defaults,headerMap)["SourceReference"]=="","blank optional default disables automatic matching");
var configuredHeaders=ImportColumnMatching.TemplateHeaders(leaveCatalog.Fields,defaults);
Check(configuredHeaders.Contains("Create Date")&&!configuredHeaders.Contains("SourceReference"),"template uses configured names and omits disabled optional fields");
var configuredTemplate=DataImportWorkbook.Read("configured.xlsx",Convert.ToBase64String(DataImportWorkbook.Template(configuredHeaders)))[0];
Check(configuredTemplate.Rows[0].Cells.Values.SequenceEqual(configuredHeaders),"configured template roundtrip preserves column names");
var jobFixturePath=Path.Combine(Path.GetTempPath(),"hr-job-import-check-"+Guid.NewGuid().ToString("N")+".xlsx");
try
{
    void WriteJobFixture(string? url,bool includeUrl=true,string applicationNumber="CHECK-123")
    {
        var headers=new[]{"Name Thai","Name Eng","เลขที่ใบสมัคร","URL","ระยะเวลา เดือน/ปี ถึง เดือน/ปี","ตำแหน่ง/หน้าที่","บริษัทฯ ที่ทำงาน"};
        var values=new[]{"นาย ทดสอบ ระบบ","Test Employee",applicationNumber,url??"","2020 - 2024","Old Position","Old Company"};
        var indexes=Enumerable.Range(0,headers.Length).Where(index=>includeUrl||index!=3).ToList();
        var bytes=DataImportWorkbook.Template(indexes.Select(index=>headers[index]));
        using var buffer=new MemoryStream();buffer.Write(bytes);
        using(var zip=new ZipArchive(buffer,ZipArchiveMode.Update,true))
        {
            XNamespace ns="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            XElement Row(int number,IEnumerable<string> cells)=>new(ns+"row",new XAttribute("r",number),cells.Select((value,index)=>
                new XElement(ns+"c",new XAttribute("r",$"{(char)('A'+index)}{number}"),new XAttribute("t","inlineStr"),new XElement(ns+"is",new XElement(ns+"t",value)))));
            zip.GetEntry("xl/worksheets/sheet1.xml")!.Delete();
            using var writer=new StreamWriter(zip.CreateEntry("xl/worksheets/sheet1.xml").Open(),Encoding.UTF8);
            writer.Write(new XElement(ns+"worksheet",new XElement(ns+"sheetData",Row(1,indexes.Select(index=>headers[index])),Row(2,indexes.Select(index=>values[index])))));
        }
        File.WriteAllBytes(jobFixturePath,buffer.ToArray());
    }
    WriteJobFixture(" https://recruit.example.test/application/123 ");
    var job=JobApplicationImporter.ReadRows(jobFixturePath).Single();
    Check(job.RecruitUrl=="https://recruit.example.test/application/123","job application URL maps to Recruit document URL");
    Check(job.Employee.WorkHistory.Count==0 && string.IsNullOrEmpty(job.Employee.PreviousWorkPeriod)
        && string.IsNullOrEmpty(job.Employee.PreviousPosition) && string.IsNullOrEmpty(job.Employee.PreviousCompany),"job application does not populate work history or legacy previous-work fields");
    Check(job.SourcePayload.Contains("Old Company"),"original job application source remains available for audit");
    WriteJobFixture("notes://recruit.example.test/recruit.nsf/0/123");
    Check(JobApplicationImporter.ReadRows(jobFixturePath).Single().RecruitUrl=="notes://recruit.example.test/recruit.nsf/0/123",
        "Lotus Notes Recruit URL is preserved");
    WriteJobFixture("notes://recruit.example.test/recruit.nsf/0/123",applicationNumber:"");
    var missingNumber=JobApplicationImporter.ReadRows(jobFixturePath).Single();
    Check(missingNumber.SourceReferenceId.StartsWith("NO-APPLICATION-NUMBER:",StringComparison.Ordinal)
        && missingNumber.SourceReferenceId==JobApplicationImporter.ReadRows(jobFixturePath).Single().SourceReferenceId,
        "an application without a number gets a repeatable internal reference");
    WriteJobFixture("notes://recruit.example.test/recruit.nsf/0/124",applicationNumber:"");
    Check(JobApplicationImporter.ReadRows(jobFixturePath).Single().SourceReferenceId!=missingNumber.SourceReferenceId,
        "distinct Recruit URLs identify separate applications without numbers");
    WriteJobFixture("",applicationNumber:"");
    Check(JobApplicationImporter.ReadRows(jobFixturePath).Single().SourceReferenceId.StartsWith("NO-APPLICATION-NUMBER:",StringComparison.Ordinal),
        "an application without a number or URL can use its source values");
    WriteJobFixture("");
    Check(JobApplicationImporter.ReadRows(jobFixturePath).Single().RecruitUrl is null,"blank Recruit URL stays empty");
    WriteJobFixture("javascript:alert(1)");
    var unsafeJobUrlRejected=false;
    try{JobApplicationImporter.ReadRows(jobFixturePath);}catch(InvalidOperationException){unsafeJobUrlRejected=true;}
    Check(unsafeJobUrlRejected,"unsupported Recruit URL scheme is rejected");
    WriteJobFixture(null,false);
    var missingJobUrlHeaderRejected=false;
    try{JobApplicationImporter.ReadRows(jobFixturePath);}catch(InvalidOperationException){missingJobUrlHeaderRejected=true;}
    Check(missingJobUrlHeaderRejected,"missing URL column is reported instead of silently losing document links");
}
finally{File.Delete(jobFixturePath);}
var skipPayload=new DataImportService.Payload("LEAVE","CHECK","UPDATE",false,[],
    [new(2,new()),new(3,new())],SkipErrorRows:true);
var skipBatch=Guid.NewGuid();
Task<ImportPreviewDto> SkipFixture(DataImportService.Payload input)
{
    var resultRows=input.Rows.Select(row=>new ImportResultRowDto(row.RowNumber,"sample","INSERT",new(),[])).ToList();
    var resultIssues=input.Rows.Where(row=>row.RowNumber==2).Select(row=>new ImportIssueDto(row.RowNumber,"EmployeeCode","A","missing","ERROR","missing employee")).ToList();
    return Task.FromResult(new ImportPreviewDto(skipBatch,resultRows.Count,resultRows.Count,0,0,resultIssues,resultRows,
        [new("CHECK","SICK",2026,resultRows.Count*8,96)]));
}
var skipResult=await DataImportService.EvaluateWithErrorSkipping(skipPayload,SkipFixture);
Check(skipResult.CanCommit && skipResult.Inserted==1 && skipResult.ErrorRowsSkipped==1,"optional skipping commits only valid source rows");
Check(skipResult.Rows.Single(row=>row.RowNumber==2).Action=="SKIP" && skipResult.Issues.Single().Severity=="ERROR","skipped errors remain visible and cannot be written");
Check(skipResult.QuotaImpact.Single().Hours==8,"quota impact recomputed after excluding erroneous rows");
Check(!(await DataImportService.EvaluateWithErrorSkipping(skipPayload with {SkipErrorRows=false},SkipFixture)).CanCommit,"strict validation remains default");
Check(!(await DataImportService.EvaluateWithErrorSkipping(skipPayload with {Rows=[skipPayload.Rows[0]]},SkipFixture)).CanCommit,"all-error file cannot be committed");
var quotaSkip=await DataImportService.EvaluateWithErrorSkipping(skipPayload with {Kind="QUOTA"},async input=>
{
    var result=await SkipFixture(input);
    var expanded=result.Rows.SelectMany(row=>new[]{"SICK","VACATION","PERSONAL"}.Select(type=>row with {Key=type})).ToList();
    return result with {Total=expanded.Count,Inserted=expanded.Count,Rows=expanded};
});
Check(quotaSkip.CanCommit && quotaSkip.Inserted==3 && quotaSkip.Skipped==3 && quotaSkip.ErrorRowsSkipped==1,
    "one erroneous quota source row skips all three categories");
var globalSkip=await DataImportService.EvaluateWithErrorSkipping(skipPayload,async input=>
{
    var result=await SkipFixture(input);
    return result with {Issues=[..result.Issues,new(0,"File","","","ERROR","global failure")]};
});
Check(!globalSkip.CanCommit,"errors without a skippable source row still block commit");
var changedSkip=skipResult with {Rows=skipResult.Rows.Select(row=>row.RowNumber==2?row with {Action="INSERT"}:row).ToList()};
Check(!changedSkip.CanCommit,"commit cannot bypass error by only setting skip flag");
Check(DataImportService.Snapshot(skipResult)!=DataImportService.Snapshot(skipResult with {SkipErrorRows=false}),"skip mode is included in concurrency snapshot");
var quotaCatalog=DataImportService.Catalog.Single(item=>item.Kind=="QUOTA");
var quotaHeaders=new Dictionary<string,string> {
    ["A"]="Employee Name",["B"]="รหัสพนักงาน",["C"]="แผนก",["D"]="Year",
    ["E"]="ลาป่วยทั้งหมด (ชม.)",["F"]="ลาป่วยใช้แล้ว (ชม.)",["G"]="ลาป่วยเหลือ (ชม.)",
    ["H"]="พักร้อนทั้งหมด (ชม.)",["I"]="พักร้อนใช้แล้ว (ชม.)",["J"]="พักร้อนเหลือ (ชม.)",
    ["K"]="ลากิจทั้งหมด (ชม.)",["L"]="ลาไม่รับเงินเดือนใช้แล้ว (ชม.)",["M"]="ลากิจเหลือ (ชม.)",
    ["N"]="อื่นๆ ทั้งหมด (ชม.)",["O"]="อื่นๆ ใช้แล้ว (ชม.)",["P"]="อื่นๆ เหลือ (ชม.)",["Q"]="UNID"
};
var quotaDefaults=quotaCatalog.Fields.ToDictionary(field=>field.Key,field=>field.Label);
quotaDefaults["EmployeeName"]="Employee Name";quotaDefaults["QuotaYear"]="Year";quotaDefaults["SourceReference"]="UNID";
var quotaColumns=ImportColumnMatching.Match(quotaCatalog.Fields,quotaDefaults,quotaHeaders);
Check(quotaCatalog.Fields.Where(field=>field.Required).All(field=>quotaColumns[field.Key].Length>0),"wide quota source headers match all required fields");
Check(quotaColumns["PersonalUsed"]=="L","personal usage maps legacy unpaid usage header");
Check(!quotaColumns.Values.Any(column=>column is "N" or "O" or "P"),"combined Other quota columns are excluded");
if(args.Length==2 && args[0]=="--quota-workbook")
{
    var quotaSheet=DataImportWorkbook.Read(Path.GetFileName(args[1]),Convert.ToBase64String(File.ReadAllBytes(args[1]))).Single();
    var matched=ImportColumnMatching.Match(quotaCatalog.Fields,quotaDefaults,quotaSheet.Rows[0].Cells);
    Check(quotaCatalog.Fields.Where(field=>field.Required).All(field=>matched[field.Key].Length>0),"supplied quota workbook headers match");
    var quotaRows=quotaSheet.Rows.Skip(1).Where(row=>!string.IsNullOrWhiteSpace(row.Cells.GetValueOrDefault(matched["EmployeeCode"]))).ToList();
    Check(quotaRows.Count==956,"supplied quota workbook contains 956 employees");
    Check(quotaRows.All(row=>new[]{"Sick","Vacation","Personal"}.All(prefix=>
        decimal.Parse(row.Cells[matched[prefix+"Total"]],CultureInfo.InvariantCulture)-
        decimal.Parse(row.Cells[matched[prefix+"Used"]],CultureInfo.InvariantCulture)==
        decimal.Parse(row.Cells[matched[prefix+"Remaining"]],CultureInfo.InvariantCulture))),"supplied quota totals reconcile for three included types");
}
else if(args.Length>0)
{
    var data=DataImportWorkbook.Read(Path.GetFileName(args[0]),Convert.ToBase64String(File.ReadAllBytes(args[0])));
    Check(data.Count==1&&data[0].Name=="LeaveApprove","supplied source sheet read");
    var rows=data[0].Rows.Where(r=>r.RowNumber>2).ToList();
    Check(rows.Count==1396,"supplied workbook has 1396 data rows");
    Check(rows.Single(r=>r.RowNumber==1061).Cells["O"]=="8.0"&&rows.Single(r=>r.RowNumber==1061).Cells["P"]=="104","daily hours and document totals remain distinct");
    Check(rows.Single(r=>r.RowNumber==348).Cells["O"]=="0","invalid source duration remains visible for validation");
}
Console.WriteLine($"{passed} checks passed. No database connections or source workbook changes.");
