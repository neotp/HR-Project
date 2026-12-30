namespace HrProject.Shared.Models;

public sealed class EmployeeTaxDeductionDto
{
    public long? Id { get; set; }
    public int EmployeeId { get; set; }
    public string EmployeeCode { get; set; } = string.Empty;
    public string EmployeeName { get; set; } = string.Empty;
    public string EmployeeThaiName { get; set; } = string.Empty;
    public string EmployeeEnglishName { get; set; } = string.Empty;
    public string Department { get; set; } = string.Empty;
    public int TaxYear { get; set; }
    public string Status { get; set; } = "DRAFT";
    public string MaritalStatus { get; set; } = string.Empty;
    public bool? IsMarriageRegistered { get; set; }
    public string SpouseName { get; set; } = string.Empty;
    public bool? SpouseHasIncome { get; set; }
    public string SpouseNationalId { get; set; } = string.Empty;
    public int ChildCount { get; set; }
    public int ChildBornFrom2018Count { get; set; }
    public int DisabledDependentCount { get; set; }
    public bool SupportsFather { get; set; }
    public bool SupportsMother { get; set; }
    public bool SupportsSpouseFather { get; set; }
    public bool SupportsSpouseMother { get; set; }
    public decimal LifeInsuranceAmount { get; set; }
    public decimal HealthInsuranceAmount { get; set; }
    public decimal ParentHealthInsuranceAmount { get; set; }
    public decimal ProvidentFundAmount { get; set; }
    public decimal RetirementFundAmount { get; set; }
    public decimal SocialSecurityAmount { get; set; }
    public decimal InvestmentDeductionAmount { get; set; }
    public decimal DonationAmount { get; set; }
    public string OtherDeductionDescription { get; set; } = string.Empty;
    public decimal OtherDeductionAmount { get; set; }
    public string Note { get; set; } = string.Empty;
    public DateTimeOffset? ConfirmedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public string EmployerName { get; set; } = string.Empty;
    public string TaxpayerId { get; set; } = string.Empty;
    public string TaxpayerAddress { get; set; } = string.Empty;
    public EmployeeTaxFormDetails? FormDetails { get; set; }
    public IReadOnlyList<EmployeeTaxAttachment> Attachments { get; set; } = [];
    public IReadOnlyList<EmployeeTaxAttachmentUpload>? NewAttachments { get; set; }
    public IReadOnlyList<long>? RemovedAttachmentIds { get; set; }
}

public sealed class EmployeeTaxFormDetails
{
    public string TaxPaymentMethod { get; set; } = string.Empty;
    public string SpecialTaxType { get; set; } = string.Empty;
    public string MarriagePeriod { get; set; } = string.Empty;
    public int? StudyingChildCount { get; set; }
    public int? NonStudyingChildCount { get; set; }
    public int? StandardChildDeductionCount { get; set; }
    public EmployeeTaxParentDetails Father { get; set; } = new();
    public EmployeeTaxParentDetails Mother { get; set; } = new();
    public EmployeeTaxParentDetails SpouseFather { get; set; } = new();
    public EmployeeTaxParentDetails SpouseMother { get; set; } = new();
    public decimal SpouseLifeInsuranceAmount { get; set; }
    public decimal AnnualLifeInsuranceAmount { get; set; }
    public decimal AnnuityInsuranceAmount { get; set; }
    public decimal NationalSavingsFundAmount { get; set; }
    public decimal GovernmentPensionFundAmount { get; set; }
    public decimal PrivateSchoolTeacherFundAmount { get; set; }
    public decimal RmfAmount { get; set; }
    public string RmfSeller { get; set; } = string.Empty;
    public decimal LtfAmount { get; set; }
    public string LtfSeller { get; set; } = string.Empty;
    public decimal SsfAmount { get; set; }
    public decimal SsfExtraAmount { get; set; }
    public decimal ThaiEsgAmount { get; set; }
    public decimal MortgageInterestAmount { get; set; }
    public decimal MaternityExpenseAmount { get; set; }
    public decimal EducationDonationAmount { get; set; }
    public decimal PoliticalPartyDonationAmount { get; set; }
    public decimal SocialEnterpriseInvestmentAmount { get; set; }
    public decimal DisabledDependentDeductionAmount { get; set; }
    public decimal TravelDeductionAmount { get; set; }
    public decimal FirstHomeDeductionAmount { get; set; }
    public decimal GeneralEReceiptAmount { get; set; }
    public decimal OtopEReceiptAmount { get; set; }
    public decimal ShopDeeMeeKuenAmount { get; set; }
    public string OtherDonationDescription { get; set; } = string.Empty;
}

public sealed class EmployeeTaxParentDetails
{
    public string Name { get; set; } = string.Empty;
    public string NationalId { get; set; } = string.Empty;
    public bool ClaimsHealthInsurance { get; set; }
    public decimal HealthInsuranceAmount { get; set; }
}

public sealed record EmployeeTaxAttachment(long Id, string FileName, long SizeBytes);
public sealed record EmployeeTaxAttachmentUpload(string FileName, byte[] Content);

public sealed record EmployeeTaxDeductionHistoryDto(
    long Id,
    string Action,
    string Status,
    string ChangedByName,
    DateTimeOffset ChangedAt);

