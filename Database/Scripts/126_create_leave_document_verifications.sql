BEGIN;

CREATE TABLE IF NOT EXISTS public.leave_document_verifications
(
    leave_document_id       BIGINT PRIMARY KEY REFERENCES public.leave_documents(id) ON DELETE CASCADE,
    verified_by_employee_id VARCHAR(50)  NOT NULL,
    verified_by_name        VARCHAR(200) NOT NULL,
    verified_at             TIMESTAMPTZ  NOT NULL DEFAULT CURRENT_TIMESTAMP
);

COMMIT;
