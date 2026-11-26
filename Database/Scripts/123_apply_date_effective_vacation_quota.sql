BEGIN;

CREATE OR REPLACE FUNCTION public.vacation_quota_hours_on(
    quota public.leave_quotas,
    hire_date DATE,
    use_date DATE)
RETURNS NUMERIC
LANGUAGE sql STABLE
AS $$
    SELECT CASE
        WHEN hire_date IS NOT NULL AND use_date < hire_date THEN 0
        ELSE GREATEST(0, quota.quota_hours
            - CASE WHEN EXTRACT(YEAR FROM hire_date)::INT + 1 = quota.quota_year
                        AND use_date < (hire_date + INTERVAL '1 year')::DATE
                        AND quota.new_entitlement_hours = 72
                        AND COALESCE(quota.notes, '') <> 'ยอดตั้งต้นจากไฟล์สรุปโควต้า'
                   THEN 72 ELSE 0 END
            - COALESCE((
                SELECT SUM(m.change_hours)
                FROM public.leave_quota_movements m
                WHERE m.leave_quota_id = quota.id
                  AND m.employee_id = quota.employee_id AND m.quota_year = quota.quota_year
                  AND m.source_type = 'LEAVE_QUOTA'
                  AND m.movement_type IN ('QUOTA_CREATED', 'QUOTA_ADJUSTED')
                  AND m.action_by <> 'SYSTEM'
                  AND COALESCE(m.notes, '') NOT IN (
                      'Initial vacation entitlement: 3 days', 'ยอดตั้งต้นจากไฟล์สรุปโควต้า')
                  AND (m.occurred_at AT TIME ZONE 'Asia/Bangkok')::DATE > use_date
            ), 0))
    END;
$$;

-- The tightest dated balance also protects reservations made for later dates.
CREATE OR REPLACE FUNCTION public.vacation_quota_date_capacity(
    quota public.leave_quotas, hire_date DATE, use_date DATE, excluded_id BIGINT DEFAULT NULL)
RETURNS NUMERIC
LANGUAGE sql STABLE
AS $$
    WITH dated_usage AS (
        SELECT COALESCE(d.leave_date, make_date(quota.quota_year, 1, 1)) AS usage_date,
               SUM(a.allocated_hours) AS hours
        FROM public.leave_quota_effective_allocations a
        LEFT JOIN public.leave_documents d ON d.id = a.leave_document_id
        WHERE a.employee_id = quota.employee_id AND a.leave_type_id = quota.leave_type_id
          AND a.leave_year = quota.quota_year AND a.released_at IS NULL
          AND a.leave_document_id IS DISTINCT FROM excluded_id
        GROUP BY 1
    ), checkpoints AS (
        SELECT use_date AS check_date
        UNION
        SELECT usage_date FROM dated_usage WHERE usage_date > use_date
    )
    SELECT GREATEST(0,
        MIN(public.vacation_quota_hours_on(quota, hire_date, check_date) - COALESCE((
            SELECT SUM(hours) FROM dated_usage WHERE usage_date <= check_date
        ), 0)))
    FROM checkpoints;
$$;

-- A year-opening balance is capped before subtracting advance reservations.
-- Additional credits approved by HR are separate from the standard opening cap.
CREATE OR REPLACE FUNCTION public.get_vacation_quota_availability(
    employee_code_value VARCHAR,
    type_id BIGINT,
    use_date DATE,
    excluded_id BIGINT DEFAULT NULL,
    booking_date DATE DEFAULT (CURRENT_TIMESTAMP AT TIME ZONE 'Asia/Bangkok')::DATE)
RETURNS TABLE(target_hours NUMERIC, prior_hours NUMERIC)
LANGUAGE plpgsql
AS $$
DECLARE
    use_year INT := EXTRACT(YEAR FROM use_date)::INT;
    booking_year INT := EXTRACT(YEAR FROM booking_date)::INT;
    hire_date DATE;
    target public.leave_quotas%ROWTYPE;
    prior public.leave_quotas%ROWTYPE;
    next_quota public.leave_quotas%ROWTYPE;
    total_used NUMERIC;
    target_used NUMERIC;
    prior_reserved NUMERIC;
    prior_remaining NUMERIC;
    approved_extra NUMERIC;
    capacity NUMERIC;
    next_used NUMERIC;
    carry_to_protect NUMERIC;
