ALTER TABLE public.employee_company_info
    ADD COLUMN IF NOT EXISTS email2 VARCHAR(320);

-- The login identity continues to use employee_basic_info.email_address.
