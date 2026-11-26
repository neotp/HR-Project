BEGIN;

ALTER TABLE public.employee_personal_info
    ADD COLUMN IF NOT EXISTS house_registration_same_as_id_card BOOLEAN NOT NULL DEFAULT FALSE;

COMMIT;
