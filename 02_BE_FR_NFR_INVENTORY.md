# 02 — Backend FR/NFR inventory

## Source and version reconciliation
The compact Functional Requirement file is copied below with IDs preserved. The SRS (Report 3, December 2026) has its own FR appendix and latest UC-01–65; compact FR uses UC-01–51. The implementation audit therefore maps IDs and capabilities without assuming the UC numbers are aligned. See report 07 for status/evidence and uncertainty.

## Functional requirements (source text)
## A1. Super Admin (Platform Owner) Functional Requirements

| FR ID | Functional Requirement | Related Use Case |
| ----- | ----- | ----- |
| FR-01 | Create, configure, activate, and suspend tenants (beverage brands), including tenant identifier / subdomain routing | UC-03 |
| FR-02 | Onboard a new tenant by creating its first Brand Admin account | UC-03 |
| FR-03 | Configure subscription plans (tier, fee, billing period) | UC-04 |
| FR-04 | Assign subscription plans to tenants and track subscription status, payment status, and renewal date | UC-05 |
| FR-05 | Notify brands of upcoming renewals or overdue subscription payments | UC-05 |
| FR-06 | Configure platform-supported payment providers (mock / sandbox provider for the MVP) | UC-06 |
| FR-07 | Monitor basic platform and service health status | UC-07 |
| FR-08 | Summarize SaaS subscription revenue, reported separately from brand sales revenue | UC-08 |

---

## A2. Brand Owner / Brand Admin Functional Requirements

| FR ID | Functional Requirement | Related Use Case |
| ----- | ----- | ----- |
| FR-09 | Create, update, activate, and deactivate branches of the brand | UC-09 |
| FR-10 | Create, update, activate, lock, and deactivate management and staff accounts, and assign roles and branches | UC-10 |
| FR-11 | Manage menu categories and products | UC-11 |
| FR-12 | Configure sizes, sugar levels, ice levels, toppings, topping dependencies, and prices, including branch-specific / dynamic prices | UC-11 |
| FR-13 | Select applicable branches and publish the menu, synchronized with QR ordering, counter POS, and takeaway channels | UC-12 |
| FR-14 | Configure loyalty point rules | UC-13 |
| FR-15 | Issue vouchers and configure voucher conditions | UC-14 |
| FR-16 | Configure the brand's cancellation and refund policy | UC-15 |
| FR-17 | Configure pay rules: full-time day-based pay, part-time hour-based pay, and replacement-shift rates | UC-16 |
| FR-18 | Configure tenant / branch merchant payment settings where supported | UC-17 |
| FR-19 | View chain-wide reports by sales, order volume, payment method, branch, and peak period; compare branches and export | UC-18 |
| FR-20 | View the brand's subscription tier, billing period, fee, payment status, and renewal date | UC-19 |
| FR-21 | View AI-generated feedback insights (sentiment and recurring topics) across branches, with access to the original customer comments | UC-20 |

---

## A3. Branch Manager Functional Requirements

| FR ID | Functional Requirement | Related Use Case |
| ----- | ----- | ----- |
| FR-22 | Update real-time product availability (Available / Sold Out) for the branch | UC-21 |
| FR-23 | Configure the branch floor plan and tables, and generate unique table QR codes / location tokens | UC-22 |
| FR-24 | Create staff records and set each staff member's employment type and pay basis | UC-23 |
| FR-25 | Schedule staff shifts for the branch | UC-24 |
| FR-26 | Compare scheduled shifts with attendance records, and record and review absence or missing attendance | UC-25 |
| FR-27 | Open and approve replacement shifts, and record the replacement staff member's actual working time | UC-26 |
| FR-28 | Calculate work records using the configured pay rules, prepare the payroll summary, and export work / pay records | UC-27 |
| FR-29 | Review and confirm cash discrepancies, and close the shift with an audit trail | UC-28 |
| FR-30 | Handle order exceptions: cancel orders and request full or partial refunds according to the brand policy, tracking refund status (RefundPending, Refunded, RefundFailed) | UC-29 |
| FR-31 | View branch reports on order volume, revenue, payment methods, peak periods, and staff attendance; export reports | UC-30 |
| FR-32 | View AI-generated feedback insights for the branch | UC-20 |

