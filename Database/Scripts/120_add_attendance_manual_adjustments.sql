BEGIN;

ALTER TABLE public.attendance_daily_records
    ADD COLUMN IF NOT EXISTS manual_waive_late BOOLEAN NOT NULL DEFAULT FALSE,
    ADD COLUMN IF NOT EXISTS manual_waive_absent BOOLEAN NOT NULL DEFAULT FALSE;

INSERT INTO public.application_page_actions
    (application_page_id, action_key, action_name, description, display_order)
SELECT page.id, seed.action_key, seed.action_name, seed.description, seed.display_order
FROM public.application_pages page
CROSS JOIN (VALUES
    ('ADJUST_ATTENDANCE', 'ปรับสถานะการมาทำงานของลูกทีม',
     'ยกมาสายหรือขาดงานของพนักงานที่ระบุผู้ใช้เป็นหัวหน้าโดยตรง', 40),
    ('ADJUST_ATTENDANCE_ALL', 'ปรับสถานะการมาทำงานของพนักงานทุกคน',
     'ยกมาสายหรือขาดงานของพนักงานทุกคน ยกเว้นรายการของตนเอง', 50)
) AS seed(action_key, action_name, description, display_order)
WHERE page.page_key = 'ATTENDANCE_REVIEWS'
ON CONFLICT (application_page_id, action_key) DO UPDATE SET
    action_name = EXCLUDED.action_name,
    description = EXCLUDED.description,
    display_order = EXCLUDED.display_order;

COMMIT;
