# Unity Test Hub Telemetry

Reusable UPM package `com.unitytesthub.telemetry`, version **0.1.0**, schema **1**. Original MIT implementation; no LogKit code or game-specific data. Captures Unity's threaded log callback, structured events, and numeric metrics into background-written UTF-8 JSONL, then uploads immutable batches.

## Requirements And Platforms

- The package declares Unity **2021.3** as its minimum and targets .NET Standard 2.1 APIs; actual execution here is verified only on **Unity 6000.3.22f1 Windows Editor**. No compatibility certification for other versions is implied. No third-party runtime dependencies or dynamic code generation. The DTO overload uses Unity's built-in JSON serialization module (declared UPM dependency) and reflection to validate fields; the core envelope serializer does not use reflection.
- Designed for Mono and IL2CPP on desktop and Android/iOS with background threads, `HttpWebRequest`, and a writable `Application.persistentDataPath`. Device builds, IL2CPP, suspension behavior, and TLS trust stores still require target-device validation. Consoles are not certified.
- WebGL is explicitly unsupported (threads/filesystem transport assumptions). No crash-handler/native log interception is provided.
- HTTP is suitable only for a trusted development LAN. Use HTTPS outside that environment. No authentication protocol is defined by this package. Android cleartext policy, iOS ATS, firewalls, and Unity's player HTTP policy may require platform configuration for LAN HTTP. This SDK never disables certificate validation.

## Install And Configure

In Unity Package Manager choose **Add package from disk** and select this directory's `package.json`, or add a Git URL to the package repository. The included `Tests~` directory is ignored by Unity package import.

1. Create **Assets > Create > Unity Test Hub > Telemetry Settings**.
2. Place the asset at `Assets/Resources/TelemetrySettings.asset` for automatic startup. Set `autoStart=false` to opt out. Alternatively retain an asset reference and call `Telemetry.Start(settings)` on the main thread.
3. Set `projectId`, development collector base URL and release collector base URL. The SDK appends `/api/v1/logs/batches`; do not include that route in these settings. Editor and Development Builds use the development URL; non-development players use the release URL. Empty release URL fails configuration rather than silently transmitting to development.
4. **Build identity prioritizes `Application.buildGUID`**, never an Inspector override when a nonempty/nonzero GUID exists. When unavailable (normally the Editor), it falls back to `buildId`, then `commit`, then `editor`. Leave `buildId` empty unless you deliberately need a fallback. Project/build IDs accept 1-128 ASCII letters, digits, `.`, `_`, `-`. Version defaults to `Application.version`; `versionOverride` and `commit` can be injected by your build pipeline into the settings asset before building. The SDK does not invoke Git or infer a commit. A nonempty `commit` is also emitted as optional metadata without replacing a valid Unity Build GUID.

The Inspector exposes log capture, gzip, memory queue size, batch size (100 records by default), maximum event bytes, disk quota, timeout and the controls below. Initialization validates values before starting workers. A random installation ID is stored locally; no hardware/device identifier is collected. Each client construction creates a fresh session ID.

| Inspector setting | Core option | Default / behavior |
| --- | --- | --- |
| `telemetryEnabled` | `Enabled` | `true`; disabling prevents capture, storage creation and upload, including pending batches |
| `minimumLevel` | `MinimumLevel` | `Info`; filters every record, including info-level events and metrics; `Warning`/`Error` keep only records at or above that severity |
| `flushIntervalMilliseconds` | `FlushIntervalMilliseconds` | `100`; file worker flush cadence; a full batch can persist earlier |
| `uploadIntervalMilliseconds` | `UploadIntervalMilliseconds` | `5000`; uploader checks/sends one due batch per interval independently of file capture |
| `retryPendingOnStartup` | `RetryPendingOnStartup` | `true`; immediately scans existing batches, still honoring persisted retry deadlines; `false` defers the first scan until the upload interval or explicit `Upload()` |
| `uploadOnQuit` | `UploadOnQuit` | `true`; shutdown attempts due batches and newly flushed data within its budget; `false` requests cancellation and only flushes locally |
| `shutdownTimeoutMilliseconds` | `ShutdownTimeoutMilliseconds` | `2000`; maximum shutdown caller wait and budget for starting further file/network work |