BEGIN
    IF use_year > booking_year + 1 THEN RETURN; END IF;
    SELECT c.start_date INTO hire_date
    FROM public.employees e
    JOIN public.employee_company_info c ON c.employee_id = e.id
    WHERE e.employee_code = employee_code_value;

    PERFORM q.id
    FROM public.leave_quotas q
    WHERE q.employee_id = employee_code_value AND q.leave_type_id = type_id
      AND q.quota_year BETWEEN LEAST(booking_year, use_year) AND GREATEST(booking_year, use_year)
    ORDER BY q.quota_year
    FOR UPDATE;

    IF use_year = booking_year + 1 THEN
        PERFORM public.ensure_projected_vacation_quota(employee_code_value, type_id, use_year);
    END IF;

    SELECT q.* INTO target FROM public.leave_quotas q
    WHERE q.employee_id = employee_code_value AND q.leave_type_id = type_id AND q.quota_year = use_year;
    IF NOT FOUND THEN RETURN; END IF;
    target_hours := 0;
    prior_hours := 0;
    IF hire_date IS NOT NULL AND use_date < hire_date THEN RETURN NEXT; RETURN; END IF;

    SELECT COALESCE(SUM(a.allocated_hours), 0) INTO total_used
    FROM public.leave_quota_effective_allocations a
    WHERE a.employee_id = employee_code_value AND a.leave_type_id = type_id
      AND (a.source_quota_year = use_year OR a.leave_year = use_year)
      AND a.released_at IS NULL AND a.leave_document_id IS DISTINCT FROM excluded_id;

    IF use_year > booking_year THEN
        SELECT q.* INTO prior FROM public.leave_quotas q
        WHERE q.employee_id = employee_code_value AND q.leave_type_id = type_id AND q.quota_year = booking_year;

        SELECT COALESCE(prior.quota_hours, 0) - COALESCE(SUM(a.allocated_hours), 0),
               COALESCE(SUM(a.allocated_hours) FILTER (WHERE a.leave_year = use_year), 0)
        INTO prior_remaining, prior_reserved
        FROM public.leave_quota_effective_allocations a
        WHERE a.employee_id = employee_code_value AND a.leave_type_id = type_id
          AND a.source_quota_year = booking_year AND a.released_at IS NULL
          AND a.leave_document_id IS DISTINCT FROM excluded_id;
        prior_remaining := GREATEST(prior_remaining, 0);
        approved_extra := GREATEST(target.quota_hours - target.new_entitlement_hours - target.carried_forward_hours, 0);
        capacity := GREATEST(0, LEAST(96, target.new_entitlement_hours + prior_remaining + prior_reserved)
            + approved_extra - total_used);
        target_used := total_used - prior_reserved;
        target_hours := GREATEST(0, LEAST(capacity,
            public.vacation_quota_hours_on(target, hire_date, use_date) - target.carried_forward_hours - target_used));
        prior_hours := LEAST(prior_remaining, capacity - target_hours);
    ELSE
        -- Validate every affected date so a later reservation cannot consume an earlier grant twice.
        target_hours := GREATEST(0, LEAST(target.quota_hours - total_used,
            public.vacation_quota_date_capacity(target, hire_date, use_date, excluded_id)));

        IF use_year < booking_year THEN
            SELECT q.* INTO next_quota
            FROM public.leave_quotas q
            JOIN public.leave_quota_yearly_rollovers r USING (employee_id, leave_type_id, quota_year)
            WHERE q.employee_id = employee_code_value AND q.leave_type_id = type_id
              AND q.quota_year = use_year + 1
              AND COALESCE(q.notes, '') <> 'ยอดตั้งต้นจากไฟล์สรุปโควต้า';
            IF FOUND AND next_quota.carried_forward_hours > 0 THEN
                SELECT COALESCE(SUM(a.allocated_hours), 0) INTO next_used
                FROM public.leave_quota_effective_allocations a
                WHERE a.employee_id = employee_code_value AND a.leave_type_id = type_id
                  AND (a.leave_year = use_year + 1 OR a.source_quota_year = use_year + 1)
                  AND a.released_at IS NULL AND a.leave_document_id IS DISTINCT FROM excluded_id;
                carry_to_protect := next_quota.carried_forward_hours - GREATEST(0, next_quota.quota_hours - next_used);
                IF carry_to_protect > 0 THEN
                    SELECT target.quota_hours - COALESCE(SUM(a.allocated_hours), 0)
                    INTO prior_remaining
                    FROM public.leave_quota_effective_allocations a
                    WHERE a.employee_id = employee_code_value AND a.leave_type_id = type_id
                      AND a.source_quota_year = use_year AND a.leave_year <= use_year
                      AND a.released_at IS NULL AND a.leave_document_id IS DISTINCT FROM excluded_id;
                    target_hours := GREATEST(0, LEAST(target_hours, prior_remaining - carry_to_protect));
                END IF;
            END IF;
        END IF;
    END IF;
    RETURN NEXT;
