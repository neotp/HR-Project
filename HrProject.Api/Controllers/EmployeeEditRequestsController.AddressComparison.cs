using HrProject.Shared.Models;
using static HrProject.Shared.Models.EmployeeEditAddressFields;

namespace HrProject.Api.Controllers;

public sealed partial class EmployeeEditRequestsController
{
    private static readonly AddressGroup CurrentAddress = new("ที่อยู่ปัจจุบัน", "personal.currentAddress", "personal.residence");
    private static readonly AddressGroup IdCardAddress = new("ที่อยู่ตามบัตรประชาชน", "personal.idCardAddress", "personal.idCard", IdCardLink);
    private static readonly AddressGroup HouseAddress = new("ที่อยู่ตามทะเบียนบ้าน", "personal.houseRegistrationAddress",
        "personal.houseRegistration", HouseCurrentLink, HouseIdCardLink);

    private async Task<EmployeeEditRequestDto> AddAddressComparisonAsync(EmployeeEditRequestDto request, CancellationToken token)
    {
        await using var command = dataSource.CreateCommand("SELECT id FROM public.employees WHERE employee_code = @code");
        command.Parameters.AddWithValue("code", request.EmployeeId);
        if (await command.ExecuteScalarAsync(token) is not long employeeId) return request;

        var employee = new Employee { Id = checked((int)employeeId) };
        await EmployeesController.LoadPersonal(dataSource, employee, token);
        return request with { DisplayChanges = BuildAddressComparison(request.Changes, employee) };
    }

    internal static IReadOnlyList<EmployeeFieldChangeDto> BuildAddressComparison(
        IReadOnlyList<EmployeeFieldChangeDto> changes, Employee current)
    {
        var edits = changes.Where(change => IsAddress(change.FieldKey))
            .GroupBy(change => change.FieldKey, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        var display = changes.Where(change => !IsAddress(change.FieldKey)).ToList();

        string Read(string key, bool requested) => edits.TryGetValue(key, out var edit)
            ? requested ? edit.NewValue : edit.OldValue
            : EmployeesController.ReadPersonalEditField(current, key);

        bool Linked(string key, bool requested) => bool.TryParse(Read(key, requested), out var value) && value;
        string Address(AddressGroup group, bool requested) => string.Join("\n", group.Fields.Select(field =>
        {
            var value = Read(field.Key, requested)?.Trim();
            return $"{field.Label} : {(string.IsNullOrEmpty(value) ? "–" : value)}";
        }));
        string Card(bool requested) => Address(Linked(IdCardLink, requested) ? CurrentAddress : IdCardAddress, requested);
        string House(bool requested)
        {
            // Approval treats selecting one of the two sources as clearing the other.
            var linkToIdCard = Linked(HouseIdCardLink, requested);
            var linkToCurrent = Linked(HouseCurrentLink, requested);
            if (requested)
            {
                var selectedLink = changes.LastOrDefault(change =>
                    change.FieldKey is HouseIdCardLink or HouseCurrentLink &&
                    bool.TryParse(change.NewValue, out var enabled) && enabled);
                if (selectedLink is not null)
                    return selectedLink.FieldKey == HouseIdCardLink ? Card(true) : Address(CurrentAddress, true);
            }
            if (linkToCurrent) return Address(CurrentAddress, requested);
            return linkToIdCard ? Card(requested) : Address(HouseAddress, requested);
        }

        AddComparison(CurrentAddress, Address(CurrentAddress, false), Address(CurrentAddress, true));
        AddComparison(IdCardAddress, Card(false), Card(true));
        AddComparison(HouseAddress, House(false), House(true));
        return display;

        void AddComparison(AddressGroup group, string before, string after)
        {
            if (before != after || group.Keys.Any(edits.ContainsKey))
                display.Add(new(group.Fields[0].Key, group.Label, before, after));
        }
    }

    private sealed class AddressGroup(string label, string addressKey, string prefix, params string[] links)
    {
        public string Label { get; } = label;
        public (string Key, string Label)[] Fields { get; } =
        [
            (addressKey, "ที่อยู่"),
            (prefix + "Subdistrict", "ตำบล/แขวง"),
            (prefix + "District", "อำเภอ/เขต"),
            (prefix + "Province", "จังหวัด"),
            (prefix + "PostalCode", "รหัสไปรษณีย์")
        ];
        public IEnumerable<string> Keys => Fields.Select(field => field.Key).Concat(links);
    }
}
