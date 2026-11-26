BEGIN;

ALTER TABLE public.data_import_batches DROP CONSTRAINT IF EXISTS data_import_batches_kind_check;
ALTER TABLE public.data_import_batches ADD CONSTRAINT data_import_batches_kind_check
    CHECK (kind IN ('EMPLOYEE','LEAVE','PRODUCT_TARGET'));
ALTER TABLE public.data_import_column_defaults DROP CONSTRAINT IF EXISTS data_import_column_defaults_kind_check;
ALTER TABLE public.data_import_column_defaults ADD CONSTRAINT data_import_column_defaults_kind_check
    CHECK (kind IN ('EMPLOYEE','LEAVE','PRODUCT_TARGET'));

INSERT INTO public.application_page_actions
    (application_page_id,action_key,action_name,description,display_order,is_active)
SELECT id,'IMPORT_PRODUCT_TARGET','นำเข้า Brand / Comm.grp',
    'นำเข้าชุด Product BU, Brand และ Comm.grp ของพนักงานจากไฟล์เดียวกัน',35,TRUE
FROM public.application_pages WHERE page_key='DATA_IMPORT'
ON CONFLICT(application_page_id,action_key) DO UPDATE
SET action_name=EXCLUDED.action_name,description=EXCLUDED.description,is_active=TRUE;

-- Existing employee import operators receive the corresponding assignment import action.
INSERT INTO public.employee_page_action_permissions
    (employee_id,application_page_action_id,can_execute,updated_by,updated_by_name)
SELECT source.employee_id,target.id,TRUE,'SYSTEM','Product target data import migration'
FROM public.employee_page_action_permissions source
JOIN public.application_page_actions original ON original.id=source.application_page_action_id
JOIN public.application_pages page ON page.id=original.application_page_id
JOIN public.application_page_actions target ON target.application_page_id=page.id
    AND target.action_key='IMPORT_PRODUCT_TARGET'
WHERE page.page_key='DATA_IMPORT' AND original.action_key='IMPORT_EMPLOYEE' AND source.can_execute=TRUE
ON CONFLICT(employee_id,application_page_action_id) DO NOTHING;

INSERT INTO public.app_role_page_action_permissions
    (app_role_id,application_page_action_id,can_execute,updated_by,updated_by_name)
SELECT source.app_role_id,target.id,TRUE,'SYSTEM','Product target data import migration'
FROM public.app_role_page_action_permissions source
JOIN public.application_page_actions original ON original.id=source.application_page_action_id
JOIN public.application_pages page ON page.id=original.application_page_id
JOIN public.application_page_actions target ON target.application_page_id=page.id
    AND target.action_key='IMPORT_PRODUCT_TARGET'
WHERE page.page_key='DATA_IMPORT' AND original.action_key='IMPORT_EMPLOYEE' AND source.can_execute=TRUE
ON CONFLICT(app_role_id,application_page_action_id) DO NOTHING;

COMMIT;