Settings/options are startup snapshots, not live controls. Stop fully before restarting with changed settings. The core also exposes retry base/max milliseconds (1000/60000 defaults). `Telemetry.Flush()` requests an early local flush; `Telemetry.Upload()` wakes the uploader without bypassing persisted backoff. Neither is a synchronous durability/delivery receipt.

```csharp
using UnityEngine;
using UnityTestHub.Telemetry;

[System.Serializable]
public sealed class ExampleData { public string mode; public int count; }

public static class ExampleTelemetry
{
    public static void Record()
    {
        Debug.Log("A normal Unity log is captured automatically.");
        Telemetry.Info("example", "Operation started");
        Telemetry.Warning("example", "Optional data missing");
        Telemetry.Error("example", "Operation failed", "optional stack trace");
        Telemetry.Event("example_action", new ExampleData { mode = "sample", count = 2 }, "example");
        Telemetry.Count("attempts", 1);
        Telemetry.Measure("operation_duration", 12.5, "ms");
    }
}
```

The static `Telemetry.Info`, `Warning`, and `Error` methods take `(category, message)` in that order; core `TelemetryClient` methods take `(message, category)`. All capture methods return `false` if not started, disabled, filtered or not accepted. Event/metric names must be nonblank. `Telemetry.Client.Log(...)` accepts `info`, `warning`, `error`; other levels return `false`. `Metric` remains an alias-compatible numeric sample API alongside `Measure`. `Info`, `Warning`, `Error`, `Event` (JSON string), `Count`, and `Measure` are also available on the core `TelemetryClient`. The core accepts `TelemetryOptions` for non-Unity hosts, custom storage and retry timing. `TelemetryOptions.Endpoint` is the **complete POST URL**, unlike Inspector base URLs. Do not put private data, secrets, or credentials in messages or payloads: there is no automatic redaction.

## Serialization Contract

Every line contains these snake_case fields (plus optional `commit` when injected):

| Field | JSON type / meaning |
| --- | --- |
| `schema_version` | integer, always `1` |
| `timestamp_utc` | UTC ISO-8601 round-trip string, captured at enqueue |
| `project_id`, `version`, `build_id` | strings, configuration/application version |
| `commit` | optional string, caller-injected source revision; omitted when empty |
| `client_id`, `session_id` | strings, random installation/session IDs |
| `seq` | positive integer, increasing in worker dequeue order within the session |
| `kind` | `log`, `event`, `metric` |
| `level` | Unity Log -> `info`, Warning -> `warning`, Error/Assert/Exception -> `error`; events/metrics -> `info` |
| `category`, `scene` | strings, caller category and last main-thread active-scene snapshot |
| `event_name` | event/metric name; empty for logs |
| `message`, `stack_trace` | strings; empty when not applicable |
| `data_json` | **string containing JSON**, never an embedded object; empty if absent |

Null optional string arguments become empty strings. Quotes, backslashes, control characters and UTF-16 surrogates are escaped; each record remains one physical line followed by LF. The envelope uses an explicit serializer and is independent of locale. The existing `Event(name, string dataJson, category)` overload accepts pre-serialized JSON without parsing or transforming it: callers must supply valid JSON when nonempty, otherwise the collector can reject the whole batch permanently.

The Unity facade's `Event(name, object dto, category)` overload validates and serializes synchronously on the calling thread before enqueueing the JSON string. Use a plain `[Serializable]` class/struct with Unity-serializable fields, not a Unity object. Validation rejects null roots, primitive/enum/collection roots, nonserializable classes, Unity object references, dictionaries, unsupported collection types, cycles/depth >=32, and nonfinite numeric field values. Public writable fields and private `[SerializeField]` fields are inspected; properties are not serialized. Nested arrays/`List<T>` follow Unity serialization restrictions; validation is not a replacement for Unity's full serialization rules (for example, do not use nested container types). No DTO or Unity object is passed to the worker. There is no dictionary serialization magic; raw JSON remains the escape hatch for externally serialized data. DTO serialization is separate from the threaded Unity log callback and is not claimed to be non-waiting or allocation-free.

