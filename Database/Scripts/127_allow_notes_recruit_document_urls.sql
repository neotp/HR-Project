BEGIN;

ALTER TABLE public.pre_employees
    DROP CONSTRAINT IF EXISTS ck_pre_employees_recruit_url,
    ADD CONSTRAINT ck_pre_employees_recruit_url
        CHECK (recruit_url IS NULL OR BTRIM(recruit_url) = '' OR recruit_url ~* '^(https?|notes)://');

ALTER TABLE public.employee_recruit_document_links
    DROP CONSTRAINT IF EXISTS ck_employee_recruit_document_links_url,
    ADD CONSTRAINT ck_employee_recruit_document_links_url
        CHECK (link_url ~* '^(https?|notes)://');

COMMIT;
