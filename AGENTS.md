# AGENTS.md

Instructions for AI coding agents working on **HookRelay**: a webhook delivery service (.NET 10, ASP.NET Core, PostgreSQL). Keep this file short. Details live in `docs/`.

## Language

- Talk to the owner in **Russian**.
- Code, identifiers, code comments, commit messages, `README.md` and API error messages are in **English**.
- Files in `docs/` are in Russian. Keep them in Russian.

## Read first, in this order

1. `docs/PROGRESS.md`: current state and next steps.
2. `docs/STAGES.md`: the stage you work on, its tasks and acceptance criteria.
3. `docs/TZ.md`: requirements (source of truth).
4. `docs/ARCHITECTURE.md`, `docs/API.md`, `docs/adr/`: design and decisions.

If sources disagree, the order of authority is: `TZ.md` > `ARCHITECTURE.md` / `API.md` > ADRs > this file. If the owner's chat instruction contradicts the docs, follow the owner, update the affected docs in the same change, and add an ADR if the decision is architectural. Never deviate silently.

## How to work

1. Work on **one stage at a time** and only on that stage's tasks. Do not start the next stage. Do not add features that are not in `TZ.md`.
2. Before coding, post a short plan: files to create or change, risks, open questions. If the owner's prompt says to wait for approval, wait.
3. Work in small steps. After each step run `dotnet build` and the relevant tests. Fix problems before moving on.
4. A task is done only when: the build has **0 warnings**, all tests pass, new behavior has tests, and the acceptance criteria in `STAGES.md` are met. Report real command results. Never say "tests pass" without running them.
5. Ask the owner when blocked by a real ambiguity, or when the docs must change. Do not guess on security, the data model, or public API contracts.
6. At the end of every session update `docs/PROGRESS.md` (see "Handoff") and leave the tree in a building state.

## Commands (run from the repository root)

```
dotnet restore
dotnet build -c Release
dotnet test -c Release                      # integration tests need Docker running
docker compose up -d                        # PostgreSQL + Grafana LGTM
dotnet run --project src/HookRelay.Api
dotnet run --project src/HookRelay.Worker
dotnet run --project tools/HookRelay.SampleReceiver
dotnet ef migrations add <Name> --project src/HookRelay.Infrastructure --startup-project src/HookRelay.Api
```

## Environment

- The owner works on Windows in Visual Studio; the terminal is PowerShell. Use PowerShell-compatible syntax: no `rm -rf`, no `&&` chaining, no bash-only constructs. Run one command at a time.
- Do not rely on memory for package versions or API signatures of .NET 10, EF Core 10, Npgsql or OpenTelemetry. Add packages with `dotnet add package`, then build; the compiler and the restore result are the source of truth. If something does not compile, read the error and the official documentation instead of guessing again.
- Do not read or search `bin/`, `obj/`, `.git/` or generated files; it only burns context.
- Reusable procedures live in `.agents/skills/` (`stage-start`, `stage-finish`, `stage-review`); language-specific rules in `.agents/rules/`. They never override this file.

## Code rules

- C# 14, nullable enabled, file-scoped namespaces. Classes are `sealed` unless designed for inheritance. Use `record` for immutable DTOs.
- Async all the way with `CancellationToken`. No `.Result`, `.Wait()`, `async void`, `Task.Run` to fake async.
- Time comes from `TimeProvider`, randomness from an injectable source. No `DateTime.UtcNow` or `new Random()` in logic.
- Configuration through Options with `ValidateOnStart`. No magic numbers: defaults are in `docs/TZ.md` section 9.
- Logging: `ILogger` message templates, no string interpolation. Never log API keys, secrets, signatures or payloads at Information level.
- Comments explain *why*, not *what*. No commented-out code.
- No catch-all `catch (Exception)` unless the exception is logged and either handled by a clear policy or rethrown.
- EF Core: no lazy loading, `AsNoTracking()` for reads. Raw SQL only for the claim query, cleanup and the lock-free success write (ADR-0006). SQL is always parameterized.
- Project dependencies follow `docs/ARCHITECTURE.md` section 2 (`Verification` ← `Core` ← `Infrastructure` ← `Api`/`Worker`). No repositories on top of `DbContext`.
- Packages: add with `dotnet add package` (versions are centralized in `Directory.Packages.props`). Prefer stable versions. Check the license and record each new package (name, version, license, reason) in `docs/PROGRESS.md`. Do not use libraries that moved to commercial licenses (MediatR, AutoMapper, FluentAssertions 8+, MassTransit 9+).
- Do not blanket-suppress warnings. If a rule must be relaxed, change its severity in `.editorconfig` with a one-line reason and mention it in `PROGRESS.md`.

## Testing rules

- xUnit + Shouldly. Prefer fakes over mocks. Use `FakeTimeProvider`.
- Database behavior is tested against real PostgreSQL with Testcontainers, not in-memory providers. One container per test collection; reset data between tests.
- Test names: `Method_Scenario_ExpectedResult`.
- **Never disable, skip, delete or weaken a test to make a build pass.** If a test is wrong, explain why and ask the owner.
- Concurrency and failure behavior (two workers, crashed worker, idempotency race) must have automated tests, not just manual checks.

## Security rules

- Never commit secrets. Do not read or print `.env` files or user-secrets.
- Tenant isolation: every query that touches tenant data filters by `tenant_id`; every new resource gets an isolation test.
- Outgoing HTTP goes only through the SSRF-guarded client. Redirects stay disabled.
- Compare secrets and signatures in constant time.

## Do not

- Edit `docs/TZ.md` without explicit owner approval.
- Run destructive commands (`git reset --hard`, `git clean`, `rm -rf` outside `bin`/`obj`, `docker system prune`, `DROP DATABASE`) without explicit approval.
- Push to a remote. The owner pushes. Local commits are allowed when asked, using Conventional Commits (`feat:`, `fix:`, `test:`, `docs:`, `chore:`).
- Refactor unrelated code, rename files, or reformat the whole repository.
- Add top-level projects or folders that are not in `docs/ARCHITECTURE.md` without an ADR.

## Handoff (end of every session)

Update `docs/PROGRESS.md`: stage status; what was done (3-7 bullets); decisions made (link the ADR); packages added (name, version, license, reason); problems and tech debt; open questions for the owner; the exact next step; commands to verify. Keep it short. `PROGRESS.md` is the only memory between sessions.
