# QA .NET Workflows

C# automation for Support Desk: prepare tickets through API, act in the browser,
verify saved state through API and PostgreSQL. The suite has 104 scenarios:
62 API, 3 UI and 39 mixed workflows. Chromium is the default browser; tests run sequentially without retries.

## Stack and structure

.NET 10, NUnit, Microsoft Playwright for .NET, HttpClient, PostgreSQL 17,
Npgsql, Allure, Docker Compose, GitHub Actions and GitLab CI.

| Path                                                               | Contents                                                        |
| ------------------------------------------------------------------ | --------------------------------------------------------------- |
| `app/SupportDesk/`                                                 | ASP.NET Core API, SQL persistence and a small browser interface |
| `tests/SupportDesk.Tests/Api/`, `Ui/`, `Workflows/`                | API contracts, browser behaviour and cross-layer scenarios      |
| `tests/SupportDesk.Tests/Pages/`, `Clients/`, `Models/`            | Page Objects, HttpClient wrapper and independent test models    |
| `tests/SupportDesk.Tests/Fixtures/`, `TestData/`, `Configuration/` | Lifecycle, unique data, JSON cases and settings                 |
| `tests/SupportDesk.Tests/Database/`, `Reporting/`                  | SQL assertions and diagnostic attachments                       |
| `database/`, `docker/`, `scripts/`                                 | Schema, test image and execution commands                       |

Titles contain 1–120 characters; priorities are `Low`, `Normal`, `High`.
API boundary checks accept trimmed titles of 1 and 120 characters with empty or
2000-character descriptions and verify the created and persisted values.
Status changes follow `Open → InProgress → Resolved`; invalid transitions return `409`.
At every workflow stage, status filters return the ticket only for its current status;
API and PostgreSQL checks confirm that its fields and discussion survive the transitions.
All seven disallowed transitions, including repeated states and reopening resolved tickets,
are checked for preservation of ticket fields and the existing discussion.
Concurrent duplicate requests for either allowed status change produce one success
and one conflict; API and PostgreSQL checks confirm the final status and comment count.
Invalid input returns `400` with field errors and must not insert a row.
Explicit `null` values for title, description and priority return their field errors;
search and direct PostgreSQL queries confirm that no ticket was inserted.
Creation checks reject a 121-character title and a 2001-character description,
confirming the rejected ticket is absent from both search results and PostgreSQL.
Invalid ticket updates return field errors and preserve all previously saved ticket fields.
Updates with null fields, oversized text or an unknown priority also preserve the active
workflow and the existing comment's identity, text and timestamp; PostgreSQL confirms its status and count.
Valid updates trim the title and description while preserving the ticket's identity,
creation time, workflow status and existing discussion.
Boundary updates of resolved tickets accept titles of 1/120 and descriptions of 0/2000 characters
without reopening the ticket or changing its existing comment.
Deleting a ticket removes its comments from PostgreSQL while preserving other tickets' discussions.
Concurrent deletes return one `204` and one `404`, remove the target discussion and preserve another ticket's data.
Changing a deleted ticket's status returns `404` without recreating it or changing another ticket's discussion.
Ticket search checks titles and descriptions. Search, priority and status filters are
checked again after editing: old search matches and priorities disappear while the
new selection retains the ticket's identity, workflow and discussion. Filters are
case-insensitive and ignore surrounding spaces. The API can order matching tickets by
priority, placing urgent work first, by their natural workflow stage, or by creation time.
The browser interface exposes Title, Priority, Status, Most comments, Newest and Oldest
ordering options. Unsupported sort
or filter values return `400` with field errors. Clear filters restores the complete
ticket list. When filter requests overlap, a slower earlier response cannot overwrite the latest results.
Errors from superseded filter requests are ignored; errors from the latest request remain visible.
Unreadable server responses show a clear error message instead of a JSON parsing exception;
failed requests preserve the previously displayed ticket list.
Ticket responses include their creation time and current number of comments;
the detail view shows the creation time in the browser's local format.
Ticket lists and details show comment counts; the detail count updates after every added comment.
The list can place tickets with the most active discussions first.
Comment responses include their database creation time, which is shown beside each comment.
Comments contain 1–2000 characters after trimming surrounding whitespace; invalid comments
return a field error without changing the saved discussion or its count.
Switching tickets clears the comment draft; changing the current ticket's status preserves it.
A delayed response for a previous ticket cannot replace the latest card or clear its comment draft.
A successful comment submission clears any previous comment validation error.
Tests own their data and remove it in teardown, including after failures.