---

## A4. Barista / Kitchen Staff Functional Requirements

| FR ID | Functional Requirement | Related Use Case |
| ----- | ----- | ----- |
| FR-33 | Receive valid orders in real time (SignalR), sorted by priority and FIFO, showing items, customizations, order number, and table / pickup details | UC-31 |
| FR-34 | Group identical drinks into one preparation batch (optional enhancement) | UC-31 |
| FR-35 | Update preparation status from Pending to Brewing / Preparing to Ready for Pickup, with real-time updates to web and mobile interfaces | UC-32 |
| FR-36 | Generate a cup label with item name, customizations, and order / table identifier (printing may be simulated for the MVP) | UC-33 |
| FR-37 | View the assigned schedule and check in / check out using the standard attendance workflow (no facial recognition) | UC-40 |

---

## A5. Cashier / Server Functional Requirements

| FR ID | Functional Requirement | Related Use Case |
| ----- | ----- | ----- |
| FR-38 | Create walk-in / counter orders through the POS using the same menu, customization, and payment rules | UC-34 |
| FR-39 | Record cash payment transactions | UC-35 |
| FR-40 | Verify QR / digital payment receipts | UC-36 |
| FR-41 | Present the bill, confirm payment, and close the table session | UC-37 |
| FR-42 | Receive notifications when dine-in orders are ready and confirm delivery to the table | UC-38 |
| FR-43 | Record cash received during the shift and reconcile it against recorded cash orders | UC-39 |
| FR-44 | View the schedule, check in / check out, and register for open replacement shifts | UC-40 |

---

## A6. Customer / Member Functional Requirements

| FR ID | Functional Requirement | Related Use Case |
| ----- | ----- | ----- |
| FR-45 | Log in, recover the password, and manage the member profile and declared drink preferences | UC-01, UC-02 |
| FR-46 | Place dine-in orders through the table QR code (all Guest capabilities) | UC-41, UC-42, UC-43 |
| FR-47 | Select a branch manually, or find a nearby branch when location permission is granted | UC-46 |
| FR-48 | Choose an available pickup time slot, validated against slot capacity and the order cut-off time | UC-46 |
| FR-49 | Prepay the takeaway order; the booking is confirmed only after the payment result is verified, then scheduled into the preparation queue before pickup | UC-46 |
| FR-50 | Receive order status and pickup-readiness notifications, and review current order status and order history | UC-48 |
| FR-51 | Chat with the Smart Barista Chatbot, which answers menu questions using current menu and customization data | UC-44 |
| FR-52 | Receive personalized drink recommendations based on declared preferences and purchase history, with a fallback for customers without history | UC-47 |
| FR-53 | View the loyalty points history and vouchers, and apply eligible vouchers during ordering | UC-49 |
| FR-54 | Cancel an order according to the brand's cancellation policy | UC-50 |
| FR-55 | Submit a rating and written feedback after an order | UC-51 |

---

## A7. Guest Functional Requirements

| FR ID | Functional Requirement | Related Use Case |
| ----- | ----- | ----- |
| FR-56 | Scan the table QR code and view the menu in the browser, without an account or app installation | UC-41 |
| FR-57 | Customize drinks, add them to the cart, confirm the dine-in order, and order more items into the same table bill / session | UC-42 |
| FR-58 | Pay the dine-in bill by cash or QR payment | UC-43 |
| FR-59 | Chat with the Smart Barista Chatbot using explicitly stated criteria | UC-44 |
| FR-60 | Sign up for a member account | UC-45 |

---

## A8. Supporting (Cross-flow) Functional Requirements

