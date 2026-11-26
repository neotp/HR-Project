BEGIN;

CREATE TABLE IF NOT EXISTS public.q_bonus_policies
(
    id BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    effective_from DATE NOT NULL UNIQUE,
    late_per_occurrence_percent NUMERIC(7,3) NOT NULL DEFAULT 1.5,
    late_grace_minutes INTEGER NOT NULL DEFAULT 30,
    late_step_minutes INTEGER NOT NULL DEFAULT 30,
    late_per_step_percent NUMERIC(7,3) NOT NULL DEFAULT 5,
    absent_per_day_percent NUMERIC(7,3) NOT NULL DEFAULT 20,
    sick_with_certificate_percent NUMERIC(7,3) NOT NULL DEFAULT 5,
    updated_at TIMESTAMPTZ NOT NULL DEFAULT CURRENT_TIMESTAMP,
    CONSTRAINT ck_q_bonus_policy_rates CHECK
    (late_per_occurrence_percent BETWEEN 0 AND 100 AND
     late_per_step_percent BETWEEN 0 AND 100 AND
     absent_per_day_percent BETWEEN 0 AND 100 AND
     sick_with_certificate_percent BETWEEN 0 AND 100 AND
     late_grace_minutes >= 0 AND late_step_minutes > 0)
);

INSERT INTO public.q_bonus_policies(effective_from)
VALUES (DATE '2026-01-01') ON CONFLICT (effective_from) DO NOTHING;

CREATE TABLE IF NOT EXISTS public.q_bonus_waive_reasons
(
    id BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    code VARCHAR(60) NOT NULL UNIQUE,
    name_th VARCHAR(250) NOT NULL,
    applicable_leave_type_code VARCHAR(50) NOT NULL DEFAULT 'PERSONAL',
    waive_percent_per_day NUMERIC(7,3) NOT NULL,
    display_order INTEGER NOT NULL DEFAULT 0,
    is_active BOOLEAN NOT NULL DEFAULT TRUE,
    updated_at TIMESTAMPTZ NOT NULL DEFAULT CURRENT_TIMESTAMP,
    CONSTRAINT ck_q_bonus_waive_rate CHECK (waive_percent_per_day BETWEEN 0 AND 100)
);

INSERT INTO public.q_bonus_waive_reasons
    (code, name_th, waive_percent_per_day, display_order)
VALUES
    ('FAMILY_FUNERAL', 'บิดา มารดา คู่สมรส หรือบุตรเสียชีวิต พร้อมใบมรณบัตร', 2.5, 10),
    ('FAMILY_ILLNESS', 'บิดา มารดา คู่สมรส หรือบุตรเจ็บป่วย พร้อมใบรับรองแพทย์', 2.5, 20),
    ('GRADUATION', 'เข้ารับปริญญา พร้อมกำหนดการ', 5, 30)
ON CONFLICT (code) DO NOTHING;

ALTER TABLE public.leave_documents
    ADD COLUMN IF NOT EXISTS bonus_waive_reason_id BIGINT REFERENCES public.q_bonus_waive_reasons(id),
    ADD COLUMN IF NOT EXISTS bonus_waive_reason_name VARCHAR(250),
    ADD COLUMN IF NOT EXISTS bonus_waive_percent NUMERIC(7,3) NOT NULL DEFAULT 0;

-- The previous Waive checkbox meant a full exemption. Preserve that result
-- without inventing one of the three new, evidence-specific reasons.
UPDATE public.leave_documents
SET bonus_waive_percent = bonus_deduction_percent,
    bonus_waive_reason_name = 'Waive เดิม (ไม่ระบุเหตุผล)'
WHERE bonus_deduction_waived = TRUE
  AND bonus_waive_reason_id IS NULL
  AND bonus_waive_percent = 0;

CREATE TABLE IF NOT EXISTS public.q_bonus_results
(
    id BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    employee_id VARCHAR(50) NOT NULL,
    bonus_year INTEGER NOT NULL,
    bonus_quarter INTEGER NOT NULL,
    period_start DATE NOT NULL,
    period_end DATE NOT NULL,
    employee_name VARCHAR(250) NOT NULL,
    department VARCHAR(250) NOT NULL DEFAULT '',
    late_occurrences INTEGER NOT NULL DEFAULT 0,
    late_minutes INTEGER NOT NULL DEFAULT 0,
    late_occurrence_percent NUMERIC(10,3) NOT NULL DEFAULT 0,
    late_minutes_percent NUMERIC(10,3) NOT NULL DEFAULT 0,
    late_percent NUMERIC(10,3) NOT NULL DEFAULT 0,
    absent_minutes INTEGER NOT NULL DEFAULT 0,
    missing_source_days INTEGER NOT NULL DEFAULT 0,
    gross_percent NUMERIC(10,3) NOT NULL DEFAULT 0,
    waived_percent NUMERIC(10,3) NOT NULL DEFAULT 0,
    net_percent NUMERIC(10,3) NOT NULL DEFAULT 0,
    status VARCHAR(20) NOT NULL DEFAULT 'DRAFT',
    calculated_at TIMESTAMPTZ NOT NULL DEFAULT CURRENT_TIMESTAMP,
    published_at TIMESTAMPTZ,
    calculated_by VARCHAR(50) NOT NULL,
    CONSTRAINT ux_q_bonus_result UNIQUE(employee_id, bonus_year, bonus_quarter),
    CONSTRAINT ck_q_bonus_quarter CHECK (bonus_quarter BETWEEN 1 AND 4),
    CONSTRAINT ck_q_bonus_status CHECK (status IN ('DRAFT', 'PUBLISHED'))
);

CREATE INDEX IF NOT EXISTS ix_q_bonus_results_period
    ON public.q_bonus_results(bonus_year, bonus_quarter, employee_id);

CREATE TABLE IF NOT EXISTS public.q_bonus_result_items
(
    id BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    result_id BIGINT NOT NULL REFERENCES public.q_bonus_results(id) ON DELETE CASCADE,
    category VARCHAR(40) NOT NULL,
    source_id BIGINT,
    source_date DATE,
    description TEXT NOT NULL,
    quantity NUMERIC(12,3) NOT NULL DEFAULT 0,
    unit VARCHAR(20) NOT NULL DEFAULT '',
    rate_percent NUMERIC(10,3) NOT NULL DEFAULT 0,
    gross_percent NUMERIC(10,3) NOT NULL DEFAULT 0,
    waived_percent NUMERIC(10,3) NOT NULL DEFAULT 0,
    net_percent NUMERIC(10,3) NOT NULL DEFAULT 0
);

INSERT INTO public.application_pages
    (page_key, page_name, route_path, category_name, display_order, is_active, is_enabled)
VALUES ('Q_BONUS_MANAGE', 'จัดการ Q Bonus', '/attendance/q-bonus/manage', 'การมาทำงาน', 86, TRUE, TRUE)
ON CONFLICT (page_key) DO UPDATE SET
    page_name=EXCLUDED.page_name, route_path=EXCLUDED.route_path,
    category_name=EXCLUDED.category_name, is_active=TRUE;
-- No employee or role permission is seeded. HR must explicitly grant access.

COMMIT;
