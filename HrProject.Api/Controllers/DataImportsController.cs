using System.IO.Compression;
using System.Text.Json;
using System.Xml;
using HrProject.Api.Services;
using HrProject.Shared.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace HrProject.Api.Controllers;

[ApiController]
[Route("api/data-imports")]
[Authorize(Policy="HrApiScope")]
[RequestSizeLimit(16 * 1024 * 1024)]
public sealed class DataImportsController(NpgsqlDataSource dataSource,PageAccessService access,
    PageActionPermissionService permissions,DataImportService imports,ImportColumnDefaultsService columnDefaults,
    ILogger<DataImportsController> logger) : ControllerBase
{
    [HttpGet("catalog")]
    public async Task<IActionResult> Catalog(CancellationToken token) => await Actor(null,token) is null ? Forbid() : Ok(DataImportService.Catalog);

    [HttpGet("column-defaults")]
    public async Task<IActionResult> ColumnDefaults(CancellationToken token)
    {
        if(await Actor(null,token) is null)return Forbid();
        return await Guard(async()=>Ok(await columnDefaults.GetAll(token)));
    }

    [HttpPut("column-defaults/{kind}")]
    public async Task<IActionResult> SaveColumnDefaults(string kind,SaveImportColumnDefaultsRequest request,CancellationToken token)
    {
        var actor=await Actor("EDIT_COLUMN_DEFAULTS",token);if(actor is null)return Forbid();
        return await Guard(async()=>
        {
            var saved=await columnDefaults.Save(kind,request,actor,token);
            return saved is null?Conflict("มีผู้แก้ไขค่าเริ่มต้นระหว่างนี้ กรุณาโหลดค่าล่าสุดก่อนบันทึกอีกครั้ง"):Ok(saved);
        });
    }

    [HttpPost("inspect")]
    public async Task<IActionResult> Inspect(ImportFileRequest request,CancellationToken token)
    {
        if(await Actor("PREVIEW",token) is null)return Forbid();
        return await Guard(()=>Task.FromResult<IActionResult>(Ok(new ImportWorkbookDto(DataImportWorkbook.Read(request.FileName,request.ContentBase64)
            .Select(sheet=>new ImportSheetDto(sheet.Name,sheet.Rows.Count,sheet.Rows.Take(20).ToList())).ToList()))));
    }

    [HttpGet("template/{kind}")]
    public async Task<IActionResult> Template(string kind,CancellationToken token)
    {
        if(await Actor("PREVIEW",token) is null)return Forbid();
        var catalog=DataImportService.Catalog.FirstOrDefault(c=>c.Kind==kind);
        if(catalog is null)return BadRequest("ประเภทข้อมูลไม่ถูกต้อง");
        return await Guard(async()=>
        {
            var saved=await columnDefaults.Get(kind,token);
            return File(DataImportWorkbook.Template(ImportColumnMatching.TemplateHeaders(catalog.Fields,saved.Columns)),
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",$"Import_{kind}_template.xlsx");
        });
    }

    [HttpPost("preview")]
    public async Task<IActionResult> Preview(ImportPreviewRequest request,CancellationToken token)
    {
        var actor=await Actor("PREVIEW",token);if(actor is null)return Forbid();
        return await Guard(async()=>Ok(await imports.Preview(request,actor,token)));
    }

    [HttpPost("{id:guid}/commit")]
    public async Task<IActionResult> Commit(Guid id,ImportCommitRequest request,CancellationToken token)
    {
        var actor=await Actor(null,token);if(actor is null)return Forbid();
        await using var cmd=dataSource.CreateCommand("SELECT kind FROM public.data_import_batches WHERE id=@id AND actor=@actor");
        cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("actor",actor);
        return await Guard(async()=>
        {
            var kind=(string?)await cmd.ExecuteScalarAsync(token);
            if(kind is null)return NotFound("ไม่พบพรีวิว");
            if(!await permissions.HasPermission(actor,"DATA_IMPORT","IMPORT_"+kind,token))return Forbid();
            Response.Headers.CacheControl="no-store";
            return Ok(await imports.Commit(id,actor,request.AcceptWarnings,token));
        });
    }

    [HttpGet("history")]
    public async Task<IActionResult> History(CancellationToken token, [FromQuery] string? status = null)
    {
        if(await Actor("VIEW_HISTORY",token) is null)return Forbid();
        if (status is not (null or "" or "COMPLETED" or "PREVIEW"))
            return BadRequest("สถานะประวัติไม่ถูกต้อง");
        return await Guard(async()=>
        {
            await using var cmd=dataSource.CreateCommand("""
                SELECT id,kind,file_name,sheet_name,actor,created_at,status,preview::text
                FROM public.data_import_batches
                WHERE (@status = '' OR status = @status)
                ORDER BY created_at DESC LIMIT 100
                """);
            cmd.Parameters.AddWithValue("status", status ?? "");
            var rows=new List<ImportBatchDto>();await using var reader=await cmd.ExecuteReaderAsync(token);
            while(await reader.ReadAsync(token))
            {
                var preview=JsonSerializer.Deserialize<ImportPreviewDto>(reader.GetString(7))!;
                rows.Add(new(reader.GetGuid(0),reader.GetString(1),reader.GetString(2),reader.GetString(3),reader.GetString(4),
                    reader.GetFieldValue<DateTimeOffset>(5),reader.GetString(6),preview.Total,preview.Inserted,preview.Updated,preview.Skipped));
            }
            return Ok(rows);
        });
    }

    [HttpGet("history/{id:guid}")]
    public async Task<IActionResult> HistoryDetail(Guid id,CancellationToken token)
    {
        if(await Actor("VIEW_HISTORY",token) is null)return Forbid();
        return await Guard(async()=>
        {
            await using var cmd=dataSource.CreateCommand("SELECT preview::text FROM public.data_import_batches WHERE id=@id");
            cmd.Parameters.AddWithValue("id",id);var json=(string?)await cmd.ExecuteScalarAsync(token);
            Response.Headers.CacheControl="no-store";
            return json is null?NotFound():Content(json,"application/json");
        });
    }

    private async Task<string?> Actor(string? action,CancellationToken token)
    {
        var actor=User.FindFirst("employee_id")?.Value;
        if(string.IsNullOrWhiteSpace(actor))
        {
            var tenant=User.FindFirst("tid")?.Value;var oid=User.FindFirst("oid")?.Value;
            if(string.IsNullOrWhiteSpace(tenant)||string.IsNullOrWhiteSpace(oid))return null;
            await using var cmd=dataSource.CreateCommand("SELECT employee_id FROM public.microsoft_accounts WHERE tenant_id=@tenant AND entra_object_id=@oid AND is_active=TRUE LIMIT 1");
            cmd.Parameters.AddWithValue("tenant",tenant);cmd.Parameters.AddWithValue("oid",oid);actor=(string?)await cmd.ExecuteScalarAsync(token);
        }
        if(string.IsNullOrWhiteSpace(actor)||!await access.HasAccess(actor,"DATA_IMPORT",token))return null;
        return action is null || await permissions.HasPermission(actor,"DATA_IMPORT",action,token)?actor:null;
    }

    private async Task<IActionResult> Guard(Func<Task<IActionResult>> action)
    {
        try{return await action();}
        catch(InvalidDataException ex){return BadRequest(ex.Message);}
        catch(Exception ex) when(ex is XmlException or FormatException or ArgumentOutOfRangeException or IndexOutOfRangeException)
        {return BadRequest("รูปแบบไฟล์หรือค่าภายในไม่ถูกต้อง กรุณาบันทึกเป็น .xlsx และแปลงสูตรเป็นค่าข้อมูล");}
        catch(PostgresException ex) when(ex.SqlState is "42P01" or "42703")
        {logger.LogWarning(ex,"Data import schema is not ready");return StatusCode(503,"โครงสร้างฐานข้อมูลยังไม่พร้อม กรุณารัน migration 113–119 และ migration ก่อนหน้าให้ครบ");}
        catch(PostgresException ex) when(ex.SqlState is "40001" or "40P01")
        {return Conflict("ข้อมูลเปลี่ยนระหว่างนำเข้า กรุณาตรวจไฟล์ใหม่แล้วลองอีกครั้ง");}
    }
}
