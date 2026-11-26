BEGIN;

INSERT INTO public.system_master_items
    (category_code, item_code, name_th, name_en, display_order, is_active)
VALUES
    ('REPORTING_TO_TYPE', 'LEAVE_APPROVE', 'Reporting To (Leave Approve)', 'Reporting To (Leave Approve)', 10, TRUE),
    ('REPORTING_TO_TYPE', 'ADD_ACTICAL_APPROVE', 'Reporting To (Add Actical Approve)', 'Reporting To (Add Actical Approve)', 20, TRUE)
ON CONFLICT DO NOTHING;

CREATE TABLE IF NOT EXISTS public.employee_reporting_to
(
    employee_id BIGINT NOT NULL REFERENCES public.employees(id) ON DELETE CASCADE,
    reporting_type_id BIGINT NOT NULL REFERENCES public.system_master_items(id),
    approver_employee_id BIGINT NOT NULL REFERENCES public.employees(id),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (employee_id, reporting_type_id)
);

CREATE INDEX IF NOT EXISTS ix_employee_reporting_to_approver
    ON public.employee_reporting_to(approver_employee_id);

-- Keep the existing leave-approval workflow as the source of truth during migration.
-- Changes from imports, direct edits, and approved edit requests all update this mapping.
CREATE OR REPLACE FUNCTION public.sync_leave_approver_reporting_to()
RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    type_id BIGINT;
    approver_id BIGINT;
BEGIN
    SELECT id INTO type_id FROM public.system_master_items
    WHERE category_code = 'REPORTING_TO_TYPE' AND item_code = 'LEAVE_APPROVE';
    IF type_id IS NULL THEN
        RETURN NEW;
    END IF;

    SELECT id INTO approver_id FROM public.employees
    WHERE employee_code = NULLIF(BTRIM(NEW.leave_approver_employee_id), '');

    IF approver_id IS NULL THEN
        DELETE FROM public.employee_reporting_to
        WHERE employee_id = NEW.employee_id AND reporting_type_id = type_id;
    ELSE
        INSERT INTO public.employee_reporting_to
            (employee_id, reporting_type_id, approver_employee_id)
        VALUES (NEW.employee_id, type_id, approver_id)
        ON CONFLICT (employee_id, reporting_type_id)
        DO UPDATE SET approver_employee_id = EXCLUDED.approver_employee_id,
                      updated_at = CURRENT_TIMESTAMP;
    END IF;
    RETURN NEW;
END;
$$;

DROP TRIGGER IF EXISTS trg_sync_leave_approver_reporting_to ON public.employee_company_info;
CREATE TRIGGER trg_sync_leave_approver_reporting_to
AFTER INSERT OR UPDATE OF leave_approver_employee_id ON public.employee_company_info
FOR EACH ROW EXECUTE FUNCTION public.sync_leave_approver_reporting_to();

INSERT INTO public.employee_reporting_to
    (employee_id, reporting_type_id, approver_employee_id)
SELECT company.employee_id, item.id, approver.id
FROM public.employee_company_info company
JOIN public.system_master_items item
    ON item.category_code = 'REPORTING_TO_TYPE' AND item.item_code = 'LEAVE_APPROVE'
JOIN public.employees approver
    ON approver.employee_code = BTRIM(company.leave_approver_employee_id)
ON CONFLICT (employee_id, reporting_type_id)
DO UPDATE SET approver_employee_id = EXCLUDED.approver_employee_id,
              updated_at = CURRENT_TIMESTAMP;

COMMIT;