END;
$$;

-- Retroactive changes in a closed year may change the following year's carry-forward.
CREATE OR REPLACE FUNCTION public.refresh_vacation_carry_after_leave(
    employee_code_value VARCHAR, type_id BIGINT, source_year INT)
RETURNS VOID
LANGUAGE plpgsql
AS $$
DECLARE
    next_quota public.leave_quotas%ROWTYPE;
    old_remaining NUMERIC;
    carry_hours NUMERIC;
    carry_reserved NUMERIC;
    excess_hours NUMERIC;
BEGIN
    IF source_year >= EXTRACT(YEAR FROM (CURRENT_TIMESTAMP AT TIME ZONE 'Asia/Bangkok'))
       OR NOT EXISTS (SELECT 1 FROM public.leave_types WHERE id = type_id AND code = 'VACATION') THEN
        RETURN;
    END IF;
    PERFORM q.id FROM public.leave_quotas q
    WHERE q.employee_id = employee_code_value AND q.leave_type_id = type_id
      AND q.quota_year BETWEEN source_year AND source_year + 1
    ORDER BY q.quota_year FOR UPDATE;

    SELECT q.* INTO next_quota
    FROM public.leave_quotas q
    JOIN public.leave_quota_yearly_rollovers r USING (employee_id, leave_type_id, quota_year)
    WHERE q.employee_id = employee_code_value AND q.leave_type_id = type_id
      AND q.quota_year = source_year + 1
      AND COALESCE(q.notes, '') <> 'ยอดตั้งต้นจากไฟล์สรุปโควต้า';
    IF NOT FOUND THEN RETURN; END IF;

    SELECT GREATEST(0, q.quota_hours - COALESCE(
               SUM(a.allocated_hours) FILTER (WHERE a.leave_year <= source_year), 0)),
           COALESCE(SUM(a.allocated_hours) FILTER (WHERE a.leave_year = source_year + 1), 0)
    INTO old_remaining, carry_reserved
    FROM public.leave_quotas q
    LEFT JOIN public.leave_quota_effective_allocations a
      ON a.employee_id = q.employee_id AND a.leave_type_id = q.leave_type_id
     AND a.source_quota_year = q.quota_year
     AND a.released_at IS NULL
    WHERE q.employee_id = employee_code_value AND q.leave_type_id = type_id AND q.quota_year = source_year
    GROUP BY q.id;
    IF NOT FOUND THEN RETURN; END IF;

    carry_hours := LEAST(old_remaining, GREATEST(0, 96 - next_quota.new_entitlement_hours));
    excess_hours := GREATEST(0, old_remaining + next_quota.new_entitlement_hours - 96);
    UPDATE public.leave_quotas
    SET quota_hours = quota_hours - carried_forward_hours + carry_hours,
        carried_forward_hours = carry_hours, annual_excess_hours = excess_hours,
        updated_by = 'SYSTEM', updated_by_name = 'Annual leave quota system'
    WHERE id = next_quota.id
      AND (carried_forward_hours <> carry_hours OR annual_excess_hours <> excess_hours);

    UPDATE public.leave_quota_yearly_rollovers
    SET previous_remaining_hours = GREATEST(0, old_remaining - carry_reserved),
        opening_quota_hours = next_quota.new_entitlement_hours + carry_hours,
        annual_excess_hours = excess_hours
    WHERE employee_id = employee_code_value AND leave_type_id = type_id AND quota_year = source_year + 1;
END;
$$;

