BEGIN;

CREATE TABLE IF NOT EXISTS public.data_import_column_defaults
(
    kind VARCHAR(20) PRIMARY KEY CHECK(kind IN ('EMPLOYEE','LEAVE')),
    columns_json JSONB NOT NULL DEFAULT '{}'::jsonb CHECK(jsonb_typeof(columns_json)='object'),
    version BIGINT NOT NULL DEFAULT 0,
    updated_by VARCHAR(50) NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL DEFAULT CURRENT_TIMESTAMP
);

INSERT INTO public.application_page_actions
    (application_page_id,action_key,action_name,description,display_order,is_active)
SELECT id,'EDIT_COLUMN_DEFAULTS','ตั้งค่าคอลัมน์เริ่มต้น',
    'กำหนดชื่อคอลัมน์เริ่มต้นของ Employee และ Leave ที่ใช้ร่วมกัน',15,TRUE
FROM public.application_pages WHERE page_key='DATA_IMPORT'
ON CONFLICT(application_page_id,action_key) DO UPDATE SET action_name=EXCLUDED.action_name,
    description=EXCLUDED.description,is_active=TRUE;

-- Give current import operators and master-data editors the new configuration action.
-- Page access remains independently controlled by DATA_IMPORT.
INSERT INTO public.employee_page_action_permissions
    (employee_id,application_page_action_id,can_execute,updated_by,updated_by_name)
SELECT DISTINCT permission.employee_id,target.id,TRUE,'SYSTEM','Import column defaults migration'
FROM public.employee_page_action_permissions permission
JOIN public.application_page_actions source ON source.id=permission.application_page_action_id
JOIN public.application_pages source_page ON source_page.id=source.application_page_id
CROSS JOIN public.application_page_actions target
JOIN public.application_pages target_page ON target_page.id=target.application_page_id
WHERE permission.can_execute=TRUE AND target_page.page_key='DATA_IMPORT' AND target.action_key='EDIT_COLUMN_DEFAULTS'
  AND ((source_page.page_key='DATA_IMPORT' AND source.action_key IN ('IMPORT_EMPLOYEE','IMPORT_LEAVE'))
    OR (source_page.page_key='SYSTEM_MASTER_DATA' AND source.action_key='EDIT'))
ON CONFLICT(employee_id,application_page_action_id) DO NOTHING;

INSERT INTO public.app_role_page_action_permissions
    (app_role_id,application_page_action_id,can_execute,updated_by,updated_by_name)
SELECT DISTINCT permission.app_role_id,target.id,TRUE,'SYSTEM','Import column defaults migration'
FROM public.app_role_page_action_permissions permission
JOIN public.application_page_actions source ON source.id=permission.application_page_action_id
JOIN public.application_pages source_page ON source_page.id=source.application_page_id
CROSS JOIN public.application_page_actions target
JOIN public.application_pages target_page ON target_page.id=target.application_page_id
WHERE permission.can_execute=TRUE AND target_page.page_key='DATA_IMPORT' AND target.action_key='EDIT_COLUMN_DEFAULTS'
  AND ((source_page.page_key='DATA_IMPORT' AND source.action_key IN ('IMPORT_EMPLOYEE','IMPORT_LEAVE'))
    OR (source_page.page_key='SYSTEM_MASTER_DATA' AND source.action_key='EDIT'))
ON CONFLICT(app_role_id,application_page_action_id) DO NOTHING;
COMMIT;
