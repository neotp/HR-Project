BEGIN;

ALTER TABLE public.employee_personal_info
    ADD COLUMN IF NOT EXISTS emergency_contact_province VARCHAR(150),
    ADD COLUMN IF NOT EXISTS emergency_contact_district VARCHAR(150),
    ADD COLUMN IF NOT EXISTS emergency_contact_subdistrict VARCHAR(150),
    ADD COLUMN IF NOT EXISTS emergency_contact_postal_code VARCHAR(20);

COMMIT;
