# IdentityServer.Automation.Api: technology choices

This file records what was decided for this project, what was imposed by constraints, and why.

## 1. Fixed constraints, not choices

| Constraint | Value |
| --- | --- |
| Ecosystem | NuGet |
| Package feed | Anonymous nuget.org v3 (`https://api.nuget.org/v3/index.json`), no credentials |
| Runtime | .NET SDK 10, `net10.0` |
| Package policy | Run-level policy: no denied packages or licences. Every package is pinned to an exact version. |
| Lock | `packages.lock.json` is produced by the Foundry resolver for toolchain `nuget-nunit-4-on-vstest-microsoft-net-test-sdk-nunit3testadapter`. It is never edited by hand. |
| Restore | `dotnet restore --locked-mode` (the csproj sets `RestorePackagesWithLockFile`) |

The csproj lists exactly these packages, each at the version the resolver locked:

| Package | Version | Scope |
| --- | --- | --- |
| Duende.IdentityModel | 7.0.0 | runtime |
| Microsoft.Extensions.Configuration.Binder | 10.0.0 | runtime |
| Microsoft.Extensions.Configuration.EnvironmentVariables | 10.0.0 | runtime |
| Microsoft.Extensions.Configuration.Json | 10.0.0 | runtime |
| Microsoft.IdentityModel.JsonWebTokens | 8.6.0 | runtime |
| Microsoft.NET.Test.Sdk | 18.0.0 | dev |
| Microsoft.Playwright | 1.52.0 | runtime |
| NUnit | 4.4.0 | dev |
| NUnit.Analyzers | 4.11.1 | dev (`PrivateAssets=all`) |
| NUnit3TestAdapter | 5.2.0 | dev |

To add or change a package, submit a dependency request to the resolver. The resolver publishes a new lock, and only after that is the csproj updated. Do not edit versions in the csproj directly.

## 2. Architectural choice: blueprint option A

This is a deployed black-box test project: NUnit 4 tests running on VSTest (`Microsoft.NET.Test.Sdk` + `NUnit3TestAdapter`). Tests reach the deployed IdentityServer and Admin hosts only over HTTPS, using configured base URLs. The project references no product assembly.

Rejected options:

- **B, TypeScript Playwright:** it would add a second ecosystem and lock next to the C# Ui project and would duplicate the shared guard and settings code. It also offers no protocol client equivalent to Duende.IdentityModel.
- **C, in-process `WebApplicationFactory`:** it needs a ProjectReference into product `src/`, which is forbidden. It would test an in-process host instead of the deployed configuration, with its real Entra, data store and propagation.

## 3. Library roles

- **Duende.IdentityModel:** OIDC discovery, token requests (client credentials, authorization code with PKCE), token exchange and introspection. The `ProtocolResponse` error fields drive the OAuth error assertions.
- **Microsoft.IdentityModel.JsonWebTokens:** reads JWT structure (issuer, audiences, claims, `act`, `alg`, `kid`) and validates signatures against the published JWKS.
- **Microsoft.Playwright:** used only for the interactive Entra sign-in in the browser suites TokenExchange, UserToken, AdminRead and AdminWrite. The workflow installs Chromium only when one of the selected suites needs a browser. Anonymous, M2M and Introspection never start a browser.
- **Microsoft.Extensions.Configuration.\*:** binds the non-secret `appsettings.automation.json` defaults (timeouts, diagnostics caps, forbidden tiers). Inputs from the environment are read only through `EnvironmentSnapshot`. Each suite can read only the symbols it declares in `suites.json`.
- **NUnit.Analyzers:** catches misuse of the NUnit API at compile time. `NUnit2007` stays at warning severity.

## 4. Guards

- **`Directory.Packages.props` (local, CPM off):** the repository root enables central package management and pins product packages, including the commercial Telerik package and an older Configuration.Binder. MSBuild uses only the nearest file, so this local one turns off CPM and transitive pinning, and the csproj `Version` attributes take effect.
- **`Directory.Build.props`, a file that stops the upward search:** it contains only a comment. Because MSBuild finds it first, product build settings never apply to this project.
- **`.editorconfig` (`root = true`):** separates analyzer severities from product settings. No diagnostic is raised to error, so the verifier's global-namespace probe test compiles and fails at run time as intended.
- **`nuget.config`:** `<clear />` removes inherited sources and fallback folders. Package source mapping sends every package to nuget.org, and no credentials are stored.
- **No `.sln`:** every command runs in this directory against its one csproj. No aggregator builds sibling projects.
- **Csproj word restriction:** the csproj must not contain the word `Import`, case-sensitive and including comments, because the lock verifier refuses it. It also has no ProjectReference, no `src/` reference and no Exec target.

## 5. Selection conventions

- **Default filter:** the csproj sets `VSTestTestCaseFilter` to `TestCategory!=Deployed` only when no filter is given. A plain `dotnet test` therefore runs only the environment-free support tests and uncategorised tests.

  ```
  dotnet restore --locked-mode
  dotnet build --no-restore -c Release
  dotnet test --no-build -c Release
  ```

- **Deployed filter:** an explicit `--filter` replaces the default. Run one suite per invocation:

  ```
  dotnet test --no-build -c Release --filter "TestCategory=Deployed&TestCategory=<Suite>"
  ```

  `<Suite>` is one of `Anonymous`, `M2M`, `TokenExchange`, `Introspection`, `UserToken`, `AdminRead` or `AdminWrite`, spelled exactly as the name appears in `suites.json`. AdminWrite classes also carry the `Mutating` category and require `AUTOMATION_ALLOW_MUTATION=true`.

- **Namespaces:**
  - `IdentityServer.Automation.Api.Deployed.<Suite>`: deployed tests, categorised `Deployed` plus `<Suite>`.
  - `IdentityServer.Automation.Api.Support`: environment-free tests, categorised `EnvironmentFree` and never `Deployed`.
  - `IdentityServer.Automation.Api.Infrastructure`: protocol and admin clients, assertions and contracts.
  - `IdentityServer.Automation.Shared`: code shared with the Ui project.
- **SetUpFixture rules:**
  - Each `Deployed.<Suite>` namespace has exactly one SetUpFixture, and its `SuiteName` equals `<Suite>`. It rejects missing or invalid prerequisites before any test in that suite runs. A missing input is a failure, never a skip or a pass.
  - No SetUpFixture is allowed in the root `IdentityServer.Automation.Api` namespace or the global namespace. One there would apply a suite guard to the environment-free tests and to the verifier probe.
  - API-SUP-006 enforces the category and SetUpFixture placement rules by reflection.

## 6. Shared/ parity with the Ui project

`Shared/*.cs` (`AutomationSettings`, `EntraLoginAdapter`, `PrerequisiteGuard`, `Redaction`, `TestData`) must be byte-identical to `../IdentityServer.Automation.Ui/Shared`. Each project compiles its own copy, and neither uses a linked Compile item that reaches outside its directory. The environment-free CI job runs `git diff --no-index --exit-code Shared ../IdentityServer.Automation.Ui/Shared`. Because the Ui package set has neither Duende.IdentityModel nor JsonWebTokens, Shared code must not use them. Code that needs them belongs in `Infrastructure/`.

## 7. What this file does not claim

- No suite here has been executed. Bootstrap did not run restore, build, environment-free or deployed tests, and no result is reported.
- Measured coverage is unavailable. Scenarios are implemented but not executed until CI trx evidence exists.
- Deployed endpoints, accounts and secrets are supplied after delivery as GitHub environment variables and secrets. Workflows run on `workflow_dispatch` only until then.
- `packages.lock.json` comes from the resolver. This file does not vouch for its contents.