| FR ID | Functional Requirement | Related Use Case |
| ----- | ----- | ----- |
| FR-61 | Enforce role-based access control (RBAC) and tenant- / branch-level data isolation for all protected functions | All |
| FR-62 | Revalidate the authoritative price, customization options, and product availability before an order is placed; AI-generated text never overrides menu, price, availability, payment, or order records | UC-42, UC-46, UC-47 |
| FR-63 | Classify feedback sentiment, extract recurring topics (drink quality, price, service speed…), and summarize them, while preserving the original customer comments | UC-51, UC-20 |
| FR-64 | Handle AI-provider errors gracefully with a fallback, so ordering is never blocked | UC-44, UC-47, UC-51 |
| FR-65 | Verify payment results through the provider callback or a transaction-status query, and prevent duplicate processing of the same payment | UC-36, UC-43, UC-46 |
| FR-66 | Calculate loyalty points after the order / payment is confirmed, and reverse or adjust points and vouchers on cancellation or refund, recording every change in the history | UC-13, UC-49 |
| FR-67 | Preserve an audit history for account status changes, refunds, points / vouchers, attendance, shift replacements, and payroll adjustments | UC-10, UC-26, UC-27, UC-29, UC-49 |
| FR-68 | Search and filter records by date, branch, order / payment / refund status, and other report dimensions | UC-18, UC-30 |
| FR-69 | Notify relevant status changes (order / preparation / pickup, payment / refund, subscription) through the web and mobile interfaces; push notifications are optional for the MVP | UC-05, UC-38, UC-48 |



## Backend-relevant NFRs (original SRS wording)