CREATE OR REPLACE FUNCTION public.reserve_leave_document_quota(target_document_id BIGINT)
RETURNS VOID
LANGUAGE plpgsql
AS $$
DECLARE
    document_record RECORD;
    leave_type_code VARCHAR(30);
    leave_year_value SMALLINT;
    current_year_value SMALLINT := EXTRACT(YEAR FROM (CURRENT_TIMESTAMP AT TIME ZONE 'Asia/Bangkok'))::SMALLINT;
    target_available NUMERIC;
    prior_available NUMERIC;
    target_amount NUMERIC;
    carry_amount NUMERIC;
    quota_id_value BIGINT;
BEGIN
    SELECT d.* INTO document_record FROM public.leave_documents d WHERE d.id = target_document_id;
    IF NOT FOUND OR document_record.status NOT IN ('PENDING_APPROVAL', 'APPROVED', 'EDIT_REQUESTED') THEN RETURN; END IF;

    leave_year_value := EXTRACT(YEAR FROM document_record.leave_date)::SMALLINT;
    SELECT code INTO leave_type_code FROM public.leave_types WHERE id = document_record.leave_type_id;

    IF leave_type_code = 'VACATION' THEN
        SELECT a.target_hours, a.prior_hours INTO target_available, prior_available
        FROM public.get_vacation_quota_availability(
            document_record.creator_employee_id, document_record.leave_type_id, document_record.leave_date) a;
        IF NOT FOUND OR document_record.leave_hours > target_available + prior_available THEN
            RAISE EXCEPTION 'Insufficient date-effective vacation quota for document %', document_record.document_no
                USING ERRCODE = 'P0001';
        END IF;
        target_amount := LEAST(document_record.leave_hours, target_available);
        carry_amount := document_record.leave_hours - target_amount;

        IF target_amount > 0 THEN
            INSERT INTO public.leave_document_quota_allocations
                (leave_document_id, employee_id, leave_type_id, leave_year, source_quota_year,
                 allocation_type, allocated_hours)
            VALUES (document_record.id, document_record.creator_employee_id, document_record.leave_type_id,
                    leave_year_value, leave_year_value,
                    CASE WHEN leave_year_value > current_year_value THEN 'NEW_ENTITLEMENT' ELSE 'TARGET_YEAR' END,
                    target_amount);
        END IF;
        IF carry_amount > 0 THEN
            INSERT INTO public.leave_document_quota_allocations
                (leave_document_id, employee_id, leave_type_id, leave_year, source_quota_year,
                 allocation_type, allocated_hours)
            VALUES (document_record.id, document_record.creator_employee_id, document_record.leave_type_id,
                    leave_year_value, current_year_value, 'PRIOR_YEAR_BALANCE', carry_amount);
        END IF;
    ELSE
        IF leave_year_value > current_year_value + 1 THEN
            RAISE EXCEPTION 'Advance leave can be booked only through the next quota year' USING ERRCODE = 'P0001';
        END IF;
        SELECT q.id INTO quota_id_value
          FROM public.leave_quotas q
         WHERE q.employee_id = document_record.creator_employee_id
           AND q.leave_type_id = document_record.leave_type_id AND q.quota_year = leave_year_value
         FOR UPDATE;
        IF quota_id_value IS NULL THEN
            RAISE EXCEPTION 'Leave quota has not been configured for year %', leave_year_value USING ERRCODE = 'P0001';
        END IF;
        INSERT INTO public.leave_document_quota_allocations
            (leave_document_id, employee_id, leave_type_id, leave_year, source_quota_year,
             allocation_type, allocated_hours)
        VALUES (document_record.id, document_record.creator_employee_id, document_record.leave_type_id,
                leave_year_value, leave_year_value, 'TARGET_YEAR', document_record.leave_hours);
    END IF;

    INSERT INTO public.leave_quota_movements
        (leave_quota_id, employee_id, leave_type_id, quota_year, movement_type,
         source_type, source_id, reference_no, change_hours, notes, action_by, action_by_name)
    SELECT q.id, a.employee_id, a.leave_type_id, a.source_quota_year, 'LEAVE_RESERVED',
           'LEAVE_DOCUMENT', a.leave_document_id, document_record.document_no,
           -a.allocated_hours,
           CASE a.allocation_type WHEN 'NEW_ENTITLEMENT' THEN 'Reserve next-year new entitlement'
                WHEN 'PRIOR_YEAR_BALANCE' THEN 'Reserve prior-year remaining balance'
                ELSE 'Reserve leave quota' END,
           document_record.creator_employee_id, document_record.creator_name
    FROM public.leave_document_quota_allocations a
    LEFT JOIN public.leave_quotas q
      ON q.employee_id = a.employee_id AND q.leave_type_id = a.leave_type_id
     AND q.quota_year = a.source_quota_year
    WHERE a.leave_document_id = document_record.id AND a.released_at IS NULL;
