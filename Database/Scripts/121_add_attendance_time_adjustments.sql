BEGIN;

ALTER TABLE public.attendance_daily_records
    ADD COLUMN IF NOT EXISTS adjusted_start_time TIME,
    ADD COLUMN IF NOT EXISTS adjusted_end_time TIME,
    ADD COLUMN IF NOT EXISTS time_adjusted_at TIMESTAMPTZ;

COMMIT;
