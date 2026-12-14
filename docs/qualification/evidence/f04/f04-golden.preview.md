# Packet t-81 revision 1

- Destination: claude-code, packet-only
- Category: component-change
- Packet digest: sha256:88abf8e4c3ef8565930721afa3e21abef09ee76f7e8a7a2147d98a5134bd00a6 (5006 bytes)
- Tool grants digest: sha256:a72acf11982b604355f1247419202592a596074765c7db34c72d188ab201c216
- Build recipe: session-fixture-net10-v1
- Budgets: 262144 result bytes, 4 files, 1800 s
- Expires: 2026-12-15T12:00:00Z

## Purpose

Objective: Update the session renewal logic in the session component to enforce tenant ownership and both the idle and absolute deadlines, while maintaining the existing result type and store contract.

Authorized purpose: Implement session renewal logic that enforces tenant ownership and both the idle and absolute deadlines, ensuring that the existing result type and store contract are preserved.

## Constraints

- The session renewal logic must ensure that an authenticated account can renew a session only for its own tenant, using the caller's trusted tenant context as authoritative.
- Renewal must be denied with the existing 'Denied' result if there is a tenant mismatch, and the stored session must remain unchanged.
- Renewal at or after the idle deadline (stored expiry) or the absolute deadline (creation time plus 8 hours) must return 'Expired' and store nothing.
- If the renewal is valid, the new expiry must be the earlier of now plus 30 minutes and creation plus 8 hours, using UTC time from the injected clock.
- Concurrent renewals of one session must use the store's expected-version replace to ensure that exactly one succeeds, with the loser returning 'Conflict'.
- Renewal logging must record event IDs and an opaque correlation ID only, without including session tokens or personal fields.

## Requirements

- Q1 (functional): An authenticated account can renew a session only for its own tenant. The caller's trusted tenant context is authoritative and a submitted tenant ID is untrusted. A tenant mismatch is denied with the existing Denied result and leaves the stored session unchanged.
- Q2 (functional): Renewal at or after the idle deadline (stored expiry) or the absolute deadline (creation time plus 8 hours) returns Expired and stores nothing. Otherwise the new expiry is the earlier of now plus 30 minutes and creation plus 8 hours, using UTC time from the injected clock.
- Q3 (functional): Concurrent renewals of one session use the store's expected-version replace to ensure that exactly one succeeds.
- Q4 (functional): Renewal logging records event IDs and an opaque correlation ID only.

## Interfaces

- ISessionStore v1 from Contracts/ISessionStore.cs
- RenewResult v1 from Contracts/RenewResult.cs
- SessionRecord v1 from Contracts/SessionRecord.cs
- TenantContext v1 from Contracts/TenantContext.cs

## Files sent

- Contracts/ISessionStore.cs, 362 bytes, sha256:c26137a843fea65f7f739aab4c374f27a54927f08112e1fac7f72e0c9766295c
- Contracts/RenewResult.cs, 123 bytes, sha256:b108d03c7e9eb8e93bc461b4ca0112baa0a003ea01d60659a6d9fa35f185cc1b
- Contracts/SessionRecord.cs, 162 bytes, sha256:b8daab8e32c460a7a3e1a513ae1a11374b5da18b62712ecd5a929ecd14039fc2
- Contracts/TenantContext.cs, 80 bytes, sha256:8378e586bd4fbaf7ea27c1d9cd5b6d6e522e8840720b20a39ceb6a93856bc4db
- Sessions/Renewal.cs, 762 bytes, sha256:b423b12a5981490181e4f6741e50eaac5dd6f36f052d8d66bd726b45fb0a1802

## Permitted changes

- modify Sessions/Renewal.cs

## Acceptance criteria

- A1
  - Given: An authenticated account attempts to renew a session for a different tenant.
  - When: The session renewal logic is executed.
  - Then: The renewal is denied with the existing 'Denied' result, and the stored session remains unchanged.
  - Evidence: unit-test
- A2
  - Given: A session renewal is attempted at or after the idle deadline or the absolute deadline.
  - When: The session renewal logic is executed.
  - Then: The renewal returns 'Expired' and stores nothing.
  - Evidence: unit-test
- A3
  - Given: Two concurrent session renewals are attempted for the same session.
  - When: The session renewal logic is executed.
  - Then: Exactly one renewal succeeds, and the other returns 'Conflict'.
  - Evidence: unit-test
- A4
  - Given: A session renewal is attempted.
  - When: The session renewal logic is executed.
  - Then: Renewal logging records event IDs and an opaque correlation ID only, without including session tokens or personal fields.
  - Evidence: unit-test

## Completion

The session renewal logic has been updated to enforce tenant ownership and both the idle and absolute deadlines, while maintaining the existing result type and store contract. All relevant unit tests have passed, confirming that the implementation meets the specified requirements.
