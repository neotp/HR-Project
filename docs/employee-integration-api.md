# Employee integration API

`GET /api/integrations/employees` returns active employees for system-to-system use.
Only the employee fields listed below are exported; the full employee profile is not exposed.

## Authentication

Create an API Client from **จัดการ API Client** (`/system/api-clients`). The
generated Client ID and Client Secret are shown only once. Store the secret in
the calling system's secret store, not in source code. Each external system
should have its own API Client.

Request a 15-minute token:

```http
POST /api/integration-auth/token
Content-Type: application/json

{"clientId":"hrm_...","clientSecret":"..."}
```

The response contains `accessToken`, `tokenType: "Bearer"`, and `expiresIn: 900`.
The caller requests a new token when the old one expires; there is no refresh
token. Rotating a secret or disabling a client immediately invalidates issued
tokens. These tokens can access only this employee integration API, not the HR
web UI or regular HR endpoints. Employee local-login tokens and Entra user
tokens cannot access this endpoint.

## Request

```http
GET /api/integrations/employees
Authorization: Bearer <api-client-access-token>
```

Omit `page` and `pageSize` to return every matching active employee in one response.
In this mode, `page` is 1, `pageSize` equals the number of items returned, and
`hasMore` is false. Optional `employeeCode` filters to one active employee.

Sending either `page` or `pageSize` enables pagination. The defaults in that mode
are page 1 and 100 items per page, with a permitted `pageSize` of 1–200. Continue
requesting the next page while `hasMore` is true. Missing optional data is
returned as `null`.

## Response shape

```json
{
  "page": 1,
  "pageSize": 1,
  "hasMore": false,
  "items": [
    {
      "employeeCode": "004193",
      "nameTh": "ชื่อ นามสกุล",
      "nameEn": "First Last",
      "email": "employee@sisthai.com",
      "extension": "1234",
      "businessUnit": "BU",
      "department": "IS",
      "position": "Position",
      "buBrand": "Enterprise, Networking",
      "supervisor": { "employeeCode": "000001", "name": "ชื่อหัวหน้า" },
      "reportingTo": [
        {
          "typeCode": "LEAVE_APPROVE",
          "nameTh": "Reporting To (Leave Approve)",
          "nameEn": "Reporting To (Leave Approve)",
          "person": { "employeeCode": "000002", "name": "ชื่อผู้อนุมัติ" }
        },
        {
          "typeCode": "ADD_ACTICAL_APPROVE",
          "nameTh": "Reporting To (Add Actical Approve)",
          "nameEn": "Reporting To (Add Actical Approve)",
          "person": null
        }
      ]
    }
  ]
}
```

`reportingTo` is an array sourced from active `REPORTING_TO_TYPE` master items.
New types appear automatically with a stable `typeCode`, including when an
employee has no assigned person (`person: null`). Consumers should use
`typeCode`, not display names, for their own mappings.

`buBrand` lists the active Product BU names from the employee's current product
target assignments, separated by commas with duplicate names removed. An
employee without an active Product BU assignment has an empty string.

## Deployment

Run the idempotent database migration `database/Scripts/111_create_api_clients.sql`
(or start the API with `--migrate-api-clients`) before deploying the new API.
Then grant the `API_CLIENTS` page and the needed management actions through the
existing permission-management screen. No administrator is granted access to
integration credentials automatically. The integration token signing key is
derived from the existing `LocalJwt:SigningKey`; no new secret is required in
Kubernetes, but changing that signing key invalidates existing integration tokens.
