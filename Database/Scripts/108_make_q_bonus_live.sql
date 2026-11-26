BEGIN;

-- Q Bonus is a live projection of final attendance and approved leave, not a
-- manually calculated/published snapshot.
ALTER TABLE public.q_bonus_results DROP CONSTRAINT IF EXISTS ck_q_bonus_status;
UPDATE public.q_bonus_results SET status='LIVE', published_at=NULL;
ALTER TABLE public.q_bonus_results ALTER COLUMN status SET DEFAULT 'LIVE';
ALTER TABLE public.q_bonus_results
    ADD CONSTRAINT ck_q_bonus_status CHECK (status='LIVE');

CREATE OR REPLACE FUNCTION public.refresh_q_bonus_employee_quarter(
    p_employee_id VARCHAR, p_source_date DATE)
RETURNS VOID LANGUAGE plpgsql AS $$
DECLARE
    v_start DATE;
    v_end DATE;
    v_year INTEGER;
    v_quarter INTEGER;
    v_result_id BIGINT;
    v_name VARCHAR(250);
    v_department VARCHAR(250);
    v_late_count INTEGER;
    v_late_minutes INTEGER;
    v_absent_minutes INTEGER;
    v_count_rate NUMERIC;
    v_grace INTEGER;
    v_step_minutes INTEGER;
    v_step_rate NUMERIC;
    v_late_by_count NUMERIC;
    v_late_by_minutes NUMERIC;
    v_late_percent NUMERIC;
