# IdentityServer automation

## 1. Overview

Two black-box automation projects test the deployed IdentityServer token service and the Admin Portal.

- `IdentityServer.Automation.Api` runs HTTP checks against:
  - the OIDC protocol endpoints (discovery, client credentials, PKCE code exchange, RFC 8693 token exchange and introspection);
  - the IdentityServer M2M API;
  - the Admin Portal REST API (RBAC, lifecycle, validation, history and role import).

  It uses Duende.IdentityModel. It uses Playwright only to obtain real PKCE user tokens through Entra.
- `IdentityServer.Automation.Ui` runs Playwright .NET journeys UI-J01..UI-J10 against the Blazor/Telerik Admin Portal and the IdentityServer account pages.

Both projects:

- are C# on NUnit 4.4.0 with VSTest, target net10.0 and use standalone locked NuGet manifests;
- never reference product assemblies;
- run only EnvironmentFree tests under a plain `dotnet test`;
- need an explicit filter to run deployed suites;
- fail closed when an input is missing. A test is never skipped, marked inconclusive or reported as passing in that case.

Status: implemented but not executed. Measured coverage is unavailable. For details, see:

- `docs/automation/coverage-status.md`;
- `automation/IdentityServer.Automation.Ui/coverage/ui-coverage-map.json`;
- each project's `technology-choices.md`.

## 2. Layout

```text
automation/
  IdentityServer.Automation.Api/
    IdentityServer.Automation.Api.csproj   locked NUnit/VSTest project, net10.0
    nuget.config                           nuget.org only
    Directory.Build.props                  stops repository build props from applying
    Directory.Packages.props               turns off the root central package management
    .editorconfig
    appsettings.automation.json            non-secret defaults: timeouts, diagnostics caps, AlwaysForbiddenTiers
    suites.json                            per-suite input manifest (symbol names only)
    technology-choices.md
    Shared/                                AutomationSettings, PrerequisiteGuard, Redaction, TestData, EntraLoginAdapter
    Infrastructure/                        ApiSuiteContext, AdminApiClient, ProtocolClients, PkceUserTokenProvider,
                                           Assertions, RedactingLoggingHandler, Contracts/ProductContracts.cs
    Deployed/<Suite>/                      Anonymous, M2M, TokenExchange, Introspection, UserToken, AdminRead, AdminWrite
    Support/                               EnvironmentFree guard, manifest, protocol, redaction and source-scan tests
    TestData/role-import-client.template.json
  IdentityServer.Automation.Ui/
    IdentityServer.Automation.Ui.csproj, nuget.config, Directory.Build.props, Directory.Packages.props,
    .editorconfig, appsettings.automation.json, suites.json, technology-choices.md
    Shared/                                byte-identical copy of the Api Shared/ folder
    Infrastructure/                        BrowserSessionFixture, UiDiagnostics
    Adapters/                              AdminShell, GridComponent, ApplicationsPage, ApplicationEditor, ApiResourcesPage,
                                           SystemPermissionsPage, EnvironmentPicker, SecretList, HistoryTimeline,
                                           RoleImportWizard, IdsLoginPage
    Journeys/Anonymous/, Journeys/Journey/ one [SetUpFixture] per suite namespace
    Support/                               CoverageMapIntegrityTests, HarnessGuardTests
    coverage/ui-coverage-map.json          versioned UI journey map (UI-J01..UI-J10)
docs/automation/                           README.md (this file), coverage-status.md
.github/workflows/                         automation-api.yml, automation-ui.yml
```

The two `Shared/` folders must stay byte-identical. CI enforces this with `git diff --no-index --exit-code Shared ../IdentityServer.Automation.Ui/Shared`. `dotnet restore --locked-mode` needs each project's `packages.lock.json`. The package resolver produces that file, and it is never edited by hand.

## 3. Local run

Run from either project directory:

```bash
cd automation/IdentityServer.Automation.Api   # or automation/IdentityServer.Automation.Ui
dotnet restore --locked-mode
dotnet build --no-restore -c Release
dotnet test --no-build -c Release
```

