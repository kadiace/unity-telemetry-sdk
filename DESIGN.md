# Unity Telemetry SDK 설계 문서

## 1. 개요

`unity-telemetry-sdk` (`com.unitytesthub.telemetry`, v0.1.0, Schema v1)는 Unity 게임 클라이언트에서 런타임 로그, 구조화된 이벤트, 수치 메트릭을 수집해 로컬 디스크에 안전하게 스풀링하고 백그라운드에서 HTTP(`unity-collector`)로 전송하는 Unity Package Manager(UPM) 패키지입니다.

- **핵심 목표**: 게임 메인 스레드 차단 없이(Non-blocking) 텔레메트리를 수집하고, 네트워크 장애나 앱 재시작 상황에서도 로컬 디스크 스풀을 통해 최소 1회(At-least-once) 전송을 보장합니다.
- **지원 환경**: Unity 2021.3 이상 (.NET Standard 2.1 호환, Mono / IL2CPP 데스크톱·모바일). 백그라운드 스레드와 로컬 파일 I/O가 필요하므로 **WebGL은 명시적으로 지원하지 않습니다**(`PlatformNotSupportedException`).

---

## 2. 기술 스택 및 의존성

- **패키지 형식**: UPM 패키지 (`package.json`, `com.unitytesthub.telemetry`)
- **어셈블리 구성**: 단일 런타임 어셈블리 `UnityTestHub.Telemetry` (`Runtime/UnityTestHub.Telemetry.asmdef`, `autoReferenced: true`)
- **의존성**:
  - `com.unity.modules.jsonserialize` (`1.0.0`): DTO 직렬화(`JsonUtility.ToJson`)에만 사용
  - 외부 서드파티 의존성 및 동적 코드 생성 없음
- **계층 분리**:
  - **Core 계층** (`TelemetryClient.cs`, `TelemetryOptions.cs`, `TelemetryRecord.cs`): `UnityEngine` 의존성이 전혀 없는 순수 .NET 코드로, 별도 .NET 콘솔 테스트(`Tests~/Core`)에서 독립 검증 가능
  - **Unity 어댑터 계층** (`Telemetry.cs`, `TelemetrySettings.cs`): Unity 라이프사이클 훅, `ScriptableObject` 설정, `SceneManager`, `Application.logMessageReceivedThreaded` 연동 담당

---

## 3. 디렉터리 및 모듈 구조

```text
unity-telemetry-sdk/
├── package.json                            # UPM 패키지 매니페스트
├── README.md                               # 사용법 및 프로토콜 명세
├── Runtime/
│   ├── UnityTestHub.Telemetry.asmdef       # 런타임 어셈블리 정의
│   ├── Telemetry.cs                        # Unity 정적 파사드 및 라이프사이클 훅
│   ├── TelemetrySettings.cs                # Inspector용 ScriptableObject 설정
│   ├── TelemetryClient.cs                  # 비-Unity 핵심 클라이언트, 워커 스레드, 디스크 스풀, HTTP 업로더
│   ├── TelemetryOptions.cs                 # 핵심 설정 스냅샷, 유효성 검사, TelemetryLevel 열거형
│   └── TelemetryRecord.cs                  # 내부 레코드 모델 및 리플렉션 없는 JSON 직렬화기
└── Tests~/                                 # UPM 임포트 제외 테스트 디렉터리
    ├── Core/                               # .NET 10 루프백 HttpListener 통합 테스트 (6개 스위트)
    └── UnityProject/                       # Unity Editor 스모크 테스트 및 라이브 Collector 연동 테스트
```

---

## 4. 주요 기능 및 공개 API

### 4.1 Unity 정적 파사드 (`Telemetry`)
- **자동/수동 라이프사이클**:
  - `Resources/TelemetrySettings.asset`이 존재하고 `autoStart == true`이면 `[RuntimeInitializeOnLoadMethod(BeforeSceneLoad)]`에서 자동 시작됩니다.
  - 도메인 리로드/서브시스템 초기화 시(`SubsystemRegistration`) `Reset()`으로 정리되며, `Telemetry.Start(settings)` / `Telemetry.Stop()`으로 수동 제어도 가능합니다.
- **수집 API** (모두 `bool` 반환 — 미시작, 비활성, 레벨 필터링, 유효성 실패, 큐 오버플로우 시 `false`):
  - `Telemetry.Info(category, message)` / `Warning(category, message)` / `Error(category, message, stackTrace = "")`
  - `Telemetry.Event(name, string dataJson = "", category = "custom")`: 사전 직렬화된 JSON 문자열 이벤트
  - `Telemetry.Event(name, object data, category = "custom")`: DTO 검증(`ValidDto`) 후 호출 스레드에서 동기적으로 `JsonUtility.ToJson` 직렬화
  - `Telemetry.Count(name, long value = 1, category = "metrics")`: 64비트 정수 카운터 (`unit: "count"`)
  - `Telemetry.Measure(name, double value, unit = "", category = "metrics")` / `Metric(...)`: 유한 실수 메트릭
