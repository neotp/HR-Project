BEGIN;

UPDATE public.leave_types
SET name_th = 'ลาพักร้อน/ลากิจรับเงิน'
WHERE code = 'VACATION'
  AND name_th IS DISTINCT FROM 'ลาพักร้อน/ลากิจรับเงิน';

COMMIT;
