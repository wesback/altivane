---
title: Foundry trace readiness
description: Protected trace preparation status and the fail-closed evidence required before connection.
ms.topic: reference
---

## Current status

Foundry trace capture is **`disabled`** and the project has no Application
Insights connection. Local infrastructure rejects
`foundry_trace_capture_enabled = true`. Metadata-only monitoring remains
the supported presenter path.

The feature is not ready for connection because:

* connecting Application Insights automatically enables server-side trace
  capture, including prompt and response content
* `AppGenAIContent` must already exist before its Azure Monitor protected-table
  protection level can be set
* existing policy-managed diagnostic export categories remain unverified for
  content
* the protected content owner and exact approved retention/deletion execution
  are not recorded
* no private Foundry-to-Application-Insights ingestion proof exists

## Required protection sequence

1. Select an isolated project whose complete writer inventory is controlled.
2. Establish the isolated private Application Insights and Log Analytics
   resources and verify Entra-only ingestion and `PrivateOnly` query access.
3. Establish `AppGenAIContent` without carrying any application or provider
   traffic.
4. Set table protection to `Protected` through the verified Log Analytics
   Tables API and verify a non-privileged query returns no rows.
5. Grant protected-content read access only to the separately approved content
   owner and security identity.
6. Verify policy-managed diagnostic settings export no prompt or response content, or
   record an applicable policy exemption.
7. Record the exact retention period, deletion trigger, purge/deletion method,
   owner and verification evidence.
8. Only then create the Foundry project connection, run the approved synthetic
   sentinel spike, and verify rollback can disable capture.

Any gap keeps the connection absent and the capability `unavailable`. Stopping
capture does not count as deleting previously retained content.

## Deletion and incident handling

Before a connection is created, the approved content owner must record:

* the UTC retention duration and reason
* the event that starts retention
* the service-supported purge/deletion command
* the evidence that deletion completed
* who owns incident triage and access revocation
* the operator action that disables the project connection and verifies capture
  stopped

Until those fields have recorded approvals, no trace connection or synthetic
sentinel run is permitted.