- **제어 및 유틸리티**:
  - `Telemetry.Flush()`: 파일 워커를 깨워 즉시 디스크 플러시 요청
  - `Telemetry.Upload()`: 업로드 워커를 깨워 즉시 전송 시도 (백오프 기한은 준수)
  - `Telemetry.ResolveBuildId(buildGuid, fallback, commit)`: `Application.buildGUID` -> `fallback` -> `commit` -> `"editor"` 순으로 빌드 ID 결정

### 4.2 핵심 클라이언트 (`TelemetryClient : IDisposable`)
- Unity 없이 직접 인스턴스화 가능한 핵심 엔진으로, `SessionId`, `ClientId`, `LastError`, `DroppedCount`, `DeliveredBatchCount`, `RejectedBatchCount`, `IsStopped` 진단 속성과 `Flush()`, `Upload()`, `Shutdown(timeoutMs)`, `Dispose()`를 제공합니다.
- Unity의 `Application.logMessageReceivedThreaded`와 `SceneManager.activeSceneChanged` 이벤트가 이 클라이언트의 `Log()` 및 `SetScene()`으로 전달됩니다.

---

## 5. 내부 아키텍처 및 데이터 흐름

```mermaid
flowchart LR
    Caller["Game / Unity Thread<br/>(Telemetry API / logMessageReceivedThreaded)"]
    Queue["ConcurrentQueue<br/>(Bounded: QueueCapacity)"]
    FileWorker["File Worker Thread<br/>('Unity Telemetry')"]
    Spool["Disk Spool<br/>staging.tmp -> *.batch"]
    UploadWorker["Upload Worker Thread<br/>('Unity Telemetry Upload')"]
    Collector["unity-collector<br/>POST /api/v1/logs/batches"]
    Ack["*.ack -> Delete"]
    Retry["retry file<br/>(Exp. Backoff + Jitter)"]
    Reject["*.rejected<br/>(Quarantine)"]

    Caller -->|"Non-waiting Enqueue"| Queue
    Queue -->|"Drain (BatchSize / FlushInterval)"| FileWorker
    FileWorker -->|"Atomic Rename + Flush(true)"| Spool
    Spool -->|"One Due Batch at a Time"| UploadWorker
    UploadWorker -->|"HTTP POST (NDJSON + Gzip)"| Collector
    Collector -->|"200 / 201"| Ack
    Collector -->|"0 / 408 / 425 / 429 / 5xx"| Retry
    Collector -->|"3xx / Other 4xx"| Reject
```

### 5.1 Non-Waiting Enqueue (`TelemetryClient.Capture`)
- `ConcurrentQueue<TelemetryRecord>`와 `Interlocked` 카운터(`queued`, `dropped`, `capturing`)를 사용해 락이나 디스크/네트워크 I/O 없이 즉시 반환합니다.
- 큐가 `QueueCapacity`를 초과하면 **최신 레코드를 드롭**하고 `DroppedCount`를 증가시킵니다.
- 호출 시점의 `DateTime.UtcNow`와 volatile `scene` 스냅샷을 함께 기록합니다.

### 5.2 파일 워커 (`"Unity Telemetry"`, `Run()`)
1. 스풀 디렉터리(`<persistentDataPath>/unity-telemetry/<projectId>`)에 `owner.lock`(`FileShare.None`)을 획득해 다중 프로세스 충돌을 방지합니다.
2. 영구 `client-id`(32자 hex GUID)를 로드하거나 원자적으로 생성하고, 이전 실행의 잔여 `*.tmp` / `*.ack` 디렉터리를 정리합니다.
3. `FlushIntervalMilliseconds` 경과, `queued >= BatchSize`, `Flush()` 호출, 또는 종료 시점에 최대 `BatchSize`개 레코드를 꺼내 단조 증가 `seq`를 부여하고 UTF-8 NDJSON으로 직렬화합니다.
4. `MaxDiskBytes` 쿼터를 초과하면 기존 배치를 삭제하지 않고 새 배치를 드롭하며 `LastError`를 기록합니다.
5. `staging.tmp/headers`(바이너리: endpoint, projectId, buildId, sessionId, gzip)와 `staging.tmp/body.jsonl`을 `Flush(true)` 후 `<batch-guid>.batch`로 원자적 이동합니다.

### 5.3 업로드 워커 (`"Unity Telemetry Upload"`, `UploadLoop()`)
1. `*.batch` 디렉터리를 이름순으로 스캔해 재시도 기한(`retry` 파일)이 도래한 배치를 **한 번에 하나씩** 전송합니다.
2. 불변 `headers`와 `body.jsonl`(필요 시 메모리 내 Gzip 압축)을 `HttpWebRequest`로 전송합니다 (`AllowAutoRedirect = false`).
3. **응답 처리**:
   - **성공 (`200`, `201`)**: `.batch` -> `.ack` 이동 후 삭제, `DeliveredBatchCount` 증가.
   - **영구 오류 (`3xx`, `408`/`425`/`429` 외 `4xx`)**: `rejection.txt` 기록 후 `.rejected`로 격리, `RejectedBatchCount` 증가 (자동 재시도 안 함).
   - **일시 오류 (네트워크 실패, `408`, `425`, `429`, `5xx`)**: `min(RetryMaxMs, RetryBaseMs * 2^(attempt-1))`에 75~100% 지터를 적용해 `retry` 파일에 다음 시도 시각을 영속화합니다.