END;
$$;

CREATE OR REPLACE FUNCTION public.manage_leave_document_quota_allocations()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
DECLARE
    allocation_record RECORD;
    old_active BOOLEAN := FALSE;
    new_active BOOLEAN := FALSE;
    allocation_changed BOOLEAN := FALSE;
BEGIN
    IF TG_OP <> 'INSERT' THEN
        old_active := OLD.status IN ('PENDING_APPROVAL', 'APPROVED', 'EDIT_REQUESTED');
    END IF;
    new_active := NEW.status IN ('PENDING_APPROVAL', 'APPROVED', 'EDIT_REQUESTED');

    IF TG_OP = 'UPDATE' AND OLD.document_no IS DISTINCT FROM NEW.document_no THEN
        UPDATE public.leave_quota_movements SET reference_no = NEW.document_no
        WHERE source_type = 'LEAVE_DOCUMENT' AND source_id = NEW.id;
    END IF;

    allocation_changed := TG_OP = 'INSERT'
        OR OLD.creator_employee_id IS DISTINCT FROM NEW.creator_employee_id
        OR OLD.leave_type_id IS DISTINCT FROM NEW.leave_type_id
        OR OLD.leave_date IS DISTINCT FROM NEW.leave_date
        OR OLD.leave_hours IS DISTINCT FROM NEW.leave_hours
        OR old_active IS DISTINCT FROM new_active;

    IF NOT allocation_changed THEN RETURN NEW; END IF;

    IF TG_OP <> 'INSERT' AND old_active THEN
        FOR allocation_record IN
            SELECT a.*, q.id AS quota_id
            FROM public.leave_document_quota_allocations a
            LEFT JOIN public.leave_quotas q
              ON q.employee_id = a.employee_id AND q.leave_type_id = a.leave_type_id
             AND q.quota_year = a.source_quota_year
            WHERE a.leave_document_id = OLD.id AND a.released_at IS NULL
            FOR UPDATE OF a
        LOOP
            INSERT INTO public.leave_quota_movements
                (leave_quota_id, employee_id, leave_type_id, quota_year, movement_type,
                 source_type, source_id, reference_no, change_hours, notes, action_by, action_by_name)
            VALUES (allocation_record.quota_id, allocation_record.employee_id,
                    allocation_record.leave_type_id, allocation_record.source_quota_year,
                    'LEAVE_RETURNED', 'LEAVE_DOCUMENT', OLD.id, NEW.document_no,
                    allocation_record.allocated_hours, 'Return quota to its original source year',
                    'SYSTEM', 'Annual leave quota system');
        END LOOP;
        UPDATE public.leave_document_quota_allocations
           SET released_at = CURRENT_TIMESTAMP,
               release_reason = CASE WHEN new_active THEN 'DOCUMENT_REALLOCATED' ELSE 'DOCUMENT_INACTIVE' END
         WHERE leave_document_id = OLD.id AND released_at IS NULL;
    END IF;

    IF new_active THEN PERFORM public.reserve_leave_document_quota(NEW.id); END IF;

    IF old_active THEN
        PERFORM public.refresh_vacation_carry_after_leave(
            OLD.creator_employee_id, OLD.leave_type_id, EXTRACT(YEAR FROM OLD.leave_date)::INT);
    END IF;
    IF new_active AND (NOT old_active OR
        (NEW.creator_employee_id, NEW.leave_type_id, EXTRACT(YEAR FROM NEW.leave_date))
            IS DISTINCT FROM (OLD.creator_employee_id, OLD.leave_type_id, EXTRACT(YEAR FROM OLD.leave_date))) THEN
        PERFORM public.refresh_vacation_carry_after_leave(
            NEW.creator_employee_id, NEW.leave_type_id, EXTRACT(YEAR FROM NEW.leave_date)::INT);
    END IF;
    RETURN NEW;
END;
$$;

COMMIT;