Metrics use `event_name` as their name and `data_json` equal to a JSON string such as `{"value":12.5,"unit":"ms"}`. `Measure`/`Metric` use invariant-culture finite doubles; NaN/infinities return `false`. `Count` uses unit `count` and writes the supplied signed 64-bit integer exactly (default increment 1). These are individual samples, not automatic frame polling or in-process aggregates. Sequence gaps can result from oversize records or quota drops; network delivery order across batches/sessions is not guaranteed. Sort by session and `seq` if ordering matters.

## Capture, Durability And Retry

- Unity's `Application.logMessageReceivedThreaded` handler only snapshots references/time, checks enabled/level, reserves a bounded queue slot and enqueues. No disk/network IO, Unity API lookup, serialization, locks owned by a worker, sleeps, or joins run in that callback. A file worker drains the queue independently of a separate serial network worker, so stalled HTTP does not stop persistence. Short disk mutations share a lock; no network operation holds that lock. This is non-waiting capture, not a hard real-time or allocation-free guarantee.
- At most `queueCapacity` records wait in memory plus one worker batch and request buffers. An O(1) input-length check rejects huge string records immediately; the worker enforces the actual encoded `maxEventBytes`. Full queues and oversize records drop newest records and increment `DroppedCount`. A `true` enqueue result is **not a durable receipt**; later size/quota failure or process exit can still lose the record.
- At the flush interval (or earlier for a full batch/explicit flush), the file worker drains up to `batchSize`, writes `staging.tmp/body.jsonl` and binary `headers`, flushes file data, then atomically renames the directory to `<batch-id>.batch`. Only published batches are eligible for upload. A failed staging write retains that batch in memory and retries; startup removes incomplete staging directories. Filesystem/power-loss durability still depends on the platform; directory metadata is not explicitly fsynced.
- One batch is sent at a time. POST content type is `application/x-ndjson`. With gzip enabled, `Content-Encoding: gzip` is sent. Headers are `X-Project-Id`, `X-Build-Id`, `X-Session-Id`, `X-Batch-Id`. Payload, batch ID, original session/build/project and endpoint are preserved on disk, including across application restarts and setting changes. Disable gzip if the collector does not support it.
- **HTTP 200 or 201** acknowledges a batch (existing or newly persisted by Collector); collector JSON response fields are not interpreted. On acknowledgment the directory is renamed to `.ack` and removed. Crash before acknowledgment persistence may resend the identical batch. Collector must atomically deduplicate by batch ID/content for exactly-once ingestion; the SDK itself provides at-least-once retry of published batches, not exactly-once transport.
- Network failures, 408, 425, 429, 5xx and other 2xx retain the batch and retry. Exponential backoff starts at 1 second, caps at 60 seconds, and has 75-100% jitter. Attempt/next UTC time are saved in `retry`; restart honors the saved deadline. The small delete/rename retry-state window can reset the delay after a crash, never the payload/ID. `Retry-After` is not currently interpreted. Other due batches can progress while one is backing off.
- Other 4xx, including 409, and all 3xx are **permanent**: redirects are disabled and batches move to `.rejected` with `rejection.txt`. These never retry automatically. Inspect these files, correct the cause, then with the worker stopped rename the directory back to `.batch` for an intentional retry, or remove it to discard. Do not change payloads under an existing batch ID. Last error and delivered/rejected batch counters are exposed without recursively logging SDK failures.
- The disk quota includes rejected data. When full, new records are dropped; already published batches are never evicted. Clear rejected batches deliberately to reclaim capacity. Network backlog grows on disk until the quota is reached; memory capture remains bounded independently of HTTP (default 10 second request timeout). There is no unbounded background task spawning.