BEGIN
    IF p_employee_id IS NULL OR p_source_date IS NULL THEN RETURN; END IF;
    v_year := EXTRACT(YEAR FROM p_source_date)::INTEGER;
    v_quarter := EXTRACT(QUARTER FROM p_source_date)::INTEGER;
    v_start := make_date(v_year, (v_quarter - 1) * 3 + 1, 1);
    v_end := (v_start + INTERVAL '3 months' - INTERVAL '1 day')::DATE;

    -- Serialize updates for the same employee/quarter, including changes to
    -- different source rows arriving in concurrent transactions.
    PERFORM pg_advisory_xact_lock(hashtextextended(
        p_employee_id || ':' || v_year || ':' || v_quarter, 0));

    IF NOT EXISTS (
        SELECT 1 FROM public.attendance_daily_records a
        WHERE a.employee_id=p_employee_id AND a.work_date BETWEEN v_start AND v_end
          AND a.final_status IN ('PRESENT','LATE','ABSENT')
    ) AND NOT EXISTS (
        SELECT 1 FROM public.leave_documents d
        WHERE d.creator_employee_id=p_employee_id AND d.leave_date BETWEEN v_start AND v_end
          AND d.status='APPROVED'
    ) THEN
        DELETE FROM public.q_bonus_results
        WHERE employee_id=p_employee_id AND bonus_year=v_year AND bonus_quarter=v_quarter;
        RETURN;
    END IF;

    SELECT COALESCE(NULLIF(b.full_name_th,''),NULLIF(b.full_name_en,''),p_employee_id),
           COALESCE(c.department,'')
    INTO v_name,v_department
    FROM public.employees e
    LEFT JOIN public.employee_basic_info b ON b.employee_id=e.id
    LEFT JOIN public.employee_company_info c ON c.employee_id=e.id
    WHERE e.employee_code=p_employee_id LIMIT 1;
    v_name := COALESCE(v_name,p_employee_id);
    v_department := COALESCE(v_department,'');

    SELECT COUNT(*) FILTER (WHERE a.late_minutes>0)::INTEGER,
           COALESCE(SUM(a.late_minutes),0)::INTEGER,
           COALESCE(SUM(a.missing_minutes),0)::INTEGER
    INTO v_late_count,v_late_minutes,v_absent_minutes
    FROM public.attendance_daily_records a
    WHERE a.employee_id=p_employee_id AND a.work_date BETWEEN v_start AND v_end
      AND a.final_status IN ('PRESENT','LATE','ABSENT');

    SELECT p.late_per_occurrence_percent,p.late_grace_minutes,
           p.late_step_minutes,p.late_per_step_percent
    INTO v_count_rate,v_grace,v_step_minutes,v_step_rate
    FROM public.q_bonus_policies p
    WHERE p.effective_from<=v_start ORDER BY p.effective_from DESC LIMIT 1;
    v_count_rate := COALESCE(v_count_rate,1.5);
    v_grace := COALESCE(v_grace,30);
    v_step_minutes := COALESCE(v_step_minutes,30);
    v_step_rate := COALESCE(v_step_rate,5);
    v_late_by_count := v_late_count * v_count_rate;
    v_late_by_minutes := CASE WHEN v_late_minutes>v_grace
        THEN CEIL((v_late_minutes-v_grace)::NUMERIC/v_step_minutes)*v_step_rate
        ELSE 0 END;
    v_late_percent := GREATEST(v_late_by_count,v_late_by_minutes);

    INSERT INTO public.q_bonus_results
        (employee_id,bonus_year,bonus_quarter,period_start,period_end,
         employee_name,department,late_occurrences,late_minutes,
         late_occurrence_percent,late_minutes_percent,late_percent,absent_minutes,
         gross_percent,waived_percent,net_percent,missing_source_days,status,calculated_by)
    VALUES (p_employee_id,v_year,v_quarter,v_start,v_end,v_name,v_department,
            v_late_count,v_late_minutes,v_late_by_count,v_late_by_minutes,
            v_late_percent,v_absent_minutes,0,0,0,0,'LIVE','SYSTEM')
    ON CONFLICT (employee_id,bonus_year,bonus_quarter) DO UPDATE SET
        employee_name=EXCLUDED.employee_name,
        department=EXCLUDED.department,
        late_occurrences=EXCLUDED.late_occurrences,
        late_minutes=EXCLUDED.late_minutes,
        late_occurrence_percent=EXCLUDED.late_occurrence_percent,
        late_minutes_percent=EXCLUDED.late_minutes_percent,
        late_percent=EXCLUDED.late_percent,
        absent_minutes=EXCLUDED.absent_minutes,
        missing_source_days=0,
        status='LIVE',published_at=NULL,
        calculated_at=CURRENT_TIMESTAMP,calculated_by='SYSTEM'
    RETURNING id INTO v_result_id;

    DELETE FROM public.q_bonus_result_items WHERE result_id=v_result_id;

    -- Day-level source rows remain visible even though the late penalty is
    -- selected from the two quarter-level methods below.
    INSERT INTO public.q_bonus_result_items
        (result_id,category,source_id,source_date,description,quantity,unit,
         rate_percent,gross_percent,waived_percent,net_percent)
    SELECT v_result_id,'LATE_DAY',a.id,a.work_date,
           'มาสาย ' || a.late_minutes || ' นาที (รวมในยอดมาสายของไตรมาส)',
           a.late_minutes,'นาที',0,0,0,0
    FROM public.attendance_daily_records a
    WHERE a.employee_id=p_employee_id AND a.work_date BETWEEN v_start AND v_end
      AND a.final_status IN ('PRESENT','LATE','ABSENT') AND a.late_minutes>0;

    IF v_late_count>0 THEN
        INSERT INTO public.q_bonus_result_items
            (result_id,category,description,quantity,unit,rate_percent,
             gross_percent,waived_percent,net_percent)
        VALUES (v_result_id,'LATE',
                'มาสายทั้งไตรมาส: ตามครั้ง ' || v_late_by_count ||
                '% / ตามนาที ' || v_late_by_minutes || '% (ใช้ค่าที่มากกว่า)',
                v_late_count,'ครั้ง',
                CASE WHEN v_late_by_count>=v_late_by_minutes THEN v_count_rate ELSE v_step_rate END,
                v_late_percent,0,v_late_percent);
    END IF;

    INSERT INTO public.q_bonus_result_items
        (result_id,category,source_id,source_date,description,quantity,unit,
         rate_percent,gross_percent,waived_percent,net_percent)
    SELECT v_result_id,'ABSENT',a.id,a.work_date,'ขาดงาน ' || a.missing_minutes || ' นาที',
           a.missing_minutes,'นาที',
           COALESCE((SELECT p.absent_per_day_percent FROM public.q_bonus_policies p
                     WHERE p.effective_from<=a.work_date
                     ORDER BY p.effective_from DESC LIMIT 1),20),
           a.missing_minutes::NUMERIC/480 *
           COALESCE((SELECT p.absent_per_day_percent FROM public.q_bonus_policies p
                     WHERE p.effective_from<=a.work_date
                     ORDER BY p.effective_from DESC LIMIT 1),20),
           0,
           a.missing_minutes::NUMERIC/480 *
           COALESCE((SELECT p.absent_per_day_percent FROM public.q_bonus_policies p
                     WHERE p.effective_from<=a.work_date
                     ORDER BY p.effective_from DESC LIMIT 1),20)
    FROM public.attendance_daily_records a
    WHERE a.employee_id=p_employee_id AND a.work_date BETWEEN v_start AND v_end
      AND a.final_status IN ('PRESENT','LATE','ABSENT') AND a.missing_minutes>0;

    INSERT INTO public.q_bonus_result_items
        (result_id,category,source_id,source_date,description,quantity,unit,
         rate_percent,gross_percent,waived_percent,net_percent)
    SELECT v_result_id,
           CASE WHEN t.code='SICK' THEN
               CASE WHEN d.has_medical_certificate IS TRUE THEN 'SICK_CERT' ELSE 'SICK_NO_CERT' END
               ELSE t.code END,
           d.id,d.leave_date,
           t.name_th || CASE WHEN d.bonus_deduction_waived
               THEN ' / Waive: ' || COALESCE(d.bonus_waive_reason_name,'Waive เดิม') ELSE '' END,
           d.leave_hours,'ชั่วโมง',
           CASE WHEN d.bonus_deduction_enabled THEN d.bonus_deduction_percent ELSE 0 END,
           d.leave_hours::NUMERIC/8 *
               CASE WHEN d.bonus_deduction_enabled THEN d.bonus_deduction_percent ELSE 0 END,
           d.leave_hours::NUMERIC/8 *
               CASE WHEN d.bonus_deduction_waived AND d.bonus_deduction_enabled
                    THEN LEAST(d.bonus_deduction_percent,d.bonus_waive_percent) ELSE 0 END,
           d.leave_hours::NUMERIC/8 *
               CASE WHEN d.bonus_deduction_enabled THEN d.bonus_deduction_percent ELSE 0 END
           - d.leave_hours::NUMERIC/8 *
               CASE WHEN d.bonus_deduction_waived AND d.bonus_deduction_enabled
                    THEN LEAST(d.bonus_deduction_percent,d.bonus_waive_percent) ELSE 0 END
    FROM public.leave_documents d
    JOIN public.leave_types t ON t.id=d.leave_type_id
    WHERE d.creator_employee_id=p_employee_id AND d.leave_date BETWEEN v_start AND v_end
      AND d.status='APPROVED';

    UPDATE public.q_bonus_results r SET
        gross_percent=s.gross,
        waived_percent=s.waived,
        net_percent=GREATEST(0,s.gross-s.waived)
    FROM (SELECT COALESCE(SUM(i.gross_percent),0) AS gross,
                 COALESCE(SUM(i.waived_percent),0) AS waived
          FROM public.q_bonus_result_items i WHERE i.result_id=v_result_id) s
    WHERE r.id=v_result_id;
