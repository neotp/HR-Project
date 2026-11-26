BEGIN;

CREATE TABLE IF NOT EXISTS public.data_import_batches
(
    id UUID PRIMARY KEY,
    kind VARCHAR(20) NOT NULL CHECK (kind IN ('EMPLOYEE','LEAVE')),
    file_name VARCHAR(255) NOT NULL,
    sheet_name VARCHAR(255) NOT NULL,
    actor VARCHAR(50) NOT NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT CURRENT_TIMESTAMP,
    committed_at TIMESTAMPTZ,
    status VARCHAR(20) NOT NULL DEFAULT 'PREVIEW' CHECK (status IN ('PREVIEW','COMPLETED')),
    payload JSONB NOT NULL,
    preview JSONB NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_data_import_batches_created ON public.data_import_batches(created_at DESC);

-- Extend the existing action constraint without removing any locally supported actions.
DO $$
DECLARE existing_rule TEXT;
BEGIN
    SELECT pg_get_expr(conbin,conrelid) INTO existing_rule
    FROM pg_constraint WHERE conrelid='public.leave_document_history'::regclass
      AND conname='ck_leave_history_action';
    IF existing_rule IS NOT NULL AND POSITION('DATA_IMPORT' IN existing_rule)=0 THEN
        ALTER TABLE public.leave_document_history DROP CONSTRAINT ck_leave_history_action;
        EXECUTE format('ALTER TABLE public.leave_document_history ADD CONSTRAINT ck_leave_history_action CHECK ((%s) OR action = ''DATA_IMPORT'')',existing_rule);
    END IF;
END;
$$;

CREATE TABLE IF NOT EXISTS public.data_import_items
(
    batch_id UUID NOT NULL REFERENCES public.data_import_batches(id),
    row_number INTEGER NOT NULL,
    kind VARCHAR(20) NOT NULL,
    source_system VARCHAR(100) NOT NULL,
    source_key VARCHAR(64) NOT NULL,
    fingerprint VARCHAR(64) NOT NULL,
    target_id BIGINT NOT NULL,
    PRIMARY KEY (kind, source_system, source_key)
);

INSERT INTO public.application_pages
    (page_key,page_name,route_path,category_name,display_order,is_active,is_enabled)
VALUES ('DATA_IMPORT','นำเข้าข้อมูล','/system/data-import','การจัดการระบบ',115,TRUE,TRUE)
ON CONFLICT(page_key) DO UPDATE SET page_name=EXCLUDED.page_name,route_path=EXCLUDED.route_path,
    category_name=EXCLUDED.category_name,is_active=TRUE;

INSERT INTO public.application_page_actions
    (application_page_id,action_key,action_name,description,display_order,is_active)
SELECT p.id,a.key,a.name,a.description,a.sort,TRUE
FROM public.application_pages p
CROSS JOIN (VALUES
    ('PREVIEW','ตรวจสอบไฟล์','อ่านไฟล์ จับคู่คอลัมน์ และดูผลตรวจสอบก่อนนำเข้า',10),
    ('IMPORT_EMPLOYEE','นำเข้า Employee','เพิ่มหรืออัปเดตข้อมูลพนักงานจากไฟล์',20),
    ('IMPORT_LEAVE','นำเข้า Leave','นำเข้าประวัติการลาและปรับยอดใช้โควต้า',30),
    ('VIEW_HISTORY','ดูประวัตินำเข้า','ดูผู้ดำเนินการและผลนำเข้า',40)
) a(key,name,description,sort)
WHERE p.page_key='DATA_IMPORT'
ON CONFLICT(application_page_id,action_key) DO UPDATE SET action_name=EXCLUDED.action_name,
    description=EXCLUDED.description,is_active=TRUE;

-- Copy explicit system-master administrators; business/default access is not copied.
INSERT INTO public.employee_page_permissions(employee_id,application_page_id,can_access,updated_by,updated_by_name)
SELECT permission.employee_id,target.id,TRUE,'SYSTEM','Data import migration'
FROM public.employee_page_permissions permission
JOIN public.application_pages source ON source.id=permission.application_page_id AND source.page_key='SYSTEM_MASTER_DATA'
CROSS JOIN public.application_pages target
WHERE target.page_key='DATA_IMPORT' AND permission.can_access=TRUE
ON CONFLICT(employee_id,application_page_id) DO NOTHING;

INSERT INTO public.app_role_page_permissions(app_role_id,application_page_id,can_access,updated_by,updated_by_name)
SELECT permission.app_role_id,target.id,TRUE,'SYSTEM','Data import migration'
FROM public.app_role_page_permissions permission
JOIN public.application_pages source ON source.id=permission.application_page_id AND source.page_key='SYSTEM_MASTER_DATA'
CROSS JOIN public.application_pages target
WHERE target.page_key='DATA_IMPORT' AND permission.can_access=TRUE
ON CONFLICT(app_role_id,application_page_id) DO NOTHING;
-- Write actions must be granted explicitly in permission management.
INSERT INTO public.employee_page_action_permissions(employee_id,application_page_action_id,can_execute,updated_by,updated_by_name)
SELECT permission.employee_id,action.id,TRUE,'SYSTEM','Data import migration'
FROM public.employee_page_permissions permission
JOIN public.application_pages page ON page.id=permission.application_page_id AND page.page_key='DATA_IMPORT'
JOIN public.application_page_actions action ON action.application_page_id=page.id AND action.action_key IN ('PREVIEW','VIEW_HISTORY')
WHERE permission.can_access=TRUE
ON CONFLICT(employee_id,application_page_action_id) DO NOTHING;

INSERT INTO public.app_role_page_action_permissions(app_role_id,application_page_action_id,can_execute,updated_by,updated_by_name)
SELECT permission.app_role_id,action.id,TRUE,'SYSTEM','Data import migration'
FROM public.app_role_page_permissions permission
JOIN public.application_pages page ON page.id=permission.application_page_id AND page.page_key='DATA_IMPORT'
JOIN public.application_page_actions action ON action.application_page_id=page.id AND action.action_key IN ('PREVIEW','VIEW_HISTORY')
WHERE permission.can_access=TRUE
ON CONFLICT(app_role_id,application_page_action_id) DO NOTHING;
COMMIT;
