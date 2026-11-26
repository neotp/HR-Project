BEGIN;

ALTER TABLE public.comm_groups
    ADD COLUMN IF NOT EXISTS commgrp_target_key VARCHAR(200);

CREATE UNIQUE INDEX IF NOT EXISTS ux_comm_groups_target_key_ci
    ON public.comm_groups (LOWER(BTRIM(commgrp_target_key)))
    WHERE commgrp_target_key IS NOT NULL;

COMMIT;
