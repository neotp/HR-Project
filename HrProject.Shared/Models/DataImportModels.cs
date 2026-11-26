namespace HrProject.Shared.Models;

public sealed record ImportFieldDto(string Key, string Label, bool Required, string Format);
public sealed record ImportCatalogDto(string Kind, string Label, IReadOnlyList<ImportFieldDto> Fields);
public sealed record ImportFileRequest(string FileName, string ContentBase64);
public sealed record ImportSourceRow(int RowNumber, Dictionary<string, string> Cells);
public sealed record ImportSheetDto(string Name, int DataRows, IReadOnlyList<ImportSourceRow> SampleRows);
public sealed record ImportWorkbookDto(IReadOnlyList<ImportSheetDto> Sheets);
public sealed record ImportPreviewRequest(
    string Kind, string FileName, string ContentBase64, string SheetName, int HeaderRow,
    Dictionary<string, string> Columns, string SourceSystem = "Legacy",
    string EmployeeMode = "UPDATE", bool OverwriteBlank = false,
    Dictionary<string, Dictionary<string, string>>? ValueMappings = null, bool LeaveHistoryOnly = false,
    string ProductPeriod = "", string ProductMode = "", bool SkipErrorRows = false);
public sealed record ImportIssueDto(int RowNumber, string Field, string Column, string Value, string Severity, string Message);
public sealed record ImportChangeDto(string Field, string Before, string After);
public sealed record ImportResultRowDto(int RowNumber, string Key, string Action,
    Dictionary<string, string> Values, IReadOnlyList<ImportChangeDto> Changes);
public sealed record ImportQuotaImpactDto(string EmployeeCode, string LeaveType, int Year, decimal Hours, decimal AvailableHours);
public sealed record ImportPreviewDto(Guid BatchId, int Total, int Inserted, int Updated, int Skipped,
    IReadOnlyList<ImportIssueDto> Issues, IReadOnlyList<ImportResultRowDto> Rows,
    IReadOnlyList<ImportQuotaImpactDto> QuotaImpact, bool SkipErrorRows = false, int ErrorRowsSkipped = 0)
{
    public bool CanCommit => Total > 0 && Inserted + Updated > 0 && Issues.Where(issue => issue.Severity == "ERROR")
        .All(issue => SkipErrorRows && Rows.Any(row => row.RowNumber == issue.RowNumber)
            && Rows.Where(row => row.RowNumber == issue.RowNumber).All(row => row.Action == "SKIP"));
}
public sealed record ImportBatchDto(Guid Id, string Kind, string FileName, string SheetName,
    string Actor, DateTimeOffset CreatedAt, string Status, int Total, int Inserted, int Updated, int Skipped);
public sealed record ImportCommitRequest(bool AcceptWarnings = false);
public sealed record ImportColumnDefaultsDto(string Kind, Dictionary<string,string> Columns,
    long Version = 0, string? UpdatedBy = null, DateTimeOffset? UpdatedAt = null);
public sealed record SaveImportColumnDefaultsRequest(Dictionary<string,string> Columns, long Version);
