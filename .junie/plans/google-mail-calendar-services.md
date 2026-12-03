---
sessionId: session-261203-221440-1og9
---

# Requirements

### Scope
- Add a single-account Google implementation of `IMailService` and `ICalendarService`, alongside Outlook.
- Automatically initiate Google sign-in on first use once user-supplied desktop OAuth credentials are configured; share consent and tokens across Gmail and the primary calendar.
- Show unread inbox message count, upcoming calendar events, open Gmail, and open the selected Google Calendar event.
- Preserve existing interfaces and Outlook behavior; multiple accounts and calendar selection are out of scope.

### Authentication
- Persist tokens securely for the current Windows user; refresh them across restarts without repeatedly requesting consent.
- Missing configuration, rejected consent, expired/revoked credentials, and network failures must not crash or trigger repeated browser prompts. Document how to retry sign-in and reset credentials.

# Technical Design

### Integration
`Vkm.Kernel.Core/ModuleService.cs` discovers parameterless module instances, and `GlobalContext.GetServices<T>()` initializes the same instance once. Follow `Vkm.Library/Service/Mail/OutlookService.cs`: one Google service implements both interfaces with a distinct ID. `MailElement` and `CalendarElement` poll every five seconds, so synchronous interface methods return cached results while a coordinated background operation authenticates and refreshes data; avoid blocking the UI, duplicate sign-ins and overlapping requests. Before initial success or on failure, return `null` for mail and an empty calendar list; use bounded refresh/backoff and retry without prompt storms.

### Authentication and storage
Use Google desktop OAuth authorization-code flow with PKCE and system browser, requesting read-only Gmail and Calendar scopes together. Read a user-provided Google Cloud desktop client JSON from a documented per-user location; do not commit credentials. Store serialized tokens using Windows DPAPI `CurrentUser` in a separate per-user application data file, not `options.store` (which uses `BinaryFormatter` and is not encrypted). Serialize concurrent token access, write atomically, refresh automatically, and handle missing/corrupt/revoked tokens. After a denied or failed interactive flow, suppress automatic repeated prompts for the session; document retry via restart or credential reset. Never log tokens or client secrets.

### Google data
- Gmail: obtain the inbox label's unread message count, not unread thread count; `Activate()` opens Gmail in the default browser.
- Calendar: list primary-calendar events for the requested interval, paginate and expand recurring instances; map timed and all-day events to local `AppointmentInfo` values, including optional fields safely. Use Google interval overlap semantics and document end-exclusive all-day dates.
- Retain a bounded, thread-safe reference-to-event-link mapping for returned appointment objects so `TryShowAppointment` only opens events originating from this service; return `false` for unknown or linkless appointments. Do not rely on `AppointmentInfo` value equality, which can collide across providers.

### File Structure
- Add `Vkm.Library/Service/Google/GoogleService.cs` and focused authentication/token-store helpers in the same directory.
- Update `Vkm.Library/Vkm.Library.csproj` for compatible Google API and DPAPI dependencies.
- Add MSTest coverage under `Vkm.TestProject` and reference the library project as needed.
- Add setup and reset documentation in a project documentation file.

### Architecture Diagram
```mermaid
graph LR
 Mail[MailElement] --> Service[GoogleService]
 Calendar[CalendarElement and Layout] --> Service
 Service --> Auth[Shared OAuth coordinator]
 Auth --> Store[DPAPI token store]
 Auth --> Google[Google OAuth]
 Service --> APIs[Gmail and Calendar APIs]
```

### Risks
The existing appointment model carries no provider ID; reference-based lookup must retain mappings for objects currently displayed, even after background refresh. Google API failures cannot be distinguished from an empty calendar through the existing contract.

# Testing

### Validation
- Add deterministic MSTest coverage with fake OAuth, API, browser and token-store boundaries; avoid live credentials or network in automated tests.
- Verify module discovery and shared initialization; simultaneous calls produce one authorization flow and never block polling.
- Verify protected persistence, restart reuse, refresh, corruption, denial, revoked credentials, missing client configuration and prompt suppression.
- Verify unread inbox counts, failures, event pagination, recurrence, timezone/all-day mapping, empty results, refresh concurrency, and correct event opening including identical appointments from different providers.
- Build the solution and run applicable tests; document a manual Google Cloud OAuth setup and live smoke-test procedure without assuming credentials are available.

# Delivery Steps

### ✓ Step 1: Implement shared Google authentication
The Google integration can acquire and securely reuse one account's authorization without blocking polling.
- Add the parameterless combined service and shared asynchronous OAuth coordinator in `Vkm.Library/Service/Google`.
- Load user-supplied desktop client credentials and protect persisted tokens with per-user DPAPI; coordinate refresh and atomic storage.
- Implement single-flight automatic consent, failure backoff, and session-level prompt suppression.
- Add Google dependencies, setup/reset documentation, and deterministic authentication and discovery tests.

### ✓ Step 2: Implement Gmail unread count and activation
The existing mail element displays the Google inbox unread count and opens Gmail.
- Implement `IMailService` using background cached refresh and the shared Google authorization.
- Open Gmail in the default browser on activation; return `null` when data is unavailable.
- Test unread counts, concurrent polling, browser activation and API failure handling.

### ✓ Step 3: Implement Google Calendar retrieval and event opening
The existing calendar screens display primary-calendar events and open the correct Google event.
- Implement `ICalendarService` with interval-aware cached background queries, pagination, recurrence expansion and local-time mapping.
- Retain thread-safe appointment-instance-to-event links across refreshes and reject unknown appointments.
- Test time boundaries, all-day and recurring events, pagination, failures and provider collisions; build and run applicable tests.