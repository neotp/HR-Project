BEGIN;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM information_schema.columns
        WHERE table_schema = 'public' AND table_name = 'attendance_event_types'
          AND column_name = 'allow_coverage_with_office_scan'
    ) THEN
        ALTER TABLE public.attendance_event_types
            ADD COLUMN allow_coverage_with_office_scan BOOLEAN NOT NULL DEFAULT FALSE;

        UPDATE public.attendance_event_types
        SET allow_coverage_with_office_scan = TRUE
        WHERE code = 'CUSTOMER_VISIT';
    END IF;
END;
$$;

CREATE OR REPLACE FUNCTION public.queue_attendance_recalculation_from_event_type()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
BEGIN
    IF OLD.counts_as_work_time IS DISTINCT FROM NEW.counts_as_work_time
       OR (NEW.counts_as_work_time AND
           OLD.allow_coverage_with_office_scan IS DISTINCT FROM NEW.allow_coverage_with_office_scan)
    THEN
        INSERT INTO public.attendance_recalculation_queue(employee_id, work_date, reason)
        SELECT DISTINCT event.employee_id, event.event_date, 'ATTENDANCE_EVENT_TYPE_CHANGED'
        FROM public.attendance_calendar_events event
        WHERE event.event_type = NEW.code
        ON CONFLICT (employee_id, work_date) DO UPDATE
        SET reason = EXCLUDED.reason,
            requested_at = CURRENT_TIMESTAMP,
            attempts = 0,
            last_error = NULL;
    END IF;
    RETURN NEW;
END;
$$;

DROP TRIGGER IF EXISTS trg_attendance_event_type_recalculation ON public.attendance_event_types;
CREATE TRIGGER trg_attendance_event_type_recalculation
AFTER UPDATE OF counts_as_work_time, allow_coverage_with_office_scan ON public.attendance_event_types
FOR EACH ROW EXECUTE FUNCTION public.queue_attendance_recalculation_from_event_type();

COMMIT;