END;
$$;

CREATE OR REPLACE FUNCTION public.trg_refresh_q_bonus_from_attendance()
RETURNS TRIGGER LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP='INSERT' THEN
        PERFORM public.refresh_q_bonus_employee_quarter(NEW.employee_id,NEW.work_date);
    ELSIF TG_OP='DELETE' THEN
        PERFORM public.refresh_q_bonus_employee_quarter(OLD.employee_id,OLD.work_date);
    ELSE
        PERFORM public.refresh_q_bonus_employee_quarter(OLD.employee_id,OLD.work_date);
        IF NEW.employee_id IS DISTINCT FROM OLD.employee_id OR
           NEW.work_date IS DISTINCT FROM OLD.work_date THEN
            PERFORM public.refresh_q_bonus_employee_quarter(NEW.employee_id,NEW.work_date);
        END IF;
    END IF;
    RETURN NULL;
END;
$$;

CREATE OR REPLACE FUNCTION public.trg_refresh_q_bonus_from_leave()
RETURNS TRIGGER LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP='INSERT' THEN
        PERFORM public.refresh_q_bonus_employee_quarter(NEW.creator_employee_id,NEW.leave_date);
    ELSIF TG_OP='DELETE' THEN
        PERFORM public.refresh_q_bonus_employee_quarter(OLD.creator_employee_id,OLD.leave_date);
    ELSE
        PERFORM public.refresh_q_bonus_employee_quarter(OLD.creator_employee_id,OLD.leave_date);
        IF NEW.creator_employee_id IS DISTINCT FROM OLD.creator_employee_id OR
           NEW.leave_date IS DISTINCT FROM OLD.leave_date THEN
            PERFORM public.refresh_q_bonus_employee_quarter(NEW.creator_employee_id,NEW.leave_date);
        END IF;
    END IF;
    RETURN NULL;