Storage is `<persistentDataPath>/unity-telemetry/<projectId>`. It contains `client-id`, the exclusive `owner.lock`, batch directories, retry state and quarantines. Only one client/process may own a spool. Opening an already-owned/unwritable spool stops the new worker and exposes `LastError`. Watch `Client.IsStopped` and `LastError` for initialization/storage failure. Keep this folder private; both messages and saved destinations are plaintext. Historical batches intentionally use their original destination, so do not reuse or copy a spool between trust environments.

`Telemetry.Stop()` unsubscribes capture and calls `TelemetryClient.Shutdown()`; `Application.quitting` uses that same path. It can wait up to `shutdownTimeoutMilliseconds` (default 2 seconds) while workers flush accepted records and optionally upload due batches. Core `Shutdown(timeoutMilliseconds)` returns `true` only if both workers stopped; `false` means the wait expired. `Dispose()` only requests shutdown and does not join. Both stop accepting records immediately. Shutdown honors saved retry deadlines and does not force retries early.

At the deadline no further work is started, and cancellation of an active HTTP request is requested. **Bounded caller wait is not guaranteed bounded native IO completion**: the underlying runtime/filesystem can finish later. In the .NET stalled-HTTP regression, `Shutdown(150)` returned `false` in about 155 ms while workers finished about 2 seconds later; published data was retained or explicitly acknowledged, never silently removed. The spool remains exclusively owned until both workers exit. Poll the retained client's `IsStopped` before reopening it; do not restart the same spool immediately. Quit, OS termination, domain reload, disk failure and mobile suspension can prevent completion; queued/unpublished records can be lost at the deadline or on exit, and no final delivery is guaranteed. Call `Stop` sufficiently before a controlled shutdown if those records matter.

## Validation

From the package directory, with .NET SDK 10 installed:

```powershell
dotnet run --project "Tests~/Core/Telemetry.Validation.csproj"
```

This executes the production core against a real loopback HTTP collector: concurrent logging, schema/escaping, gzip and plain bodies, facade methods, minimum level/enabled/options snapshots, flush/upload intervals, explicit flush/upload, upload-on-quit, commit injection, exact integer counts, durable restart/idempotency, HTTP 201 acknowledgment/400 quarantine/429 and 503 retries, cleanup, bounded overload, quota and bad inputs. A delayed HTTP response verifies independent file persistence and bounded shutdown waiting with a truthful incomplete result. It does not depend on a running collector service.

The small Unity fixture imports this package by a relative local dependency and compiles the actual Unity adapter. With Unity CLI beta.11, inspect `unity --help` and `unity run --help` first, then:

```powershell
unity run "Tests~/UnityProject" --timeout 240 --log-file "Tests~/unity-validation.log" -- -executeMethod TelemetrySmoke.Run -nographics
```

Expected: `TELEMETRY_SMOKE_PASS`, exit 0, and `Tests~/UnityProject/ValidationResults.json` with `success:true`. The fixture captures a real `Debug.Log` from a background thread, calls all requested facade methods, rejects invalid DTOs, checks Build GUID priority through the resolver, and verifies injected version/commit and durable JSONL. This is an Editor test of identity resolution, not proof of a built player's GUID. It disables quit upload and intentionally uses an unreachable endpoint so pending JSONL can be inspected, then deletes its temporary spool. Keep the Editor log under `Tests~` (or outside imported assets), not the package root: an actively changing package-root log triggers Unity asset import loops. The fixture pins Unity 6000.3.22f1; use a separate copy/appropriate ProjectVersion when validating another installed Editor.

With Collector listening on local port 8080, `unity run "Tests~/UnityProject" --timeout 240 --no-tail --log-file "Tests~/unity-live.log" -- -executeMethod TelemetrySmoke.RunLive -nographics` checks a real Unity threaded log and structured event through the Collector session API before printing `TELEMETRY_LIVE_PASS`.

Recorded validation: Unity CLI 1.0.0-beta.11, Unity 6000.3.22f1 Windows Editor, the live Unity Editor to Collector upload, and .NET 10 loopback checks. No IL2CPP player/device or Windows Standalone build execution is claimed. LSP diagnostics are unavailable in this environment (C# language server not installed).