Plain `dotnet test` uses the csproj default filter `TestCategory!=Deployed`, so it runs only EnvironmentFree tests and needs no inputs. An explicit `--filter` replaces that default.

To run a deployed suite:

1. Install Chromium for browser suites (section 7).
2. Export every input that section 4 lists for that suite into the current shell's process environment.
3. Run:

```bash
dotnet test --no-build -c Release --filter 'TestCategory=Deployed&TestCategory=<Suite>'
```

`<Suite>` is one of:

- Api: `Anonymous`, `M2M`, `TokenExchange`, `Introspection`, `UserToken`, `AdminRead` or `AdminWrite`;
- Ui: `Anonymous` or `Journey`.

Rules for local runs:

- Inputs are read only from process environment variables. Never write them into `appsettings.automation.json`, a launch profile or any other committed file.
- Mutating suites (Api AdminWrite, Ui Journey) also need `AUTOMATION_ALLOW_MUTATION=true`.
- Locally the run ID is a GUID. In CI it is the GitHub run ID plus the attempt number.

## 4. Inputs

### Suite identity

Each suite has one `[SetUpFixture]` in its own namespace. Its `SuiteName` equals the matching `Categories` constant and the `name` in `suites.json`. Api fixtures derive from `ApiSuiteFixtureBase` and override only `OnContextReadyAsync`, the single hook that runs after prerequisites and role preflights pass.

### Rules

- `Require`, `Optional` and `Flag` accept only symbols the active suite declares in its `suites.json`. Any other symbol fails with `PREREQ_UNDECLARED`. Tests never read environment variables directly.
- A missing required input fails the suite in its `[SetUpFixture]` with `PREREQ_MISSING`. A malformed input fails with `PREREQ_INVALID`. Error messages name the symbol and never echo its value.
- Class-scoped inputs are checked in the `OneTimeSetUp` of the classes that use them. A missing or invalid class-scoped input fails that class and never skips it.
  - `CONFIG_PROPAGATION_MAX_SECONDS` must be an integer from 1 to 300.
  - `ADMIN_SECRET_MAX_VALIDITY_YEARS` must be an integer from 1 to 99.
  - Api Anonymous needs `AUTOMATION_DATA_PREFIX` for the RISK-OBS-02a scheme name.
- TokenExchange requires `ENTRA_TENANT_ID`, `ENTRA_SUBJECT_CLIENT_ID`, `ENTRA_SUBJECT_SCOPE` and `ENTRA_SUBJECT_CLIENT_SECRET` at suite level. If any of them is missing, all 11 TokenExchange tests fail closed, even though only TX-007 uses them.
- `TEST_SP_ENVIRONMENT_NAME` must be a name the product allows: `Development`, `QA`, `Integration`, `UAT`, `Staging`, `Pre Production`, `Fix on Fail` or `Production`.
- `TEST_SYSTEM_PERMISSION_ENV_DISPLAY_NAME` must match exactly one environment visible to the Writer, and that environment's ID must be `TEST_SYSTEM_PERMISSION_ENV_ID`.
  - `AssertWriteEnvironmentBindingAsync` enforces this from the picker's filtered datasource read.
  - Zero matches, several matches or a different ID fail with `PREREQ_INVALID`.
- Values that must be URLs must be absolute https URLs with no path beyond `/`. `ADMIN_OIDC_REDIRECT_URI` must start with `ADMIN_BASE_URL`. `AUTOMATION_DATA_PREFIX` must match `^[a-z0-9-]{3,12}$`.
- Browser suites run a role preflight. The decoded token's `role` claim must contain the expected Reader, User or Admin role. Otherwise the suite fails with `PREREQ_ROLE_MAPPING`.
- In CI, the preflight step checks only whether each declared symbol is present. A symbol declared in `suites.json` that has no workflow mapping fails as `PREREQ_UNMAPPED`.

### Common inputs (every suite in both projects)

