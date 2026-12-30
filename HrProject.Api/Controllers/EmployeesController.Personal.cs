using System.Globalization;
using HrProject.Shared.Models;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace HrProject.Api.Controllers;

public sealed partial class EmployeesController
{
    private static readonly Dictionary<string, (string Label, Func<Employee, string> Read)> PersonalEditFields =
        new(StringComparer.Ordinal)
        {
            ["profileImage"] = ("รูปโปรไฟล์", employee => employee.ProfileImageDataUrl),
            ["title"] = ("คำนำหน้าชื่อ", employee => employee.Title),
            ["firstName"] = ("ชื่อ", employee => employee.FirstName),
            ["lastName"] = ("นามสกุล", employee => employee.LastName),
            ["thaiFullName"] = ("ชื่อ-นามสกุล (ไทย)", employee => employee.ThaiFullName),
            ["englishFullName"] = ("ชื่อ-นามสกุล (อังกฤษ)", employee => employee.EnglishFullName),
            ["personal.nationalId"] = ("เลขบัตรประชาชน", employee => employee.NationalId),
            ["personal.birthDate"] = ("วันเกิด", employee => ActivityValue(employee.BirthDate)),
            ["personal.gender"] = ("เพศ", employee => employee.Gender),
            ["personal.religion"] = ("ศาสนา", employee => employee.Religion),
            ["personal.bloodType"] = ("หมู่เลือด", employee => employee.BloodType),
            ["personal.idCardSameAsCurrent"] = ("ที่อยู่ตามบัตรเหมือนที่อยู่ปัจจุบัน", employee => employee.IdCardSameAsCurrent.ToString()),
            ["personal.houseRegistrationSameAsCurrent"] = ("ทะเบียนบ้านเหมือนที่อยู่ปัจจุบัน", employee => employee.HouseRegistrationSameAsCurrent.ToString()),
            ["personal.houseRegistrationSameAsIdCard"] = ("ทะเบียนบ้านเหมือนที่อยู่ตามบัตรประชาชน", employee => employee.HouseRegistrationSameAsIdCard.ToString()),
            ["personal.residenceProvince"] = ("Province of Residence (จังหวัดที่อาศัยอยู่)", employee => employee.ResidenceProvince),
            ["personal.residenceDistrict"] = ("อำเภอ / เขต", employee => employee.ResidenceDistrict),
            ["personal.residenceSubdistrict"] = ("ตำบล / แขวง", employee => employee.ResidenceSubdistrict),
            ["personal.residencePostalCode"] = ("รหัสไปรษณีย์", employee => employee.ResidencePostalCode),
            ["personal.currentAddress"] = ("ที่อยู่ปัจจุบัน", employee => employee.CurrentAddress),
            ["personal.idCardAddress"] = ("ที่อยู่ตามบัตรประชาชน", employee => employee.IdCardAddress),
            ["personal.idCardProvince"] = ("จังหวัดตามบัตรประชาชน", employee => employee.IdCardProvince),
            ["personal.idCardDistrict"] = ("อำเภอ/เขตตามบัตรประชาชน", employee => employee.IdCardDistrict),
            ["personal.idCardSubdistrict"] = ("ตำบล/แขวงตามบัตรประชาชน", employee => employee.IdCardSubdistrict),
            ["personal.idCardPostalCode"] = ("รหัสไปรษณีย์ตามบัตรประชาชน", employee => employee.IdCardPostalCode),
            ["personal.houseRegistrationAddress"] = ("ที่อยู่ตามทะเบียนบ้าน", employee => employee.HouseRegistrationAddress),
            ["personal.houseRegistrationProvince"] = ("จังหวัดตามทะเบียนบ้าน", employee => employee.HouseRegistrationProvince),
            ["personal.houseRegistrationDistrict"] = ("อำเภอ/เขตตามทะเบียนบ้าน", employee => employee.HouseRegistrationDistrict),
            ["personal.houseRegistrationSubdistrict"] = ("ตำบล/แขวงตามทะเบียนบ้าน", employee => employee.HouseRegistrationSubdistrict),
            ["personal.houseRegistrationPostalCode"] = ("รหัสไปรษณีย์ตามทะเบียนบ้าน", employee => employee.HouseRegistrationPostalCode),
            ["nickname"] = ("ชื่อเล่น", employee => employee.Nickname),
            ["personalMobile"] = ("เบอร์มือถือส่วนตัว", employee => employee.PersonalMobile),
            ["homePhone"] = ("โทรศัพท์บ้าน", employee => employee.HomePhone),
            ["internal.macAddress"] = ("MAC Address", employee => employee.MacAddress),
            ["personal.emergencyContactName"] = ("บุคคลติดต่อกรณีฉุกเฉิน", employee => employee.EmergencyContactName),
            ["personal.emergencyContactPhone"] = ("เบอร์ติดต่อฉุกเฉิน", employee => employee.EmergencyContactPhone),
            ["personal.emergencyContactAddress"] = ("ที่อยู่ผู้ติดต่อฉุกเฉิน", employee => employee.EmergencyContactAddress),
            ["personal.emergencyContactProvince"] = ("จังหวัดของผู้ติดต่อฉุกเฉิน", employee => employee.EmergencyContactProvince),
            ["personal.emergencyContactDistrict"] = ("อำเภอ / เขตของผู้ติดต่อฉุกเฉิน", employee => employee.EmergencyContactDistrict),
            ["personal.emergencyContactSubdistrict"] = ("ตำบล / แขวงของผู้ติดต่อฉุกเฉิน", employee => employee.EmergencyContactSubdistrict),
            ["personal.emergencyContactPostalCode"] = ("รหัสไปรษณีย์ของผู้ติดต่อฉุกเฉิน", employee => employee.EmergencyContactPostalCode),
        };

