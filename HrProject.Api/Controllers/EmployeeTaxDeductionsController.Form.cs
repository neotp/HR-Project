using Microsoft.AspNetCore.Mvc;
using HrProject.Shared.Models;
using Npgsql;

namespace HrProject.Api.Controllers;

public sealed partial class EmployeeTaxDeductionsController
{
    private const int AttachmentRequestLimit = 22 * 1024 * 1024;

    [HttpGet("employee/{employeeId:int}/{year:int}/attachments/{attachmentId:long}")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> DownloadAttachment(int employeeId, int year, long attachmentId,
        CancellationToken token)
    {
        if (!await CanViewEmployee(await ResolveAuthenticatedEmployeeId(token), employeeId, token)) return Forbid();
        await using var command = dataSource.CreateCommand("""
            SELECT attachment.file_name, attachment.content_type, attachment.content
            FROM public.employee_tax_deduction_attachments attachment
            JOIN public.employee_tax_deduction_declarations declaration ON declaration.id=attachment.declaration_id
            WHERE attachment.id=@id AND declaration.employee_id=@employee_id AND declaration.tax_year=@year
            """);
        command.Parameters.AddWithValue("id", attachmentId);
        command.Parameters.AddWithValue("employee_id", employeeId);
        command.Parameters.AddWithValue("year", year);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return NotFound();
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(reader.GetFieldValue<byte[]>(2), reader.GetString(1), reader.GetString(0));
    }

    private async Task<List<EmployeeTaxAttachment>> GetAttachments(long declarationId, CancellationToken token)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT id, file_name, octet_length(content)
            FROM public.employee_tax_deduction_attachments WHERE declaration_id=@id ORDER BY id
            """);
        command.Parameters.AddWithValue("id", declarationId);
        await using var reader = await command.ExecuteReaderAsync(token);
        var files = new List<EmployeeTaxAttachment>();
        while (await reader.ReadAsync(token)) files.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetInt32(2)));
        return files;
    }

    private static string? ValidateFormDetails(EmployeeTaxDeductionDto request, bool confirm)
    {
        if (request.FormDetails is not { } form) return null;
        if (form.MarriagePeriod is not ("" or "FULL_YEAR" or "MARRIED" or "DIVORCED" or "DECEASED"))
            return "กรุณาเลือกสถานภาพการสมรสระหว่างปีให้ถูกต้อง";
        if (form.StudyingChildCount is < 0 || form.NonStudyingChildCount is < 0)
            return "จำนวนบุตรต้องไม่น้อยกว่า 0";
        if (form.StudyingChildCount.HasValue || form.NonStudyingChildCount.HasValue)
        {
            form.StudyingChildCount ??= 0;
            form.NonStudyingChildCount ??= 0;
            var total = (long)form.StudyingChildCount.Value + form.NonStudyingChildCount.Value;
            if (total > int.MaxValue) return "จำนวนบุตรรวมเกินจำนวนที่รองรับ";
            request.ChildCount = (int)total;
        }
        if (form.StandardChildDeductionCount is < 0 ||
            (confirm && form.StandardChildDeductionCount.HasValue &&
             (long)form.StandardChildDeductionCount.Value + request.ChildBornFrom2018Count > request.ChildCount))
            return "จำนวนบุตรที่ใช้สิทธิ์ต้องไม่เกินจำนวนบุตรทั้งหมด";

        (bool Supports, EmployeeTaxParentDetails Parent, string Label)[] parents =
        [
            (request.SupportsFather, form.Father, "บิดา"),
            (request.SupportsMother, form.Mother, "มารดา"),
            (request.SupportsSpouseFather, form.SpouseFather, "บิดาคู่สมรส"),
            (request.SupportsSpouseMother, form.SpouseMother, "มารดาคู่สมรส")
        ];
        foreach (var (supports, parent, label) in parents)
        {
            if (parent is null) return "ข้อมูลบิดามารดาไม่ถูกต้อง";
            parent.Name = parent.Name?.Trim() ?? "";
            if (parent.Name.Length > 300) return $"กรุณากรอกชื่อ{label}ไม่เกิน 300 ตัวอักษร";
            parent.ClaimsHealthInsurance |= parent.HealthInsuranceAmount > 0;
            parent.NationalId = supports || parent.ClaimsHealthInsurance ? parent.NationalId?.Trim() ?? "" : "";
            if ((parent.NationalId.Length > 0 || (confirm && (supports || parent.ClaimsHealthInsurance))) &&
                (parent.NationalId.Length != 13 || !parent.NationalId.All(char.IsAsciiDigit)))
                return $"กรุณากรอกเลขประจำตัวประชาชน{label}ให้ครบ 13 หลัก";
        }

        decimal[] amounts = [form.SpouseLifeInsuranceAmount, form.AnnualLifeInsuranceAmount,
            form.AnnuityInsuranceAmount, form.NationalSavingsFundAmount,
            form.GovernmentPensionFundAmount, form.PrivateSchoolTeacherFundAmount, form.RmfAmount, form.LtfAmount,
            form.SsfAmount, form.SsfExtraAmount, form.ThaiEsgAmount,
            form.MortgageInterestAmount, form.MaternityExpenseAmount, form.EducationDonationAmount,
            form.PoliticalPartyDonationAmount, form.SocialEnterpriseInvestmentAmount, form.DisabledDependentDeductionAmount,
            form.TravelDeductionAmount, form.FirstHomeDeductionAmount, form.GeneralEReceiptAmount,
            form.OtopEReceiptAmount, form.ShopDeeMeeKuenAmount,
            form.Father.HealthInsuranceAmount, form.Mother.HealthInsuranceAmount,
            form.SpouseFather.HealthInsuranceAmount, form.SpouseMother.HealthInsuranceAmount];
        if (amounts.Any(value => value is < 0 or > 999_999_999_999.99m || decimal.Round(value, 2) != value))
            return "กรุณาตรวจสอบจำนวนเงินให้ถูกต้องและกรอกทศนิยมไม่เกิน 2 ตำแหน่ง";
        form.TaxPaymentMethod = form.TaxPaymentMethod?.Trim() ?? "";
        form.SpecialTaxType = form.SpecialTaxType?.Trim() ?? "";
        if (form.TaxPaymentMethod.Length > 100 || form.SpecialTaxType.Length > 100)
            return "กรุณากรอกการจ่ายภาษีและประเภทภาษีพิเศษไม่เกิน 100 ตัวอักษร";
        if (new[] { form.RmfSeller, form.LtfSeller, form.OtherDonationDescription }.Any(x => x?.Length > 300))
            return "กรุณาระบุชื่อผู้ขายหรือรายละเอียดเงินบริจาคไม่เกิน 300 ตัวอักษร";
        return null;
    }

    private static string? ValidateNewAttachments(IReadOnlyList<EmployeeTaxAttachmentUpload>? attachments)
    {
        if (attachments is null) return null;
        if (attachments.Count > 5) return "แนบหลักฐานได้สูงสุด 5 ไฟล์";
        foreach (var file in attachments)
        {
            if (file is null || string.IsNullOrWhiteSpace(file.FileName) || file.FileName.Length > 255 ||
                file.FileName.Any(c => char.IsControl(c) || c is '/' or '\\') ||
                file.Content is not { Length: > 0 and <= 3 * 1024 * 1024 } || AttachmentContentType(file) is null)
                return "รองรับหลักฐาน PDF, JPG และ PNG ขนาดไม่เกิน 3 MB ต่อไฟล์";
        }
        return null;
    }

    private static string? AttachmentContentType(EmployeeTaxAttachmentUpload file) =>
        Path.GetExtension(file.FileName).ToLowerInvariant() switch
        {
            ".pdf" when file.Content.AsSpan().StartsWith("%PDF-"u8) => "application/pdf",
            ".jpg" or ".jpeg" when file.Content.AsSpan().StartsWith(new byte[] { 0xff, 0xd8, 0xff }) => "image/jpeg",
            ".png" when file.Content.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) => "image/png",
            _ => null
        };

    private static async Task<string?> SaveAttachments(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long declarationId, EmployeeTaxDeductionDto request, string actor, CancellationToken token)
    {
        if (request.RemovedAttachmentIds is { Count: > 0 } removed)
        {
            await using var delete = new NpgsqlCommand("""
                DELETE FROM public.employee_tax_deduction_attachments
                WHERE declaration_id=@id AND id=ANY(@removed)
                """, connection, transaction);
            delete.Parameters.AddWithValue("id", declarationId);
            delete.Parameters.AddWithValue("removed", removed.Distinct().ToArray());
            if (await delete.ExecuteNonQueryAsync(token) != removed.Distinct().Count())
                return "รายการหลักฐานเปลี่ยนไป กรุณาโหลดข้อมูลใหม่ก่อนบันทึก";
        }

        if (request.NewAttachments is not { Count: > 0 } added) return null;
        await using var count = new NpgsqlCommand("""
            SELECT count(*) FROM public.employee_tax_deduction_attachments WHERE declaration_id=@id
            """, connection, transaction);
        count.Parameters.AddWithValue("id", declarationId);
        if ((long)(await count.ExecuteScalarAsync(token))! + added.Count > 5)
            return "แนบหลักฐานได้สูงสุด 5 ไฟล์";

        foreach (var file in added)
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO public.employee_tax_deduction_attachments(declaration_id,file_name,content_type,content,uploaded_by)
                VALUES (@id,@name,@type,@content,@actor)
                """, connection, transaction);
            insert.Parameters.AddWithValue("id", declarationId);
            insert.Parameters.AddWithValue("name", file.FileName);
            insert.Parameters.AddWithValue("type", AttachmentContentType(file)!);
            insert.Parameters.AddWithValue("content", file.Content);
            insert.Parameters.AddWithValue("actor", actor);
            await insert.ExecuteNonQueryAsync(token);
        }
        return null;
    }
}