| Symbol | Kind | Scope | Purpose |
|---|---|---|---|
| IDS_BASE_URL | var | required | IdentityServer base URL. The discovery issuer must equal it. |
| ADMIN_BASE_URL | var | required | Admin Portal base URL. |
| AUTOMATION_TARGET_TIER | var | required | Name of the tier under test. It is checked against the forbidden tiers. |
| AUTOMATION_FORBIDDEN_TIERS | var | optional | Extra tiers to treat as forbidden, added to the always-forbidden PR and PROD. A forbidden tier rejects mutation. |
| IDS_ENV_NAME | var | optional | The deployed IdentityServer `--env` value. It decides the expected Swagger exposure (UNK-07). |

### Browser-optional inputs (Api TokenExchange, UserToken, AdminRead and AdminWrite; both Ui suites)

| Symbol | Kind | Scope | Purpose |
|---|---|---|---|
| IDS_EXTERNAL_PROVIDER_DISPLAY_NAME | var | browser-optional | Display name of the Entra provider button on the IdentityServer login page. |
| AUTOMATION_CAPTURE_TRACES | var (dispatch input `upload_traces`) | browser-optional | Turns on Playwright trace capture for failed browser tests. |

### Api: Anonymous

| Symbol | Kind | Scope | Purpose |
|---|---|---|---|
| AUTOMATION_DATA_PREFIX | var | class-scoped | Builds the unknown external scheme name `{prefix}-{runId8}` for RISK-OBS-02a. |

### Api: M2M

| Symbol | Kind | Scope | Purpose |
|---|---|---|---|
| IDS_M2M_CLIENT_ID | var | required | client_credentials client with `m2m=True` and the scopes `identityserver.clients.read` and `identityserver.reports.read`. |
| IDS_LIMITED_CLIENT_ID | var | required | Client that lacks either m2m or the scope. Used for the 403 cases. |
| IDS_M2M_CLIENT_SECRET | secret | required | Secret of the M2M client. |
| IDS_LIMITED_CLIENT_SECRET | secret | required | Secret of the limited client. |

### Api: TokenExchange

| Symbol | Kind | Scope | Purpose |
|---|---|---|---|
| IDS_TX_CLIENT_ID | var | required | Client allowed the token-exchange grant. |
| IDS_TX_SUBJECT_CLIENT_ID | var | required | User-token client that issues the subject token through a Reader PKCE login. |
| IDS_TX_SUBJECT_SCOPE | var | required | Scope requested for the subject token. |
| IDS_TX_SUBJECT_REDIRECT_URI | var | required | Redirect URI registered for the subject-token client. |
| ADMIN_OIDC_REDIRECT_URI | var | required | Redirect URI registered for `identityserver.admin`. Used by the role preflight. |
| ENTRA_TENANT_ID | var | required | Entra tenant of the app-only token used by TX-007. |
| ENTRA_SUBJECT_CLIENT_ID | var | required | Entra app registration used by TX-007. |
| ENTRA_SUBJECT_SCOPE | var | required | Scope of the Entra app-only token used by TX-007. |
| IDS_M2M_CLIENT_ID | var | required | M2M client for the cases that need a client-credentials token. |
| IDS_TX_CLIENT_SECRET | secret | required | Secret of the token-exchange client. |
| ENTRA_SUBJECT_CLIENT_SECRET | secret | required | Secret of the Entra app registration used by TX-007. |
| ADMIN_READER_USERNAME | secret | required | Entra Reader test account. |
| ADMIN_READER_PASSWORD | secret | required | Reader account credential. |
| IDS_M2M_CLIENT_SECRET | secret | required | Secret of the M2M client. |

### Api: Introspection

