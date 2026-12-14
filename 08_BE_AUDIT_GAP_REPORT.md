# 08 — Backend audit gap report

## Executive summary
The backend is materially beyond the README’s older “no business logic” statement: source contains 9 .NET API services plus YARP, shared security/data/event libraries, feature endpoints, background workers, SignalR, payment integrations, and separate Python AI code. This audit identifies **69 compact FR IDs**, **40 SRS NFR IDs**, 18 C# projects in the solution (including 4 test projects and probe/tool projects), 154 Backend documentation/evidence files, and 268 HTTP operations in the dated API catalog (not a current source recount). Existing tests are substantial, especially service integration tests, but local .NET/Python test runs were blocked and coverage data could not be obtained.

## Verified counts and evidence
- Production shape: 9 .NET APIs + Gateway + shared BuildingBlocks/Contracts; Python AI API plus standalone ai-models project.
- Source inventory: report 03 lists source paths and lexical type declarations; generated bin/obj are excluded.
- Test inventory: report 06 lists xUnit files and Python tests; CI workflow has build/test and TRX upload.
- FR/NFR: all compact FR-01–69 retained; all SRS NFR-01–40 reproduced with appropriate levels.
- API catalog count: 268 operation snapshot dated 2026-11-03. Current source has later additive work (session billing, cup-serving/recovery, etc.); count should not be presented as current exhaustive route count.
- Tests: attempted actual execution; see report 06 for exact failures and environment blocker.

## Highest-priority gaps
1. **Test execution blocked:** .NET test projects exit 1 before test discovery with no reported warning/error. Diagnose SDK/workload setup and rerun CI-equivalent restore/build/test in a supported runner.
2. **Unit-vs-integration balance:** suite mostly feature/API integration. Add direct unit coverage for branch/tenant scope, validators, payment/domain transitions, voucher eligibility, cancellation rules, webhook signature/replay, projections and time boundaries.
3. **Coverage unknown:** coverlet dependency exists but CI does not collect or publish coverage; no branch coverage or thresholds verified.
4. **AI dual implementation:** src/Services/Ai API routes documented as placeholders (501), while ai-models has separate actual model functionality/tests/deploy workflow. Establish which is production path and reconcile contracts, fallback, redaction, tenant scope and runtime ownership.
5. **At-most-once events:** Redis Pub/Sub can lose events while consumers are offline; unit tests cannot prove recovery. Payment/order/loyalty/reporting consistency needs outbox/durable delivery or tested reconciliation/crash recovery.
6. **Dated API/documentation:** BACKEND_API_CATALOG.md and architecture audit dated 2026-11-03; later features make catalog incomplete. README also has stale no-business-logic statement. Regenerate/diff OpenAPI and refresh docs.
7. **Security/NFR proof:** source shows security components but no local security tests could run. TLS, secrets, rate limits, audit append-only DB enforcement, PII masking, deletion retention and per-tenant AI data scope require deployment/config/privacy verification.
8. **Concurrency/payment consistency:** idempotency, provider callbacks, pickup locks, bill locks, refunds, cash and cross-service compensation need duplicate/out-of-order/parallel failure tests with PostgreSQL/Redis/provider fakes.
9. **Incomplete or optional requirements:** FR-34 batching is described optional; FR-36 printing may be simulated; FR-05 subscription notifications and FR-69 multi-channel notifications depend on event consumers/config. Confirm acceptance scope and operational wiring. AI FastAPI stubs do not satisfy AI capabilities without routing to ai-models.
10. **Traceability:** some machine-auth, durable table transfer, cup serving, admission recovery, bill settlement and crash workers have no direct compact FR ID; map to approved SRS UC/NFR or record as design decisions.

## Unresolved issues and limitations
- No user-approved source modifications were made; only audit reports created.
- dotnet test AICOS.sln and direct test projects did not reach test discovery. Existing tests cannot be claimed passing.
- pytest unavailable in local interpreter; Python test suites were not executed.
- No Docker/Postgres/Redis runtime, provider callbacks, CI workflow, load, fault-injection, security scanner, or restore drill was executed.
- SRS FR appendix and all historical root workbook variants were not fully reconciled against compact FR; original FR IDs retained from compact source.
- Candidate inventory prioritizes identified high-risk functions; it is not an exhaustive Roslyn-generated catalogue of every private method. Generic handlers and side-effect workers require deeper method-by-method test design.
- No 100% completeness or coverage claim is made.