    internal static string ReadPersonalEditField(Employee employee, string key) =>
        PersonalEditFields[key].Read(employee);

    [HttpPut("{id:int}/direct/personal")]
    public async Task<ActionResult<Employee>> UpdatePersonal(
        int id, List<EmployeeFieldChangeDto> submitted, CancellationToken cancellationToken)
    {
        var actor = await ResolveAuthenticatedEmployeeId(cancellationToken);
        if (string.IsNullOrWhiteSpace(actor))
            return Unauthorized();
        if (!await actionPermissionService.HasPermission(actor, "EMPLOYEES", "EDIT_PERSONAL", cancellationToken))
            return StatusCode(StatusCodes.Status403Forbidden, "ไม่มีสิทธิ์แก้ไขข้อมูลส่วนบุคคลโดยตรง");

        var fieldKeys = new HashSet<string>(StringComparer.Ordinal);
        if (submitted.Count == 0 || submitted.Any(change => change is null ||
                string.IsNullOrEmpty(change.FieldKey) || !PersonalEditFields.ContainsKey(change.FieldKey) ||
                !fieldKeys.Add(change.FieldKey)))
            return BadRequest("กรุณาระบุฟิลด์ข้อมูลส่วนบุคคลที่ต้องการแก้ไข");

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await CheckEmployeeEditable(connection, transaction, cancellationToken, employeeId: id) is { } editError)
            return editError;
        var existing = await FindById(id, cancellationToken);
        if (existing is null)
            return NotFound();

        var changes = new List<EmployeeFieldChangeDto>();
        foreach (var change in submitted)
        {
            var field = PersonalEditFields[change.FieldKey];
            var oldValue = field.Read(existing);
            var newValue = change.NewValue?.Trim() ?? string.Empty;
            if (string.Equals(oldValue, newValue, StringComparison.Ordinal))
                continue;
            if (!string.Equals(oldValue, change.OldValue, StringComparison.Ordinal))
                return Conflict("ข้อมูลส่วนบุคคลมีการเปลี่ยนแปลง กรุณาเปิดหน้าพนักงานใหม่แล้วลองอีกครั้ง");

            switch (change.FieldKey)
            {
                case "profileImage" when !EmployeeEditRequestsController.IsValidProfileImage(newValue):
                    return BadRequest("รูปโปรไฟล์ไม่ถูกต้องหรือมีขนาดใหญ่เกิน 2 MB");
                case "personal.birthDate" when newValue.Length > 0 && !DateOnly.TryParseExact(
                    newValue, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _):
                    return BadRequest("วันเกิดไม่ถูกต้อง");
                case "personal.idCardSameAsCurrent":
                case "personal.houseRegistrationSameAsCurrent":
                case "personal.houseRegistrationSameAsIdCard":
                    if (!bool.TryParse(newValue, out var linked))
                        return BadRequest("ค่าการเชื่อมโยงที่อยู่ไม่ถูกต้อง");
                    newValue = linked.ToString();
                    break;
            }
            changes.Add(new EmployeeFieldChangeDto(change.FieldKey, field.Label, oldValue, newValue));
        }

        try
        {
            var queuedForLotusNotes = false;
            if (changes.Count > 0)
            {
                if (changes.Any(change => change.FieldKey.StartsWith("personal.", StringComparison.Ordinal)))
                {
                    await using var command = new NpgsqlCommand("""
                        INSERT INTO public.employee_personal_info (employee_id) VALUES (@id)
                        ON CONFLICT (employee_id) DO NOTHING
                        """, connection, transaction);
                    command.Parameters.AddWithValue("id", (long)id);
                    await command.ExecuteNonQueryAsync(cancellationToken);
                }
                if (changes.Any(change => !change.FieldKey.Contains('.')))
                {
                    await using var command = new NpgsqlCommand("""
                        INSERT INTO public.employee_basic_info (employee_id) VALUES (@id)
                        ON CONFLICT (employee_id) DO NOTHING
                        """, connection, transaction);
                    command.Parameters.AddWithValue("id", (long)id);
                    await command.ExecuteNonQueryAsync(cancellationToken);
                }

                await ApplyEmployeeChanges(connection, transaction, id, changes, cancellationToken);
                var actorName = await ResolveEmployeeName(actor, cancellationToken);
                await InsertEmployeeActivityHistory(
                    connection, transaction, id, "EMPLOYEE_PERSONAL_UPDATED", "แก้ไขข้อมูลส่วนบุคคลโดยตรง",
                    "EMPLOYEE", id, actor, actorName, cancellationToken, changes);
                queuedForLotusNotes = await QueueDirectEditForLotusNotes(
                    connection, transaction, existing, changes, cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
            if (queuedForLotusNotes) lotusNotesOutboxSignal.Notify();
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Conflict("ข้อมูลส่วนบุคคลที่แก้ไขมีค่าซ้ำในระบบ");
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.StringDataRightTruncation)
        {
            return BadRequest("ข้อมูลส่วนบุคคลบางช่องยาวเกินจำนวนตัวอักษรที่รองรับ");
        }

        return await GetById(id, cancellationToken);
    }
}