---

## 6. 설정 및 라이프사이클

`TelemetrySettings`(Inspector)는 시작 시 `TelemetryOptions.Snapshot()`으로 불변 스냅샷을 생성합니다(런타임 동적 변경 불가).

| 주요 설정 (`TelemetrySettings`) | 기본값 | 설명 |
| --- | --- | --- |
| `projectId` / `buildId` / `versionOverride` | `"my-project"` / `""` / `""` | 프로젝트·빌드·버전 식별자 (`Application.buildGUID` 및 `Application.version` 우선/폴백) |
| `developmentUrl` / `releaseUrl` | `"http://localhost:8080"` / `""` | Editor·Dev 빌드와 Release 빌드별 Collector 베이스 URL (`/api/v1/logs/batches` 자동 부착) |
| `captureUnityLogs` / `minimumLevel` | `true` / `Info` | Unity 로그 자동 수집 여부 및 최소 레벨(`Info`, `Warning`, `Error`) |
| `gzip` | `true` | `Content-Encoding: gzip` 압축 전송 여부 |
| `flushIntervalMilliseconds` / `uploadIntervalMilliseconds` | `100` / `5000` | 디스크 플러시 주기 및 업로드 스캔 주기 |
| `queueCapacity` / `batchSize` | `2048` / `100` | 메모리 큐 상한 및 배치당 최대 레코드 수 (`1..1024`) |
| `maxEventBytes` / `maxDiskMegabytes` | `65536` / `32` | 단일 레코드 최대 바이트 및 디스크 스풀 총 용량 상한 |
| `uploadOnQuit` / `shutdownTimeoutMilliseconds` | `true` / `2000` | 종료 시 잔여 배치 전송 여부 및 종료 대기 타임아웃 |

### 종료 흐름 (`Shutdown`)
`Application.quitting` 또는 `Telemetry.Stop()` 호출 시 신규 수집을 즉시 차단(`stopping = 1`)하고, 종료 기한 타이머(`activeRequest?.Abort()`)를 설정한 뒤 파일 워커가 남은 큐를 디스크에 플러시하고 업로드 워커가 기한 내 전송 가능한 배치를 마무리합니다.

---

## 7. 데이터 모델 및 전송 스키마

- **HTTP 요청**: `POST <baseUrl>/api/v1/logs/batches`
  - 헤더: `Content-Type: application/x-ndjson`, `Content-Encoding: gzip`(선택), `X-Project-Id`, `X-Build-Id`, `X-Session-Id`, `X-Batch-Id`
  - 본문: `\n` 구분 UTF-8 NDJSON
- **레코드 스키마 (`schema_version: 1`)**: `TelemetryRecord.Serialize`가 리플렉션 없이 `StringBuilder`로 직렬화합니다.
  - 공통 필드: `schema_version`, `seq`, `timestamp_utc`(ISO-8601 `"O"`), `project_id`, `version`, `build_id`, `commit`(선택), `client_id`, `session_id`
  - 페이로드 필드: `kind`(`"log" | "event" | "metric"`), `level`(`"info" | "warning" | "error"`), `category`, `scene`, `event_name`, `message`, `stack_trace`, `data_json`(항상 JSON 인코딩된 문자열; 메트릭은 `{"value":...,"unit":"..."}`)

---

## 8. 주요 설계 결정 및 제약 사항

- **불변 온디스크 배치**: 배치 저장 시점에 엔드포인트·헤더·본문이 고정되므로 앱 재시작 후 재시도해도 동일한 `X-Batch-Id`와 본문이 전송되어 Collector 측 멱등성/중복 제거와 정확히 맞물립니다.
- **재귀 로깅 방지**: SDK 내부 오류는 절대 `Debug.Log`를 호출하지 않고 `LastError`와 카운터로만 노출합니다.
- **엄격한 DTO 검증**: `Telemetry.ValidDto`는 `UnityEngine.Object`, `IDictionary`, `Delegate`, 비-`[Serializable]` 타입, 순환 참조(깊이 >= 32), `NaN`/`Infinity`를 거부합니다. 반면 문자열 오버로드 `Event(name, string dataJson)`는 원문을 신뢰하므로 잘못된 JSON 전달 시 배치 전체가 `400`으로 `.rejected` 격리될 수 있습니다.
- **격리 데이터 쿼터 포함**: `.rejected` 디렉터리도 `MaxDiskBytes`에 포함되며 자동 삭제되지 않으므로 운영자가 수동 정리해야 합니다.
- **범위 외 기능**: PII 마스킹, 인증 헤더, `Retry-After` 헤더 파싱, 네이티브 크래시 핸들러는 MVP 범위에서 제외되어 있습니다.