END;
$$;

CREATE OR REPLACE FUNCTION public.trg_refresh_q_bonus_from_policy()
RETURNS TRIGGER LANGUAGE plpgsql AS $$
DECLARE
    v_row RECORD;
    v_from DATE;
BEGIN
    v_from := CASE WHEN TG_OP='INSERT' THEN NEW.effective_from
                   WHEN TG_OP='DELETE' THEN OLD.effective_from
                   ELSE LEAST(OLD.effective_from,NEW.effective_from) END;
    FOR v_row IN
        SELECT DISTINCT a.employee_id,
               make_date(EXTRACT(YEAR FROM a.work_date)::INTEGER,
                   (EXTRACT(QUARTER FROM a.work_date)::INTEGER-1)*3+1,1) AS quarter_start
        FROM public.attendance_daily_records a
        WHERE a.work_date>=v_from
          AND a.final_status IN ('PRESENT','LATE','ABSENT')
    LOOP
        PERFORM public.refresh_q_bonus_employee_quarter(v_row.employee_id,v_row.quarter_start);
    END LOOP;
    RETURN NULL;
END;
$$;

DROP TRIGGER IF EXISTS trg_q_bonus_attendance ON public.attendance_daily_records;
CREATE TRIGGER trg_q_bonus_attendance
AFTER INSERT OR UPDATE OR DELETE ON public.attendance_daily_records
FOR EACH ROW EXECUTE FUNCTION public.trg_refresh_q_bonus_from_attendance();

DROP TRIGGER IF EXISTS trg_q_bonus_leave ON public.leave_documents;
CREATE TRIGGER trg_q_bonus_leave
AFTER INSERT OR UPDATE OR DELETE ON public.leave_documents
FOR EACH ROW EXECUTE FUNCTION public.trg_refresh_q_bonus_from_leave();

DROP TRIGGER IF EXISTS trg_q_bonus_policy ON public.q_bonus_policies;
CREATE TRIGGER trg_q_bonus_policy
AFTER INSERT OR UPDATE OR DELETE ON public.q_bonus_policies
FOR EACH ROW EXECUTE FUNCTION public.trg_refresh_q_bonus_from_policy();

-- Keep the schema lock short; the backfill below can take longer and should
-- not block ordinary source writes for its whole duration.
COMMIT;

-- Reconcile existing source data without scanning raw camera/Wi-Fi events.
DO $$
DECLARE v_row RECORD;
BEGIN
    FOR v_row IN
        SELECT DISTINCT source.employee_id,
               make_date(EXTRACT(YEAR FROM source.source_date)::INTEGER,
                   (EXTRACT(QUARTER FROM source.source_date)::INTEGER-1)*3+1,1) AS quarter_start
        FROM (
            SELECT employee_id,work_date AS source_date
            FROM public.attendance_daily_records
            WHERE work_date>=DATE '2026-01-01'
              AND final_status IN ('PRESENT','LATE','ABSENT')
            UNION ALL
            SELECT creator_employee_id,leave_date
            FROM public.leave_documents
            WHERE leave_date>=DATE '2026-01-01' AND status='APPROVED'
        ) source
    LOOP
        PERFORM public.refresh_q_bonus_employee_quarter(v_row.employee_id,v_row.quarter_start);
    END LOOP;
END;
$$;
