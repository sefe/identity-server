# IdentityServer.Automation.Ui: technology choices

This document records what was fixed for this project and what was chosen, and why. Nothing in this project has been executed yet. Build, test and browser results are unverified until a deterministic run produces evidence.

## 1. Fixed constraints (not choices)

| Constraint | Value |
| --- | --- |
| Ecosystem | NuGet (`nuget-packages-lock` recipe) |
| Package source | `https://api.nuget.org/v3/index.json`, anonymous, the only source in `nuget.config` |
| Runtime | .NET SDK 10, `net10.0` |
| Package policy | No denied packages or licenses, prereleases allowed but none used, no direct-package cap configured |
| Versions | Pinned by the resolver in toolchain `nuget-nunit-4-on-vstest-with-microsoft-playwright-net` (revision 1) and restored with `packages.lock.json` (`RestorePackagesWithLockFile=true`) |

The project references exactly these packages, each with an explicit `Version` attribute, because central package management is switched off in `Directory.Packages.props`:

| Package | Version | Scope |
| --- | --- | --- |
| Microsoft.Extensions.Configuration.Binder | 10.0.0 | runtime |
| Microsoft.Extensions.Configuration.EnvironmentVariables | 10.0.0 | runtime |
| Microsoft.Extensions.Configuration.Json | 10.0.0 | runtime |
| Microsoft.NET.Test.Sdk | 18.0.0 | dev |
| Microsoft.Playwright | 1.52.0 | runtime |
| NUnit | 4.4.0 | dev |
| NUnit.Analyzers | 4.11.1 | dev |
| NUnit3TestAdapter | 5.2.0 | dev |

To change a package or version, submit a dependency request that the resolver validates. Do not edit the csproj or the lock file by hand.

## 2. The choice: NUnit 4 driving Microsoft.Playwright .NET directly

- Tests are NUnit 4 fixtures on VSTest. They call the `Microsoft.Playwright` API directly.
- `Microsoft.Playwright.NUnit` is not in the lock. `Infrastructure/BrowserSessionFixture.cs` therefore provides the lifecycle: it creates Playwright, launches the browser, gives each test its own isolated browser context and page, and always disposes of them.
- Option B, TypeScript Playwright Test, was rejected. Using it would add a second language and toolchain to the repository and duplicate the login and redaction code. Keeping C# lets the `Shared/` sign-in (`EntraLoginAdapter`), settings, guard, redaction and test-data code match the Api project.
- Tests are runner-native NUnit tests with business-readable names. There is no BDD layer, because the run found no maintained business examples or test-management integration that would justify feature files and bindings.

## 3. Browser policy

- Tests use headless Chromium only.
- To install it, run this from the project directory after a Release build: `pwsh bin/Release/net10.0/playwright.ps1 install --with-deps chromium`.
- Browsers are not cached. Workflows do not use `actions/cache`, so every run installs a known browser for the locked driver version.
- `PLAYWRIGHT_DOWNLOAD_HOST` is set only from a repository variable, and only when its value is an `https://` URL. Otherwise the default Playwright host is used.

## 4. Locator policy

- Tests locate elements by role, label and text (`GetByRole`, `GetByLabel`, `GetByText`).
- Tests contain no CSS or XPath selectors.
- Telerik component markup (grids, pickers, wizards) is isolated in `Adapters/`, mainly `GridComponent`. When the markup changes, only the adapter changes, and journey assertions stay the same.
- No test IDs are added to product code. A missing control is a finding, not something to work around with a broader locator.

## 5. Traces and diagnostics

- Playwright traces are recorded only when `AUTOMATION_CAPTURE_TRACES=true`.
- Trace files are uploaded as a separate artifact, kept for 3 days, and only from private repositories, because traces can contain page content.
- Screenshots and messages go through `Infrastructure/UiDiagnostics.cs` and `Shared/Redaction.cs`, are size-limited, and are written to unique paths. Diagnostics support an assertion; they do not replace it.

## 6. Guards and selection (same conventions as the Api project)

- A plain `dotnet test` applies `TestCategory!=Deployed` by default. That runs only the environment-free `Support/` checks, such as the coverage map and harness guards.
- To run deployed suites, use the filter `TestCategory=Deployed&TestCategory=<Anonymous|Journey>`, for example `TestCategory=Deployed&TestCategory=Journey`.
- Each deployed suite's `SetUpFixture` calls `Shared/PrerequisiteGuard` before any test runs. Missing base URLs, accounts or secrets fail the suite. They never cause tests to pass, be skipped or be ignored.
- The UI workflow is triggered only by `workflow_dispatch` until environments and credentials are supplied.

## 7. Shared/ parity and cleanup

- The files in `Shared/` (`AutomationSettings`, `EntraLoginAdapter`, `PrerequisiteGuard`, `Redaction`, `TestData`) are kept identical in behaviour to the Api project's copies. Change both copies together; there is no project reference between them.
- Data created by a UI journey is uniquely named through `TestData`. It is removed through the UI in a `finally`/teardown path that runs even if diagnostics fail. UI cleanup does not call the Admin API.

## Status

The framework is designed and implemented but has not been executed. Coverage is reported as implemented and unexecuted in `coverage/ui-coverage-map.json` and `docs/automation/coverage-status.md`.
