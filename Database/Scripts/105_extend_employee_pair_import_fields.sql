BEGIN;

ALTER TABLE public.employee_family_info
    ADD COLUMN IF NOT EXISTS marriage_registration_district VARCHAR(200),
    ADD COLUMN IF NOT EXISTS spouse_taxpayer_identification_number VARCHAR(50);

ALTER TABLE public.employee_tax_deduction_declarations
    ADD COLUMN IF NOT EXISTS marriage_registration_district VARCHAR(200),
    ADD COLUMN IF NOT EXISTS spouse_taxpayer_identification_number VARCHAR(50),
    ADD COLUMN IF NOT EXISTS tax_filing_district VARCHAR(200),
    ADD COLUMN IF NOT EXISTS uneducated_child_count INTEGER NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS studying_child_count INTEGER NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS loan_interest_amount NUMERIC(14,2) NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS housing_loan_interest_amount NUMERIC(14,2) NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS father_deduction_amount NUMERIC(14,2) NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS father_national_id VARCHAR(30),
    ADD COLUMN IF NOT EXISTS mother_deduction_amount NUMERIC(14,2) NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS mother_national_id VARCHAR(30),
    ADD COLUMN IF NOT EXISTS spouse_father_deduction_amount NUMERIC(14,2) NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS spouse_father_national_id VARCHAR(30),
    ADD COLUMN IF NOT EXISTS spouse_mother_deduction_amount NUMERIC(14,2) NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS spouse_mother_national_id VARCHAR(30);

COMMIT;