## Run in Docker

Requires Docker with Compose. Copy `.env.example` to `.env` and replace the password.

```powershell
pwsh scripts/check.ps1
```

Linux/macOS: `sh scripts/check.sh`. The command builds the images, checks formatting,
runs all tests, saves `artifacts/`, then removes this project's containers and disposable database.
It replaces previous artifacts. No external application or account is needed by the tests.

## Run tests locally

Requires SDK **10.0.401** (or a newer patch in the same feature band) and PowerShell 7.

```powershell
docker compose up -d --build --wait app
dotnet restore --locked-mode
dotnet build
pwsh tests/SupportDesk.Tests/bin/Debug/net10.0/playwright.ps1 install chromium
$env:QA_DatabaseConnection = 'Host=localhost;Port=5438;Database=supportdesk;Username=supportdesk;Password=<local-password>'
dotnet test --settings tests/SupportDesk.Tests/test.runsettings
```

Append `--filter TestCategory=Api`, `--filter TestCategory=Ui`,
`--filter TestCategory=Workflow` or `--filter TestCategory=Smoke` for a subset.
For a visible browser append `-- Playwright.LaunchOptions.Headless=false`.
The application is available at `http://localhost:5088`.

## Configuration

`testsettings.json` supplies the local URL; `QA_` environment variables take precedence.

| Variable                                   | Default / purpose                                            |
| ------------------------------------------ | ------------------------------------------------------------ |
| `QA_BaseUrl`                               | `http://localhost:5088`                                      |
| `QA_ApiBaseUrl`                            | Same as `QA_BaseUrl`                                         |
| `QA_DatabaseConnection`                    | Required by SQL assertions; provided automatically in Docker |
| `QA_ActionTimeoutMs`, `QA_ExpectTimeoutMs` | `10000`, `5000`                                              |
| `QA_ArtifactsDirectory`                    | Repository `artifacts/`; screenshot and trace destination    |
| `POSTGRES_PASSWORD`                        | Local `.env` or environment; CI generates an ephemeral value |

Browser options are in `test.runsettings`. Allure's destination is in `allureConfig.json`;
`ALLURE_CONFIG` can select another configuration. Keep credentials out of tracked settings.

## Reporting and checks

Docker produces Allure HTML/results, TRX and service logs under `artifacts/`.
Failed UI tests attach a screenshot and trace; API attachments include method, path,
status and synthetic payloads without headers. Use synthetic data, since bodies and traces contain application content.
NUnit assertions appear as Failed in Allure; Playwright exceptions appear as Broken. Both fail the run.

For local report generation and web/config formatting, install Node.js 22+:

```powershell
npm.cmd ci
npm.cmd run report
npm.cmd run report:open
dotnet format --verify-no-changes
npm.cmd run format:check
```

Direct `dotnet test` runs append Allure results; clear `artifacts/allure-results` between independent runs.
The Docker check starts with fresh results. Reports, browser downloads, build output and `.env` are ignored.

## CI and publication

GitHub Actions runs on pushes to `main`, pull requests and manual dispatch.
GitLab CI runs on the default branch and merge requests; its runner must support privileged Docker-in-Docker.
Both run `scripts/check.sh`, fail on check/test errors and retain diagnostics for 14 days, including failed runs.

`origin` points to GitHub and `gitlab` to GitLab. From a clean `main`,
`pwsh scripts/push.ps1` pushes the same commit to both and verifies their SHA values.
A partial push fails explicitly and can be retried without rewriting history.