| Symbol | Kind | Scope | Purpose |
|---|---|---|---|
| IDS_INTROSPECTION_API_NAME | var | required | API resource that authenticates to the introspection endpoint. |
| IDS_REFERENCE_CLIENT_ID | var | required | Client that issues reference tokens. |
| IDS_M2M_CLIENT_ID | var | required | M2M client that issues JWT access tokens. |
| IDS_INTROSPECTION_API_SECRET | secret | required | Secret of the introspection API resource. |
| IDS_REFERENCE_CLIENT_SECRET | secret | required | Secret of the reference-token client. |
| IDS_M2M_CLIENT_SECRET | secret | required | Secret of the M2M client. |

### Api: UserToken

| Symbol | Kind | Scope | Purpose |
|---|---|---|---|
| ADMIN_OIDC_REDIRECT_URI | var | required | Redirect URI registered for `identityserver.admin`. The Blazor default `{ADMIN_BASE_URL}/authentication/login-callback` must be confirmed. |
| IDS_LOOPBACK_CLIENT_ID | var | required | Client used for the loopback redirect-URI cases (REQ-OIDC-007). |
| IDS_LOOPBACK_REDIRECT_URI | var | required | Loopback redirect URI registered for that client. |
| ADMIN_READER_USERNAME | secret | required | Entra Reader test account. |
| ADMIN_READER_PASSWORD | secret | required | Reader account credential. |

### Api: AdminRead

| Symbol | Kind | Scope | Purpose |
|---|---|---|---|
| ADMIN_OIDC_REDIRECT_URI | var | required | Redirect URI registered for `identityserver.admin`. |
| IDS_M2M_CLIENT_ID | var | required | M2M token that lacks the admin scope. Used for the Admin 403 cases. |
| ADMIN_READER_USERNAME | secret | required | Entra Reader test account. |
| ADMIN_READER_PASSWORD | secret | required | Reader account credential. |
| IDS_M2M_CLIENT_SECRET | secret | required | Secret of the M2M client. |

### Api: AdminWrite (mutating, not merge-eligible)

| Symbol | Kind | Scope | Purpose |
|---|---|---|---|
| ADMIN_OIDC_REDIRECT_URI | var | required | Redirect URI registered for `identityserver.admin`. |
| TEST_SYSTEM_PERMISSION_ENV_ID | var | required | Positive integer ID of the system-permission environment the Writer may change. The Writer preflight checks it. |
| AUTOMATION_DATA_PREFIX | var | required | Prefix for every created name. Must match `^[a-z0-9-]{3,12}$`. |
| AUTOMATION_ALLOW_MUTATION | var (dispatch input `allow_mutation`) | required | Must be `true` before any write. |
| IDS_M2M_CLIENT_ID | var | required | M2M client used for the Admin-to-IdentityServer propagation checks. |
| AUTOMATION_ALLOW_SWEEP | var | optional | `true` turns on the orphan sweep (section 8). |
| CONFIG_PROPAGATION_MAX_SECONDS | var | class-scoped | Integer from 1 to 300. Maximum wait for an Admin change to reach IdentityServer. |
| ADMIN_SECRET_MAX_VALIDITY_YEARS | var | class-scoped | Integer from 1 to 99. Longest secret validity the Admin Portal accepts. |
| ADMIN_READER_USERNAME / ADMIN_READER_PASSWORD | secret | required | Reader account (read-only observer). |
| ADMIN_WRITER_USERNAME / ADMIN_WRITER_PASSWORD | secret | required | Writer account (Reader and User roles). Makes the changes. |
| ADMIN_ADMIN_USERNAME / ADMIN_ADMIN_PASSWORD | secret | required | Admin account. Used for full-visibility checks, cleanup and the sweep. |
| IDS_M2M_CLIENT_SECRET | secret | required | Secret of the M2M client. |

### Ui: Anonymous

| Symbol | Kind | Scope | Purpose |
|---|---|---|---|
| ADMIN_OIDC_REDIRECT_URI | var | required | Redirect URI expected in the anonymous Admin redirect (UI-J01). |
| IDS_EXTERNAL_PROVIDER_DISPLAY_NAME | var | optional | Entra provider button expected on the IdentityServer login page (UI-J02). |

