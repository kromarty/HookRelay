---
trigger: glob
description: Test conventions for HookRelay test projects
globs: "tests/**/*.cs"
---

# Test conventions for HookRelay

- xUnit + Shouldly. Prefer hand-written fakes to mocking frameworks. Use `FakeTimeProvider` for time.
- Test names: `Method_Scenario_ExpectedResult`. One behavior per test; arrange / act / assert separated by blank lines.
- Integration tests use real PostgreSQL via Testcontainers and `WebApplicationFactory`. Share one container per test collection (`ICollectionFixture`) and reset data between tests. Docker must be running.
- Never skip, disable, delete or weaken a test to make the build pass. If a test is wrong, say why and ask the owner.
- Never use `Thread.Sleep` or fixed delays to wait for background work. Poll with a timeout (a small `Eventually(...)` helper) or use fakes and explicit triggers.
- Concurrency tests (two workers, idempotency race) must be deterministic enough to run in CI: bounded data sizes, explicit timeouts, assertions on invariants (counts, uniqueness), not on timing.
- Each new tenant-scoped resource needs a tenant-isolation test (a second tenant cannot read or change it and receives `404`).
