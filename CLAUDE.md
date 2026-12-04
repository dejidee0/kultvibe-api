# CLAUDE.md — KultVibe API (backend)

.NET 8 Clean Architecture: `KultVibe.Domain`, `KultVibe.Shared`, `KultVibe.Application`,
`KultVibe.Infrastructure`, `KultVibe.API` (under `src/`). EF Core 8 on SQL Server.
Hosted on SmarterASP (IIS in-process) at https://api.kultvibe.com, deployed with Web Deploy.
The owner, Codemonk, is the only builder and decision maker. Work in small, reviewable steps.

## Hard rules

1. Never print, log or commit a secret. Never put a credential in a file git tracks.
2. Never submit a real signup, login or payment to production while testing. Use a local API with a
   local database, or the test project.
3. Branch from `dev` (for example `feat/foundation`). Merge back with merge commits only: no squash,
   no rebase onto `main`. Do not merge to `main`.
4. Do not change DNS or hosting configuration.
5. Do not rename, remove or move any existing route. Keep the waitlist flow working exactly as it does today.
6. Migrations must be additive and backward compatible with the code currently live. Never run
   `dotnet ef database update` against a non-local database. Startup runs `Database.Migrate()`, so
   confirm which database the connection string points at before running the app.
7. If instructions conflict with the code you find, stop and ask; do not guess.

## Commands

| Task | Command |
| --- | --- |
| Run locally | `dotnet run --project src/KultVibe.API` (http://localhost:5080, Swagger at `/swagger`) |
| Build | `dotnet build` |
| Tests | `dotnet test` (xUnit + `WebApplicationFactory` in `tests/KultVibe.Api.Tests`; local or containerised SQL Server only) |
| New migration | `dotnet ef migrations add <Name> --project src/KultVibe.Infrastructure --startup-project src/KultVibe.API` |
| Vulnerable packages | `dotnet list package --vulnerable` |

## Conventions

- Every response uses the envelope `{ success, data, message, errors }` (`ApiResponse<T>` in Shared).
  Lists are paginated and return the paged result shape.
- Validation messages are stable: the frontend maps them to form fields by keyword. Check
  `Kultvibe-web` before rewording one.
- API changes are additive. Swagger is the contract; the frontend generates its types from it.
- The legacy `Vertical` enum and `PrimaryVertical` column stay forever.
- Keep the `/.well-known` branch before HTTPS redirection in `Program.cs` (Let's Encrypt validation).

## Module layout (TDD section 3, from Phase 2)

Inside each project, code is grouped by module folder rather than technical type, for example
`Domain/Compete`, `Application/Compete`, `Infrastructure/Compete`. Modules: Waitlist, Identity,
Profiles, Compete, Wallet, Stream, Brands, Notifications, Admin, AI.

- A module calls another only through an interface defined in Application, never through its tables.
- **Only the Wallet module writes ledger entries.** Compete and Stream ask Wallet to move money.
- State changes that reach users raise domain events; Notifications and SignalR subscribe to them.
- Each module registers through one `AddXModule()` extension so `Program.cs` stays a short list.

## Secrets

- Local: `dotnet user-secrets` on the `KultVibe.API` project. `appsettings.Development.example.json`
  shows the keys with placeholder values only.
- Production: ignored `appsettings.Production.json` on the host, or the host's environment.
- Deploy credentials come from the owner's environment, never from the repository.