### Ui: Journey (mutating, not merge-eligible)

| Symbol | Kind | Scope | Purpose |
|---|---|---|---|
| TEST_SYSTEM_PERMISSION_ENV_ID | var | required | Environment ID that the Writer may change. |
| TEST_SYSTEM_PERMISSION_ENV_DISPLAY_NAME | var | required | Picker display name. Must match exactly one Writer-visible environment, the one with ID `TEST_SYSTEM_PERMISSION_ENV_ID`. |
| AUTOMATION_DATA_PREFIX | var | required | Prefix for every created name. |
| AUTOMATION_ALLOW_MUTATION | var (dispatch input `allow_mutation`) | required | Must be `true`. |
| ADMIN_OIDC_REDIRECT_URI | var | required | Redirect URI registered for `identityserver.admin`. |
| UI_SEED_EXPIRED_SECRET_APP_ID | var | required | Seeded application with an expired secret (UI-J06). |
| UI_SEED_EXPIRING_SECRET_APP_ID | var | required | Seeded application with a secret inside the expiry-warning window (UI-J06). |
| UI_SEED_NOEXPIRY_SECRET_APP_ID | var | required | Seeded application with a secret that never expires (UI-J06). |
| UI_READONLY_APPLICATION_ID | var | required | Existing application the Reader opens read-only (UI-J10). |
| TEST_ROLE_MAPPING_GROUP_ID | var | required | Group ID used in the role export and import wizard (UI-J08). |
| TEST_SP_ENVIRONMENT_NAME | var | required | Environment name used by UI-J09. Must be one of the allowed names listed above. |
| TEST_ROLE_ASSIGNEE_DISPLAY_NAME | var | required | Display name chosen in the system-permission role picker (UI-J09). |
| ADMIN_SECRET_MAX_VALIDITY_YEARS | var | required | Integer from 1 to 99. Longest secret validity the Admin Portal accepts. |
| ADMIN_READER_USERNAME / ADMIN_READER_PASSWORD | secret | required | Reader account. |
| ADMIN_WRITER_USERNAME / ADMIN_WRITER_PASSWORD | secret | required | Writer account. |
| ADMIN_ADMIN_USERNAME / ADMIN_ADMIN_PASSWORD | secret | required | Admin account for class-level cleanup. |

### Workflow-only settings (not in suites.json)

| Symbol | Kind | Purpose |
|---|---|---|
| AUTOMATION_RUNNER_LABEL | var | Runner label for the deployed job. Defaults to `ubuntu-latest`. Use a self-hosted runner if hosted runners cannot reach the tier (UNK-01). |
| PLAYWRIGHT_DOWNLOAD_HOST | var (Api) / runner environment (Ui) | Optional Chromium download mirror. Must be an absolute https URL. automation-api.yml maps `vars.PLAYWRIGHT_DOWNLOAD_HOST`. automation-ui.yml reads only the runner's own environment. |

## 5. CI

The workflows are `.github/workflows/automation-api.yml` and `.github/workflows/automation-ui.yml`. Both run only on `workflow_dispatch`. Inputs:

- `target_environment` (`automation-nonprod`);
- `suite` (one suite, or `all-read-only` for every merge-eligible suite that does not mutate);
- `allow_mutation` (default false);
- `upload_traces` (default false).

Permissions are `contents: read`.

### Job `environment-free`

Runs on `ubuntu-latest`, with a 20-minute timeout, no environment and no secrets. Steps:

1. Locked restore.
2. Build.
3. Default-filter tests (`<Project>-environment-free.trx`).
4. Shared parity diff.
5. A `*.cs` TLS-bypass scan that skips comment lines.
6. A vulnerability gate that fails on High or Critical findings.

It uploads the `api-environment-free` or `ui-environment-free` artifact (14 days, `*.dmp` excluded).

### Job `deployed`

Runs only for `workflow_dispatch` on `refs/heads/main` of `sefe/identity-server`, in the selected GitHub Environment. A ref-guard step checks the same condition again. Steps:

