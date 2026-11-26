BEGIN;

-- Keep Dahua's source events separate from Hikvision scans and Wi-Fi sessions.
-- Face images, identity-card data, and the full recognition payload are intentionally
-- not stored: attendance only needs the event ID, person ID, time and channel.
CREATE TABLE IF NOT EXISTS public.attendance_dahua_scans
(
    source_record_id TEXT PRIMARY KEY,
    person_id        VARCHAR(100),
    captured_at      TIMESTAMPTZ NOT NULL,
    captured_local_at TIMESTAMP NOT NULL,
    channel_id       VARCHAR(200),
    channel_name     VARCHAR(200),
    imported_at      TIMESTAMPTZ NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE INDEX IF NOT EXISTS ix_attendance_dahua_scans_person_time
    ON public.attendance_dahua_scans(person_id, captured_local_at);
CREATE INDEX IF NOT EXISTS ix_attendance_dahua_scans_time
    ON public.attendance_dahua_scans(captured_local_at);

-- A source person ID is not necessarily the HR employee code (e.g. 4193 vs
-- 004193). Only unique, unambiguous matches are inserted automatically; an
-- administrator can add or correct a MANUAL mapping without changing raw data.
CREATE TABLE IF NOT EXISTS public.attendance_dahua_person_mappings
(
    person_id      VARCHAR(100) PRIMARY KEY,
    employee_code  VARCHAR(50) NOT NULL REFERENCES public.employees(employee_code)
                   ON UPDATE CASCADE,
    mapping_source VARCHAR(10) NOT NULL DEFAULT 'MANUAL'
                   CHECK (mapping_source IN ('AUTO', 'MANUAL')),
    mapped_at      TIMESTAMPTZ NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE INDEX IF NOT EXISTS ix_attendance_dahua_mapping_employee
    ON public.attendance_dahua_person_mappings(employee_code);

-- Attendance calculations consume a normalized local-time camera stream.
-- The original Dahua timestamp remains an unambiguous UTC instant above.
CREATE OR REPLACE VIEW public.attendance_camera_scans AS
SELECT raw.source_system,
       raw.source_employee_id,
       raw.captured_at,
       raw.device_no
FROM public.attendance_raw_scans raw
WHERE raw.source_system = 'HIKVISION'
UNION ALL
SELECT 'DAHUA'::VARCHAR(50),
       mapping.employee_code,
       scan.captured_local_at,
       scan.channel_id::VARCHAR(300)
FROM public.attendance_dahua_scans scan
JOIN public.attendance_dahua_person_mappings mapping
  ON mapping.person_id = scan.person_id;

INSERT INTO public.attendance_sync_states(source_system)
VALUES ('DAHUA')
ON CONFLICT (source_system) DO NOTHING;

COMMIT;