| ID | Category | Original SRS requirement | Backend relevance and test level |
|---|---|---|---|
| NFR-01 | Security | All data in transit between clients, backend and external providers is protected with HTTPS/TLS | Gateway/deployment config; integration/security, not unit. |
| NFR-02 | Security | Passwords are stored only as salted hashes from a strong adaptive algorithm; never in plaintext or in logs | PasswordService PBKDF2; unit + security/log review. |
| NFR-03 | Security | Authorization (RBAC) is enforced server-side on every protected endpoint by role, tenant and branch; hiding UI elements is not sufficient | Policies/guards; unit + API authorization. |
| NFR-04 | Security | Tenant isolation is enforced at the data-access layer (every tenant-scoped query filtered by tenant ID); Super Admin cannot access tenant business data | TenantScope/query filters/per-service DBs; unit + cross-tenant integration. |
| NFR-05 | Security | Branch-level isolation: Branch Manager, Barista and Cashier access only the data of their assigned branch | BranchAccess/Directory; unit + branch integration. |
| NFR-06 | Security | No secrets (JWT keys, database, payment and AI credentials) are stored in source control; configuration uses environment variables or a secret manager; .env.example holds placeholders only | Secret scan/config review. |
| NFR-07 | Security | Validate input at API boundaries and protect against injection, XSS, CSRF and misconfigured CORS | Unit validators + security integration. |
| NFR-08 | Security | Payment callbacks are signature-verified and processed idempotently; full card data is never stored | WebhookSignature/WebhookEndpoints; crypto unit + provider integration. |
| NFR-09 | Security | Short-lived access tokens, secure session handling, account lockout after repeated failed logins, expiring reset tokens | JWT/session/OTP; unit + auth integration/security. |
| NFR-10 | Security | Table QR location tokens are unique and unguessable; regenerating a token invalidates the old one | Table domain/QR APIs; unit + API integration. |
| NFR-11 | Security | Rate limiting on login, password reset, chatbot and public QR endpoints | Gateway groups; config/security/load test. |
| NFR-12 | Security | Audit records are append-only and capture actor, time, action and before/after values | Audit log/interceptor/trigger; unit + DB integration. |
| NFR-13 | Compliance | Comply with applicable Vietnamese personal data protection regulations for the features implemented: consent at sign-up, purpose limitation, access and deletion handling | Consent, profile/delete flow; privacy/legal review + integration. |
| NFR-14 | Compliance | Personal information is removed or masked before customer data is sent to an external AI provider | AI proxy/model clients; redaction unit + privacy integration. |
| NFR-15 | Compliance | Data retention and anonymization: deletion requests anonymize personal data; transaction and audit records are retained for the defined period | Erase event handlers/retention config; integration/privacy. |
| NFR-16 | Compliance | AI features use only the data of the current tenant; purchase history is never shared across tenants | Catalog/tenant scoping; unit + security integration. |
| NFR-17 | Availability | All containers define health checks and restart policies | Docker/Compose; container tests. |
| NFR-18 | Availability | Automated database backups with a documented, tested restore procedure | Scripts/docs; operational restore drill. |
| NFR-19 | Availability | AI-provider failure never blocks ordering or feedback submission; timeouts and fallback behavior are defined | AI model/proxy fallback; unit + fault injection. |
| NFR-20 | Availability | Payment provider timeouts and failures are handled (retry, transaction-status query) without leaving orders in an inconsistent state | Payment processors/reconciliation; fault integration. |
| NFR-21 | Reliability | Order, payment, refund and loyalty updates are transactionally consistent (no partial state) | Service transactions/events; unit + integration/crash recovery. |
| NFR-22 | Performance | New and updated orders are pushed in real time (SignalR) to preparation screens and apps | Kitchen hub/event consumers; realtime integration. |
| NFR-23 | Performance | Core APIs (menu, order creation, payment status) respond within the target under demo load | No benchmark proof; performance test. |
| NFR-24 | Performance | Support rush-hour concurrency per branch (peak orders at the same time) | DB locks/constraints; load/concurrency test. |
| NFR-25 | Performance | Menu and availability are cached in Redis and invalidated on publish or availability change, so synchronization stays real time | Cache integration varies per path; integration/performance test. |
| NFR-26 | Scalability | Backend is organized into clearly separated modules/services | Service projects; architecture review. |
| NFR-27 | Scalability | Redis is used for caching and short-lived state (temporary carts, sessions) | Cache/hash adapters; unit + Redis integration. |
| NFR-28 | Scalability | Docker Compose runs the application and supporting services in a reproducible environment | Compose/CI; ops integration. |
| NFR-29 | Scalability | API instances are stateless so they can be scaled horizontally | Scale/deployment test; unit cannot prove. |
| NFR-30 | Usability | Responsive React web interfaces for desktop, tablet and mobile browsers (dashboards, ordering pages, preparation screens) | Frontend; visual/browser tests. |
| NFR-31 | Usability | Guest QR ordering works in a mobile browser without app installation or account | QR API + browser E2E. |
| NFR-32 | Usability | Cross-platform Mobile App (Flutter) with an Android demo build; iOS build subject to environment | Mobile scope; platform test. |
| NFR-33 | Usability | All screens handle loading, empty and error states; forms validate input | Frontend plus ProblemDetails contract; component/API tests. |
| NFR-34 | Usability | Localization and formats: UI language(s), VND amounts without decimals, UTC storage with branch-timezone display | DTO/time formats; serialization unit + UI integration. |
| NFR-35 | Maintainability | GitHub Actions runs build and tests on every pull request | CI workflow; workflow validation. |
| NFR-36 | Maintainability | Automated tests cover business-critical logic: unit, integration, API, role/permission and payment idempotency | xUnit/Python suites; coverage + integration, not a single unit level. |
| NFR-37 | Observability | Structured logging without sensitive data; basic platform and service health status available to the Super Admin | Serilog/correlation/health; security + ops/API tests. |
| NFR-38 | Maintainability | Documentation: installation guide, environment configuration, database migrations, backup/restore | Docs audit. |
| NFR-39 | Interoperability | Payment (mock/sandbox/live) and AI (LLM) providers sit behind interfaces so they can be swapped by configuration | Provider adapters; unit contract + integration. |
| NFR-40 | Maintainability | REST API documented with OpenAPI/Swagger | Swagger/catalog; contract diff test. |

## Domain implementation overview
Identity/tenants/subscriptions (FR-01–10,45,60,61,67); menu/catalog/pricing (FR-11–13,22,62); customer/loyalty/vouchers/AI feedback (FR-14–16,21,32,45,51–55,63–66); workforce (FR-17,24–29,37,44,67); payments/orders/tables/kitchen/reporting (FR-18–20,23,30–43,46–50,56–59,62,65,68–69). “FR present” means source has relevant handler/domain behavior, not complete acceptance proof.
