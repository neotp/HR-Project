BEGIN;

ALTER TABLE public.leave_documents
    ADD COLUMN IF NOT EXISTS quota_exempt BOOLEAN NOT NULL DEFAULT FALSE;

DROP TRIGGER IF EXISTS trg_leave_document_quota_allocation ON public.leave_documents;
CREATE TRIGGER trg_leave_document_quota_allocation
AFTER INSERT OR UPDATE OF document_no, creator_employee_id, leave_type_id, leave_date, leave_hours, status
ON public.leave_documents
FOR EACH ROW
WHEN (NOT NEW.quota_exempt)
EXECUTE FUNCTION public.manage_leave_document_quota_allocations();

CREATE OR REPLACE FUNCTION public.track_leave_quota_master_movement()
RETURNS TRIGGER AS $$
DECLARE
    delta NUMERIC(10,2);
    used_hours NUMERIC(10,2);
BEGIN
    IF TG_OP = 'INSERT' THEN
        delta := NEW.quota_hours;
        IF delta <> 0 THEN
            INSERT INTO public.leave_quota_movements
                (leave_quota_id, employee_id, leave_type_id, quota_year,
                 movement_type, source_type, source_id, change_hours, notes,
                 action_by, action_by_name)
            VALUES
                (NEW.id, NEW.employee_id, NEW.leave_type_id, NEW.quota_year,
                 'QUOTA_CREATED', 'LEAVE_QUOTA', NEW.id, delta,
                 COALESCE(NEW.notes, 'กำหนดโควต้าวันลา'),
                 NEW.created_by, NEW.created_by_name);
        END IF;
        RETURN NEW;
    ELSIF TG_OP = 'UPDATE' THEN
        delta := NEW.quota_hours - OLD.quota_hours;
        IF delta <> 0 THEN
            INSERT INTO public.leave_quota_movements
                (leave_quota_id, employee_id, leave_type_id, quota_year,
                 movement_type, source_type, source_id, change_hours, notes,
                 action_by, action_by_name)
            VALUES
                (NEW.id, NEW.employee_id, NEW.leave_type_id, NEW.quota_year,
                 'QUOTA_ADJUSTED', 'LEAVE_QUOTA', NEW.id, delta,
                 COALESCE(NEW.notes, 'ปรับจำนวนโควต้าวันลา'),
                 NEW.updated_by, NEW.updated_by_name);
        END IF;
        RETURN NEW;
    ELSE
        SELECT COALESCE(SUM(d.leave_hours), 0)
          INTO used_hours
          FROM public.leave_documents d
         WHERE d.creator_employee_id = OLD.employee_id
           AND d.leave_type_id = OLD.leave_type_id
           AND EXTRACT(YEAR FROM d.leave_date)::INT = OLD.quota_year
           AND NOT d.quota_exempt
           AND d.status IN ('PENDING_APPROVAL', 'APPROVED', 'EDIT_REQUESTED');

        -- Remove only the available balance. Leave reservations remain in the
        -- ledger as historical usage, while a deleted quota closes at zero.
        delta := OLD.quota_hours - used_hours;
        IF delta <> 0 THEN
            INSERT INTO public.leave_quota_movements
                (leave_quota_id, employee_id, leave_type_id, quota_year,
                 movement_type, source_type, source_id, change_hours, notes,
                 action_by, action_by_name)
            VALUES
                (NULL, OLD.employee_id, OLD.leave_type_id, OLD.quota_year,
                 'QUOTA_REMOVED', 'LEAVE_QUOTA', OLD.id, -delta,
                 'ลบโควต้าวันลา', COALESCE(NULLIF(OLD.updated_by, ''), 'SYSTEM'),
                 COALESCE(NULLIF(OLD.updated_by_name, ''), 'ระบบอัตโนมัติ'));
        END IF;
        RETURN OLD;
    END IF;
END;
$$ LANGUAGE plpgsql;

COMMIT;

