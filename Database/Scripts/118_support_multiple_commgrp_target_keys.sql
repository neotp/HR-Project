BEGIN;

CREATE TABLE IF NOT EXISTS public.comm_group_target_keys
(
    comm_group_id BIGINT NOT NULL REFERENCES public.comm_groups(id) ON DELETE CASCADE,
    target_key VARCHAR(200) NOT NULL CHECK (BTRIM(target_key) <> ''),
    created_at TIMESTAMPTZ NOT NULL DEFAULT CURRENT_TIMESTAMP,
    created_by VARCHAR(100)
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_comm_group_target_keys_group_key_ci
    ON public.comm_group_target_keys(comm_group_id, LOWER(BTRIM(target_key)));

INSERT INTO public.comm_group_target_keys(comm_group_id,target_key,created_by)
SELECT id,BTRIM(commgrp_target_key),'Migration 118'
FROM public.comm_groups
WHERE NULLIF(BTRIM(commgrp_target_key),'') IS NOT NULL
ON CONFLICT DO NOTHING;

COMMENT ON TABLE public.comm_group_target_keys IS
    'Individual source keys per Comm.Group; a source key can occur under multiple group names.';

COMMIT;