1. Checkout of `github.sha`.
2. Suite selection from `suites.json`. Mutating suites are rejected unless `allow_mutation` is true.
3. A presence-only preflight. It writes `TestResults/preflight.json` (Api) or `TestResults/prerequisites.json` (Ui).
4. Restore and build.
5. Chromium install with the https check. Api installs Chromium only when a browser suite is selected; Ui always installs it.
6. One step per suite. Each suite step gets only the vars and secrets that suite declares, plus the common and browser-optional ones.

Suite steps run `dotnet test --no-build -c Release --filter 'TestCategory=Deployed&TestCategory=<Suite>' --blame-hang-timeout <H> --blame-hang-dump-type none`. They write `<Project>-<Suite>.trx` to `TestResults`.

### Concurrency

Mutating Api and Ui runs share the concurrency group `automation-nonprod-mutation` with `cancel-in-progress: false`. GitHub keeps only one pending run per group, so a newer dispatch cancels an older pending one. If your run is cancelled while pending, dispatch it again. Read-only runs use `automation-api-deployed-<ref>` or `automation-ui-deployed-<ref>`.

### Hang budget

- `--blame-hang-timeout` is `20m` for AdminWrite and `10m` for every other Api and Ui suite.
- The dump type is always `none`, because a dump would contain tokens.
- Every bounded wait (`CONFIG_PROPAGATION_MAX_SECONDS` and each `Poll` maximum or duration) is at most 300 s.
- One test may chain at most three bounded waits of up to 300 s each (usable, rejected, stays rejected). That is 900 s plus HTTP time, so a legal configuration always fits inside 20m.
- When the hang timeout kills a test, its teardown does not run. The next sweep removes its leftovers (section 8). The summary marks the suite with `hang: true` when a blame `Sequence_*.xml` exists.

### Step and job timeouts (minutes)

| Workflow | Suite step timeouts | Deployed job |
|---|---|---|
| automation-api | Anonymous 10, M2M 10, TokenExchange 20, Introspection 10, UserToken 20, AdminRead 20, AdminWrite 75 | 150 |
| automation-ui | Anonymous 15, Journey 60 | 90 |

### Results

The summary step writes `TestResults/summary.json` and the GitHub step summary: discovered, executed, passed, failed and not-executed counts, the hang flag, and (Api) missing prerequisites. Measured coverage is reported as `unavailable`.

Artifacts:

- `api-deployed` and `ui-deployed`: 14 days, excluding `**/trace.zip` and `**/*.dmp`;
- `api-traces` and `ui-traces`: only when `upload_traces` is set and the repository is private, 3 days.

A failing deployed assertion stays failing. A confirmed product defect is linked to its Bug and is never skipped.

### Operator notice: RISK-OBS-02a

