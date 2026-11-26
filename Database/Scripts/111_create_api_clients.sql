BEGIN;

CREATE TABLE IF NOT EXISTS public.api_clients
(
    id UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    client_id VARCHAR(80) NOT NULL UNIQUE,
    display_name VARCHAR(200) NOT NULL,
    secret_hash CHAR(64) NOT NULL,
    token_version INTEGER NOT NULL DEFAULT 1,
    is_active BOOLEAN NOT NULL DEFAULT TRUE,
    created_by VARCHAR(50) NOT NULL,
    updated_by VARCHAR(50) NOT NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TIMESTAMPTZ NOT NULL DEFAULT CURRENT_TIMESTAMP,
    secret_rotated_at TIMESTAMPTZ NOT NULL DEFAULT CURRENT_TIMESTAMP,
    last_authenticated_at TIMESTAMPTZ
);

INSERT INTO public.application_pages
    (page_key, page_name, route_path, category_name, display_order, is_active, is_enabled)
VALUES
    ('API_CLIENTS', 'จัดการบัญชี API Client', '/system/api-clients', 'การจัดการระบบ', 112, TRUE, TRUE)
ON CONFLICT (page_key) DO UPDATE SET
    page_name = EXCLUDED.page_name,
    route_path = EXCLUDED.route_path,
    category_name = EXCLUDED.category_name,
    display_order = EXCLUDED.display_order,
    is_active = TRUE;

INSERT INTO public.application_page_actions
    (application_page_id, action_key, action_name, description, display_order, is_active)
SELECT page.id, action.action_key, action.action_name, action.description, action.display_order, TRUE
FROM public.application_pages page
CROSS JOIN (VALUES
    ('VIEW_CLIENTS', 'ดู API Client', 'ดูรายการและสถานะบัญชีสำหรับเรียก API', 10),
    ('CREATE_CLIENT', 'สร้าง API Client', 'สร้างบัญชีใหม่สำหรับระบบภายนอก', 20),
    ('ROTATE_SECRET', 'เปลี่ยน Secret', 'ออก Secret ใหม่และยกเลิก Token เดิม', 30),
    ('ENABLE_DISABLE_CLIENT', 'เปิด/ปิด API Client', 'ควบคุมสิทธิ์และยกเลิก Token เดิม', 40)
) AS action(action_key, action_name, description, display_order)
WHERE page.page_key = 'API_CLIENTS'
ON CONFLICT (application_page_id, action_key) DO UPDATE SET
    action_name = EXCLUDED.action_name,
    description = EXCLUDED.description,
    display_order = EXCLUDED.display_order,
    is_active = TRUE;

-- Grant API_CLIENTS page/actions explicitly through permission management.
-- Access to LOCAL_ACCOUNTS does not imply access to integration credentials.
COMMIT;
