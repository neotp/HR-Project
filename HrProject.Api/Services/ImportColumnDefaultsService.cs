using System.Text.Json;
using HrProject.Shared.Models;
using Npgsql;

namespace HrProject.Api.Services;

public sealed class ImportColumnDefaultsService(NpgsqlDataSource dataSource)
{
    public async Task<IReadOnlyList<ImportColumnDefaultsDto>> GetAll(CancellationToken token)
    {
        await using var connection=await dataSource.OpenConnectionAsync(token);
        var result=new List<ImportColumnDefaultsDto>();
        foreach(var catalog in DataImportService.Catalog)result.Add(await Read(connection,null,catalog,token));
        return result;
    }

    public async Task<ImportColumnDefaultsDto> Get(string kind,CancellationToken token)
    {
        var catalog=DataImportService.Catalog.FirstOrDefault(c=>c.Kind==kind)??throw new InvalidDataException("ประเภทข้อมูลไม่ถูกต้อง");
        await using var connection=await dataSource.OpenConnectionAsync(token);
        return await Read(connection,null,catalog,token);
    }

    internal static Dictionary<string,string> Normalize(ImportCatalogDto catalog,IReadOnlyDictionary<string,string> columns)
    {
        if(columns.Keys.Any(key=>catalog.Fields.All(f=>f.Key!=key)))throw new InvalidDataException("พบฟิลด์ที่ไม่รองรับในค่าเริ่มต้น");
        var normalized=new Dictionary<string,string>();
        foreach(var field in catalog.Fields)
        {
            var name=columns.TryGetValue(field.Key,out var configured)?configured?.Trim()??"":field.Key;
            if(name.Length>500 || name.Any(c=>char.IsControl(c)&&c is not ('\r' or '\n' or '\t')))
                throw new InvalidDataException($"ชื่อคอลัมน์ของ {field.Label} ต้องไม่เกิน 500 ตัวอักษร และไม่มีอักขระควบคุม");
            if(field.Required&&name.Length==0)throw new InvalidDataException($"กรุณาระบุชื่อคอลัมน์เริ่มต้นของ {field.Label}");
            normalized[field.Key]=name;
        }
        return normalized;
    }

    public async Task<ImportColumnDefaultsDto?> Save(string kind,SaveImportColumnDefaultsRequest request,string actor,CancellationToken token)
    {
        var catalog=DataImportService.Catalog.FirstOrDefault(c=>c.Kind==kind)??throw new InvalidDataException("ประเภทข้อมูลไม่ถูกต้อง");
        var columns=Normalize(catalog,request.Columns);
        await using var connection=await dataSource.OpenConnectionAsync(token);
        await using var transaction=await connection.BeginTransactionAsync(token);
        await using(var gate=new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtext(@key))",connection,transaction))
        {gate.Parameters.AddWithValue("key","DATA_IMPORT_DEFAULTS:"+kind);await gate.ExecuteNonQueryAsync(token);}
        var current=await Read(connection,transaction,catalog,token);
        if(current.Version!=request.Version)return null;
        await using var save=new NpgsqlCommand("""
            INSERT INTO public.data_import_column_defaults(kind,columns_json,version,updated_by)
            VALUES(@kind,CAST(@columns AS jsonb),1,@actor)
            ON CONFLICT(kind) DO UPDATE SET columns_json=EXCLUDED.columns_json,
                version=data_import_column_defaults.version+1,updated_by=EXCLUDED.updated_by,updated_at=CURRENT_TIMESTAMP
            WHERE data_import_column_defaults.version=@version
            RETURNING version,updated_at
            """,connection,transaction);
        save.Parameters.AddWithValue("kind",kind);save.Parameters.AddWithValue("columns",JsonSerializer.Serialize(columns));
        save.Parameters.AddWithValue("actor",actor);save.Parameters.AddWithValue("version",request.Version);
        long version;DateTimeOffset stamp;
        await using(var reader=await save.ExecuteReaderAsync(token))
        {
            if(!await reader.ReadAsync(token))return null;
            version=reader.GetInt64(0);stamp=reader.GetFieldValue<DateTimeOffset>(1);
        }
        await transaction.CommitAsync(token);
        return new(kind,columns,version,actor,stamp);
    }

    private static async Task<ImportColumnDefaultsDto> Read(NpgsqlConnection connection,NpgsqlTransaction? transaction,
        ImportCatalogDto catalog,CancellationToken token)
    {
        await using var command=new NpgsqlCommand("SELECT columns_json::text,version,updated_by,updated_at FROM public.data_import_column_defaults WHERE kind=@kind",connection,transaction);
        command.Parameters.AddWithValue("kind",catalog.Kind);
        await using var reader=await command.ExecuteReaderAsync(token);
        var columns=catalog.Fields.ToDictionary(field=>field.Key,field=>field.Key);
        if (catalog.Kind == "QUOTA")
        {
            foreach (var field in catalog.Fields) columns[field.Key] = field.Label;
            columns["EmployeeName"] = "Employee Name";
            columns["QuotaYear"] = "Year";
            columns["SourceReference"] = "UNID";
        }
        if (catalog.Kind == "PRODUCT_TARGET")
        {
            columns["EmployeeCode"] = "Code";
            columns["ProductBu"] = "BU";
            columns["CommGroup"] = "Commgrp Target";
            columns["CommGroupTargetKey"] = "Commgrp Target Key";
        }
        if(!await reader.ReadAsync(token))return new(catalog.Kind,columns);
        var saved=JsonSerializer.Deserialize<Dictionary<string,string>>(reader.GetString(0))??[];
        foreach(var field in catalog.Fields)if(saved.TryGetValue(field.Key,out var name))columns[field.Key]=name;
        return new(catalog.Kind,columns,reader.GetInt64(1),reader.GetString(2),reader.GetFieldValue<DateTimeOffset>(3));
    }
}
