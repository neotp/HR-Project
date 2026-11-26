BEGIN;

ALTER TABLE public.leave_quotas
    ADD COLUMN IF NOT EXISTS opening_used_hours NUMERIC(10,2) NOT NULL DEFAULT 0
    CHECK (opening_used_hours >= 0);

-- Opening usage represents the imported aggregate, never a fabricated leave document.
-- A document id of zero keeps opening usage in queries that exclude a real document.
CREATE OR REPLACE VIEW public.leave_quota_effective_allocations AS
SELECT id,leave_document_id,employee_id,leave_type_id,leave_year,source_quota_year,
       allocation_type,allocated_hours,allocated_at,released_at,release_reason
FROM public.leave_document_quota_allocations
UNION ALL
SELECT -q.id,0::BIGINT,q.employee_id,q.leave_type_id,q.quota_year,q.quota_year,
       'TARGET_YEAR'::VARCHAR(30),q.opening_used_hours,q.updated_at,
       NULL::TIMESTAMPTZ,NULL::VARCHAR(80)
FROM public.leave_quotas q WHERE q.opening_used_hours>0;

-- Preserve the installed reservation rules and include opening usage in capacity checks.
DO $$
DECLARE definition TEXT;
BEGIN
    FOR definition IN
        SELECT pg_get_functiondef(p.oid)
        FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
        WHERE n.nspname='public'
          AND p.proname IN ('reserve_leave_document_quota','ensure_projected_vacation_quota')
    LOOP
        definition := REPLACE(definition,
            'FROM public.leave_document_quota_allocations', 'FROM public.leave_quota_effective_allocations');
        definition := REPLACE(definition,
            'JOIN public.leave_document_quota_allocations', 'JOIN public.leave_quota_effective_allocations');
        EXECUTE definition;
    END LOOP;
END $$;

CREATE OR REPLACE FUNCTION public.track_quota_opening_usage()
RETURNS TRIGGER LANGUAGE plpgsql AS $$
DECLARE
    delta NUMERIC(10,2);
    quota_row RECORD;
BEGIN
    IF TG_OP='DELETE' THEN
        quota_row := OLD;
        delta := OLD.opening_used_hours;
    ELSE
        quota_row := NEW;
        delta := -NEW.opening_used_hours;
        IF TG_OP='UPDATE' THEN delta := delta+OLD.opening_used_hours; END IF;
    END IF;
    IF delta<>0 THEN
        INSERT INTO public.leave_quota_movements
            (leave_quota_id,employee_id,leave_type_id,quota_year,movement_type,source_type,
             source_id,change_hours,notes,action_by,action_by_name)
        VALUES(CASE WHEN TG_OP='DELETE' THEN NULL ELSE quota_row.id END,
               quota_row.employee_id,quota_row.leave_type_id,quota_row.quota_year,
               'OPENING_USAGE_ADJUSTED','LEAVE_QUOTA',quota_row.id,delta,
               'ยอดใช้ตั้งต้นจากระบบเดิม',COALESCE(quota_row.updated_by,'SYSTEM'),
               COALESCE(quota_row.updated_by_name,'SYSTEM'));
    END IF;
    RETURN NULL;
END $$;
DROP TRIGGER IF EXISTS trg_quota_opening_usage ON public.leave_quotas;
CREATE TRIGGER trg_quota_opening_usage
AFTER INSERT OR UPDATE OF opening_used_hours OR DELETE ON public.leave_quotas
FOR EACH ROW EXECUTE FUNCTION public.track_quota_opening_usage();

ALTER TABLE public.data_import_batches DROP CONSTRAINT IF EXISTS data_import_batches_kind_check;
ALTER TABLE public.data_import_batches ADD CONSTRAINT data_import_batches_kind_check
    CHECK(kind IN ('EMPLOYEE','LEAVE','PRODUCT_TARGET','QUOTA'));
ALTER TABLE public.data_import_column_defaults DROP CONSTRAINT IF EXISTS data_import_column_defaults_kind_check;
ALTER TABLE public.data_import_column_defaults ADD CONSTRAINT data_import_column_defaults_kind_check
    CHECK(kind IN ('EMPLOYEE','LEAVE','PRODUCT_TARGET','QUOTA'));

INSERT INTO public.application_page_actions
    (application_page_id,action_key,action_name,description,display_order,is_active)
SELECT id,'IMPORT_QUOTA','นำเข้าโควต้าวันลา','ตั้งยอดรวม ยอดใช้ และคงเหลือจากไฟล์สรุป',36,TRUE
FROM public.application_pages WHERE page_key='DATA_IMPORT'
ON CONFLICT(application_page_id,action_key) DO UPDATE
SET action_name=EXCLUDED.action_name,description=EXCLUDED.description,is_active=TRUE;

INSERT INTO public.employee_page_action_permissions
    (employee_id,application_page_action_id,can_execute,updated_by,updated_by_name)
SELECT DISTINCT source.employee_id,target.id,TRUE,'SYSTEM','Quota import migration'
FROM public.employee_page_action_permissions source
JOIN public.application_page_actions original ON original.id=source.application_page_action_id
JOIN public.application_pages page ON page.id=original.application_page_id
CROSS JOIN public.application_page_actions target
JOIN public.application_pages target_page ON target_page.id=target.application_page_id
WHERE source.can_execute AND page.page_key='LEAVE_MANAGE_QUOTA' AND original.action_key IN ('CREATE','EDIT')
  AND target_page.page_key='DATA_IMPORT' AND target.action_key='IMPORT_QUOTA'
ON CONFLICT(employee_id,application_page_action_id) DO NOTHING;

INSERT INTO public.app_role_page_action_permissions
    (app_role_id,application_page_action_id,can_execute,updated_by,updated_by_name)
SELECT DISTINCT source.app_role_id,target.id,TRUE,'SYSTEM','Quota import migration'
FROM public.app_role_page_action_permissions source
JOIN public.application_page_actions original ON original.id=source.application_page_action_id
JOIN public.application_pages page ON page.id=original.application_page_id
CROSS JOIN public.application_page_actions target
JOIN public.application_pages target_page ON target_page.id=target.application_page_id
WHERE source.can_execute AND page.page_key='LEAVE_MANAGE_QUOTA' AND original.action_key IN ('CREATE','EDIT')
  AND target_page.page_key='DATA_IMPORT' AND target.action_key='IMPORT_QUOTA'
ON CONFLICT(app_role_id,application_page_action_id) DO NOTHING;

COMMIT;
