BEGIN;

INSERT INTO public.application_pages
    (page_key, page_name, route_path, category_name, display_order)
VALUES
    ('LEAVE_VERIFY', 'การลารอVerify', '/leave/verify', 'การลา', 25)
ON CONFLICT (page_key) DO NOTHING;

COMMIT;
