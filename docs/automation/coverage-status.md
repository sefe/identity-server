# Automation coverage status

- Source revision: `9975c892cd112ad51f25d143fd5f3c5dcdebd02d` (sefe/identity-server)
- Measured coverage: unavailable
- Status: implemented but not executed
- Owner: framework-implementation
- Update rule: implemented counts follow the materialised test inventory. Only CI trx evidence moves the executed and passing columns.

## Table 1: Api (`automation/IdentityServer.Automation.Api`)

| Suite | Planned | Implemented | Executed | Passing | Blockers |
|---|---|---|---|---|---|
| Anonymous | 16 (API-ANON-001..012, RISK-SEC-03, RISK-SEC-04, RISK-SEC-05, RISK-OBS-02) | 16 | 0 | 0 | AUTOMATION_DATA_PREFIX for OBS-02a |
| M2M | 12 | 12 | 0 | 0 | M2M and limited clients (UNK-02) |
| TokenExchange | 11 | 11 | 0 | 0 | CHANGED: the suite requires ENTRA_TENANT_ID, ENTRA_SUBJECT_CLIENT_ID, ENTRA_SUBJECT_SCOPE and ENTRA_SUBJECT_CLIENT_SECRET, plus the IDS_TX_* inputs. If any is absent, all 11 tests fail closed with PREREQ_MISSING, although only TX-007 uses the app-only Entra subject (UNK-03). |
| Introspection | 3 | 3 | 0 | 0 | UNK-06 |
| UserToken | 5 | 5 | 0 | 0 | Loopback client (UNK-02) |
| AdminRead | 8 | 8 | 0 | 0 | Personas (UNK-04) |
| AdminWrite | 16 (API-ADMW-001..011, RISK-SEC-01, RISK-DI-01, RISK-SEC-02, RISK-DI-02, RISK-DI-03) | 16 | 0 | 0 | CONFIG_PROPAGATION_MAX_SECONDS (an owner decision, 1..300); TEST_SYSTEM_PERMISSION_ENV_ID (UNK-05) |
| **Total** | **71** | **71** | **0** | **0** | |
| Support (API-SUP-001..009) | 9 | 9 | 0 | - | Harness checks, not product coverage |

## Table 2: Ui (`automation/IdentityServer.Automation.Ui`)

Totals for UI-J01..UI-J10: 10 journeys, 35 tests and 7 support checks are planned. Of these, 10 journeys, 35 tests and 7 support checks are implemented, and 0 have been executed. The journey identity and metadata come from `automation/IdentityServer.Automation.Ui/coverage/ui-coverage-map.json`.

| Journey | Suite | Test class | Implemented | Executed | Notes |
|---|---|---|---|---|---|
| UI-J01 | Anonymous | `automation/IdentityServer.Automation.Ui/Journeys/Anonymous/AdminAnonymousRedirectTests.cs` | yes | no | Finding UI-FND-02 |
| UI-J02 | Anonymous | `automation/IdentityServer.Automation.Ui/Journeys/Anonymous/IdsAccountPagesTests.cs` | yes | no | Excludes Anonymous_root_redirects_to_account_login (REC-01); finding UI-FND-01 stays open |
| UI-J03 | Journey | `automation/IdentityServer.Automation.Ui/Journeys/Journey/SignInAndListGridTests.cs` | yes | no | Personas (UNK-04) |
| UI-J04 | Journey | `automation/IdentityServer.Automation.Ui/Journeys/Journey/ApplicationLifecycleTests.cs` | yes | no | TEST_SYSTEM_PERMISSION_ENV_DISPLAY_NAME, mapped to TEST_SYSTEM_PERMISSION_ENV_ID |
| UI-J05 | Journey | `automation/IdentityServer.Automation.Ui/Journeys/Journey/ApiResourceLifecycleTests.cs` | yes | no | TEST_SYSTEM_PERMISSION_ENV_DISPLAY_NAME |
| UI-J06 | Journey | `automation/IdentityServer.Automation.Ui/Journeys/Journey/SecretAndExpiryBannerTests.cs` | yes | no | UI_SEED_EXPIRED_SECRET_APP_ID, UI_SEED_EXPIRING_SECRET_APP_ID, UI_SEED_NOEXPIRY_SECRET_APP_ID |
| UI-J07 | Journey | `automation/IdentityServer.Automation.Ui/Journeys/Journey/HistoryUndoTests.cs` | yes | no | TEST_SYSTEM_PERMISSION_ENV_DISPLAY_NAME |
| UI-J08 | Journey | `automation/IdentityServer.Automation.Ui/Journeys/Journey/RoleExportImportTests.cs` | yes | no | TEST_SYSTEM_PERMISSION_ENV_DISPLAY_NAME |
| UI-J09 | Journey | `automation/IdentityServer.Automation.Ui/Journeys/Journey/SystemPermissionRoleTests.cs` | yes | no | TEST_SP_ENVIRONMENT_NAME, TEST_ROLE_ASSIGNEE_DISPLAY_NAME |
| UI-J10 | Journey | `automation/IdentityServer.Automation.Ui/Journeys/Journey/ReaderReadOnlyAndLogoutTests.cs` | yes | no | UI_SEED_* inputs, Reader persona |
| Support | - | `automation/IdentityServer.Automation.Ui/Support/` | 7 checks | 0 | Harness checks, not product coverage |

Journey blockers:

- The UI_SEED_* inputs.
- The Reader, Writer and Admin personas (UNK-04).
- TEST_SYSTEM_PERMISSION_ENV_DISPLAY_NAME, which must map to exactly one environment: TEST_SYSTEM_PERMISSION_ENV_ID.

## Gaps with no asserted outcome

- RISK-DI-03b: history ordering under concurrent updates (needs an owner decision).
- NFRs without thresholds (UNK-08).
- Production-only rules: CON-01 and the REQ-IDS-API-005 PR branch.
- RISK-RES-01, RISK-RES-02, RISK-OBS-01 and RISK-SEC-07: no fault-injection or log-query contract exists.

## Source-backed deviations

- API-ADMW-007: empty roles return a model-validation 400.
- API-ADMW-010: uses the whitelisted environment name `Development` (SystemPermissionEnvironmentNames).

## Total

Implemented: 97 items (71 API + 9 API support + 10 UI journeys + 7 UI support). Executed: 0.