Every Api Anonymous run deliberately causes one HTTP 500 on `/ExternalLogin/Challenge`, using an unknown scheme named `{prefix}-{runId8}` (`AUTOMATION_DATA_PREFIX` plus the run's 8-character ID). Filter production-style alerts on the non-production tier by that prefix.

## 6. Security

### Secrets and pipeline hardening

- Secrets exist only as GitHub Environment secrets. They are mapped into the env of the one suite step that declares them. The preflight receives only presence booleans, never values.
- Committed files hold symbol names only. An EnvironmentFree guard fails if `appsettings.automation.json` contains a secret key or a secret-like value.
- Untrusted values reach scripts only through `env`. Checkout uses `persist-credentials: false`.
- TLS validation is never bypassed. The CI scan rejects certificate-validation overrides in `*.cs`.

### Assertions

- Never use secrets, tokens, page content or response bodies as NUnit constraint values or in assertion messages. Use `SecretAssert`, because TRX files are uploaded without redaction.
- Use exact expected values only. No contains-matching, no broadened locators, and never weaken an expectation to match observed behaviour.
- `RedactingLoggingHandler` masks these before an exchange is recorded:
  - the Authorization header and cookies;
  - `client_secret`, `code`, `code_verifier`, `subject_token`, `actor_token`, `access_token`, `refresh_token`, `id_token` and `password`;
  - on secret-create routes, the top-level `value`, which it also registers.

  Bodies are capped at 8 KB per exchange, and at most 50 exchanges are kept per test.

### UI sessions and traces

- Wrap every secret dialog in `UiDiagnostics.SensitiveScope()` and call `MarkContentCleared()` after the dialog is confirmed hidden. Screenshots and accessibility snapshots are suppressed inside the scope and on Entra hosts.
- Cleanup in the UI project goes through the UI only. Class-level cleanup (`RegisterClassCleanup`) runs in `OneTimeTearDown` in a fresh context signed in as Admin, newest entry first, 30 s each.
- No fixed sleeps and no network-idle waits. Use auto-waiting, `Expect`, URL, locator and response waits only.
- Tracing starts only after `SignInAsync` completes. The one exception is the credential-free Anonymous suite, where it starts in `SetUp`.
- Any later sign-in discards the active trace, so traces never cover Entra pages, credential entry or the token callback.
- A trace is kept only for a failed test that never entered a sensitive scope.
- Residual risk: a trace taken after sign-in contains network entries that carry the Admin access token. For that reason traces are opt-in (`upload_traces`), uploaded only from private repositories and kept for 3 days. Treat every `trace.zip` as a secret.

### Source scans

`SourceGuardTests` (Api) and `HarnessGuardTests` (Ui) skip comment lines. They ban:

- skip, ignore and inconclusive attributes and calls;
- fixed sleeps and network-idle waits;
- TLS bypasses.

Locator-broadening tokens are banned only under the Ui `Adapters/` and `Journeys/` folders. `Shared/EntraLoginAdapter.cs` legitimately uses `Locator.Or`. Framework comments never spell banned API names.

### Supply chain

Actions stay on `@v4` major tags (`actions/checkout`, `actions/setup-dotnet`, `actions/upload-artifact`) until roadmap M6 pins commit SHAs. This is an accepted risk with an owner. Packages are restored in locked mode from nuget.org only.

## 7. Runner prerequisites

- .NET 10 SDK (`actions/setup-dotnet` with `10.0.x` in CI).
- PowerShell 7 (`pwsh`) for `playwright.ps1` and the workflow scripts.
- Chromium, from the build output directory: `pwsh bin/Release/net10.0/playwright.ps1 install --with-deps chromium`. On developer machines `install chromium` is enough when OS dependencies are already present. The browser revision is pinned by Microsoft.Playwright 1.52.0.
- HTTPS egress to nuget.org and to the Playwright download host, or to an https `PLAYWRIGHT_DOWNLOAD_HOST` mirror.
- Network reach to `IDS_BASE_URL`, `ADMIN_BASE_URL` and the Entra login host (UNK-01).
- Entra test accounts exempt from MFA and conditional access. An MFA or consent prompt fails the run with a named diagnostic (UNK-04).

## 8. Test data

### Naming

- Entity names use `{prefix}-{runId8}-{kind}-{n}`.
- Role names use `{prefix}{runId8}{kind}{n}`, with no separators.
- `prefix` is `AUTOMATION_DATA_PREFIX`. `runId8` is derived from the run ID.

UI leftovers use the same format, so the same sweep covers them.

### Cleanup

- Every created entity registers its deletion in a `CleanupRegistry`. The registry runs newest first in teardown, keeps going if diagnostics fail, and fails the test or class with `CLEANUP_LEFTOVER` codes for anything it could not delete.
- When entities are created concurrently, register their IDs on the test thread after `Task.WhenAll`, never inside the parallel tasks.

### Sweep

The sweep runs in Api AdminWrite only, as Admin, and only when `AUTOMATION_ALLOW_SWEEP=true`. It covers:

- clients and API resources in `TEST_SYSTEM_PERMISSION_ENV_ID` whose names match the prefix pattern;
- system permissions whose names match the prefix pattern.

Age comes from the earliest history timestamp and must be over 24 hours. Entities with no history evidence are left alone. The current run is always excluded, and there are at most 50 deletes per run, each with a 30 s timeout. Swept routes are written to `sweep.txt`.

### ADMW-010

Admin creates a system permission and an environment named `Development` on it. Client X in that environment, and any entity created by an unexpected Writer 2xx, are deleted through the Admin persona. Their deletions are registered after the environment's, so the LIFO order deletes them first.

The sweep does not reach that environment. Check it by hand after an ADMW-010 run that was killed.

Anonymous and Reader write probes send bodies that fail validation, so a broken authorization rule cannot persist data.

### Seeded data

The read-only suites rely on the seeded system permission `identity-server` and on entities the suites create themselves. The UI journeys also need the seeded applications and the group named by the `UI_SEED_*`, `UI_READONLY_APPLICATION_ID` and `TEST_ROLE_MAPPING_GROUP_ID` inputs.

### Diagnostics

Diagnostics go to `TestResults/diagnostics/<test>/`:

- `steps.txt`, `url.txt` and `console.txt`;
- `failure.png` and `aria.txt` when capture is allowed;
- `capture-suppressed.txt` when it is not;
- `trace.zip` when traces are captured.

## 9. Roadmap

| Milestone | Scope |
|---|---|
| M1 | Both frameworks, EnvironmentFree suites, coverage map, docs and the two dispatch-only workflows. Delivered unexecuted. |
| M2 | Anonymous deployed suites. Needs UNK-01. |
| M3 | M2M, token exchange, introspection and token types. Needs UNK-02, UNK-03, UNK-06 and UNK-07. |
| M4 | User tokens, plus Admin RBAC and lifecycle. Needs UNK-04 and UNK-05. |
| M5 | UI journeys UI-J03..UI-J10. Needs UNK-04 and UNK-05. |
| M6 | The owner enables the merge-to-main trigger (EnvironmentFree job always, plus the configured deployed suites) and required checks, and pins action commit SHAs. Unverified until wired. |

Until M6, no push, pull_request, schedule or workflow_run trigger is added.

## 10. Open unknowns

| ID | Unknown | Owner |
|---|---|---|
| UNK-01 | `IDS_BASE_URL` and `ADMIN_BASE_URL` for each tier, and whether GitHub-hosted runners can reach them (otherwise `AUTOMATION_RUNNER_LABEL`). Validation: the discovery issuer equals `IDS_BASE_URL`, and Admin `/health` returns 200 with a non-HTML body. | Platform or environment owner |
| UNK-02 | `IDS_M2M_CLIENT_ID` and its secret, and `IDS_LIMITED_CLIENT_ID` and its secret, for the 403 cases. | IdentityServer admin |
| UNK-03 | `IDS_TX_CLIENT_ID` and its secret, plus the subject-token client and scope for a positive token exchange. The subject token must carry sub or oid. | IdentityServer and Entra admin |
| UNK-04 | Reader, Writer and Admin Entra test accounts, exempt from MFA and conditional access, and how groups map to role claims. | Security or Entra admin |
| UNK-05 | `TEST_SYSTEM_PERMISSION_ENV_ID` and its display name, the `AUTOMATION_DATA_PREFIX` policy, sweep authorization and the allowed tiers. | QA lead and environment owner |
| UNK-06 | `IDS_INTROSPECTION_API_NAME` and its secret, and `IDS_REFERENCE_CLIENT_ID` and its secret. | IdentityServer admin |
| UNK-07 | The deployed `--env` value (`IDS_ENV_NAME`) for each tier, which decides the expected Swagger exposure. | Environment owner |
| UNK-08 | No non-functional thresholds exist, so no performance assertions are designed. | Product owner decision |

The GitHub Environment `automation-nonprod` is not set up yet. That includes its vars, its secrets and its deployment-branch restriction. Every deployed run fails in the preflight until the inputs above are supplied.
