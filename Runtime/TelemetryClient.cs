using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Threading;

namespace UnityTestHub.Telemetry
{
    public sealed class TelemetryClient : IDisposable
    {
        private readonly TelemetryOptions options;
        private readonly ConcurrentQueue<TelemetryRecord> queue = new ConcurrentQueue<TelemetryRecord>();
        private readonly Thread worker;
        private Thread uploader;
        private readonly object diskGate = new object();
        private readonly AutoResetEvent fileWake = new AutoResetEvent(false), uploadWake = new AutoResetEvent(false);
        private int queued, stopping, capturing, fileStopped, flushRequested;
        private long shutdownDeadline = long.MaxValue;
        private HttpWebRequest activeRequest;
        private Timer shutdownTimer;
        private long sequence, dropped, delivered, rejected;
        private string scene = "", lastError = "", clientId, localLogFilePath = "";
        private string sessionId = Guid.NewGuid().ToString("N");
        private readonly Random random = new Random();

        public string SessionId => Volatile.Read(ref sessionId) ?? "";
        public string ClientId => Volatile.Read(ref clientId) ?? "";
        public string LocalLogFilePath => Volatile.Read(ref localLogFilePath) ?? "";
        public string LastError => Volatile.Read(ref lastError);
        public long DroppedCount => Interlocked.Read(ref dropped);
        public long DeliveredBatchCount => Interlocked.Read(ref delivered);
        public long RejectedBatchCount => Interlocked.Read(ref rejected);
        public bool IsStopped => !worker.IsAlive;

        public TelemetryClient(TelemetryOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            this.options = options.Snapshot();
            worker = new Thread(Run) { IsBackground = true, Name = "Unity Telemetry" };
            worker.Start();
        }

        public void SetScene(string value) => Volatile.Write(ref scene, value ?? "");

        public void ClearSession() => Volatile.Write(ref sessionId, "");

        public string StartNewSession()
        {
            var next = Guid.NewGuid().ToString("N");
            Volatile.Write(ref sessionId, next);
            return next;
        }

        public void SetSession(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 128 || !IsAsciiAlnum(value[0]))
                throw new ArgumentException("SessionId must be 1-128 ASCII letters, digits, '.', '_' or '-', starting with a letter or digit.", nameof(value));
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                if (!IsAsciiAlnum(c) && c != '.' && c != '_' && c != '-')
                    throw new ArgumentException("SessionId must be 1-128 ASCII letters, digits, '.', '_' or '-', starting with a letter or digit.", nameof(value));
            }
            Volatile.Write(ref sessionId, value);
        }

        private static bool IsAsciiAlnum(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');

        public bool Log(string message, string level = "info", string category = "unity", string stackTrace = "")
            => Capture("log", level, category, "", message, stackTrace, "");

        public bool Info(string message, string category = "custom") => Log(message, "info", category);
        public bool Warning(string message, string category = "custom") => Log(message, "warning", category);
        public bool Error(string message, string category = "custom", string stackTrace = "") => Log(message, "error", category, stackTrace);
        public bool Count(string name, long value = 1, string category = "metrics") => !string.IsNullOrWhiteSpace(name) &&
            Capture("metric", "info", category, name, "", "", "{\"value\":" + value.ToString(CultureInfo.InvariantCulture) + ",\"unit\":\"count\"}");
        public bool Measure(string name, double value, string unit = "", string category = "metrics") => Metric(name, value, unit, category);

        public bool Event(string name, string dataJson = "", string category = "custom")
            => !string.IsNullOrWhiteSpace(name) && Capture("event", "info", category, name, "", "", dataJson);

        public bool Metric(string name, double value, string unit = "", string category = "metrics")
        {
            if (string.IsNullOrWhiteSpace(name) || double.IsNaN(value) || double.IsInfinity(value)) return false;
            return Capture("metric", "info", category, name, "", "", "{\"value\":" +
                value.ToString("R", CultureInfo.InvariantCulture) + ",\"unit\":" + TelemetryRecord.Quote(unit) + "}");
        }

        private bool Capture(string kind, string level, string category, string name, string message, string stack, string data)
        {
            Interlocked.Increment(ref capturing);
            try
            {
                var currentSession = Volatile.Read(ref sessionId);
                var severity = level == "info" ? 0 : level == "warning" ? 1 : level == "error" ? 2 : -1;
                if (!options.Enabled || string.IsNullOrEmpty(currentSession) || severity < (int)options.MinimumLevel || Volatile.Read(ref stopping) != 0 ||
                    string.IsNullOrWhiteSpace(category) || category.Length > 256) return false;
                if ((long)(message?.Length ?? 0) + (stack?.Length ?? 0) + (data?.Length ?? 0) +
                    (name?.Length ?? 0) + (category?.Length ?? 0) + (level?.Length ?? 0) > options.MaxEventBytes)
                {
                    Interlocked.Increment(ref dropped);
                    return false;
                }
                if (Interlocked.Increment(ref queued) > options.QueueCapacity)
                {
                    Interlocked.Decrement(ref queued);
                    Interlocked.Increment(ref dropped);
                    return false;
                }
                queue.Enqueue(new TelemetryRecord
                {
                    Timestamp = DateTime.UtcNow, SessionId = currentSession,
                    Kind = kind, Level = level, Category = category, EventName = name,
                    Message = message, StackTrace = stack, DataJson = data, Scene = Volatile.Read(ref scene)
                });
                return true;
            }
            finally { Interlocked.Decrement(ref capturing); }
        }

        public void Flush() { Interlocked.Exchange(ref flushRequested, 1); fileWake.Set(); }
        public void Upload() => uploadWake.Set();

        public void Dispose() => RequestStop(options.ShutdownTimeoutMilliseconds);

        public bool Shutdown(int timeoutMilliseconds = -1)
        {
            if (timeoutMilliseconds < -1) throw new ArgumentOutOfRangeException(nameof(timeoutMilliseconds));
            var timeout = timeoutMilliseconds == -1 ? options.ShutdownTimeoutMilliseconds : timeoutMilliseconds;
            RequestStop(timeout);
            return worker.Join(timeout);
        }

        private void RequestStop(int timeout)
        {
            if (Interlocked.CompareExchange(ref stopping, 1, 0) != 0) return;
            Interlocked.Exchange(ref shutdownDeadline, Stopwatch.GetTimestamp() + (long)(timeout * (double)Stopwatch.Frequency / 1000));
            shutdownTimer = new Timer(_ => Volatile.Read(ref activeRequest)?.Abort(), null, timeout, Timeout.Infinite);
            if (!options.UploadOnQuit) Volatile.Read(ref activeRequest)?.Abort();
            fileWake.Set();
            uploadWake.Set();
        }

        private bool DeadlineExpired => Stopwatch.GetTimestamp() >= Interlocked.Read(ref shutdownDeadline);

        private void Run()
        {
            var pending = new List<string>();
            FileStream ownership = null;
            try
            {
                if (!options.Enabled) return;
                Directory.CreateDirectory(options.DirectoryPath);
                ownership = new FileStream(Path.Combine(options.DirectoryPath, "owner.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                var identity = Path.Combine(options.DirectoryPath, "client-id");
                if (!File.Exists(identity))
                {
                    WriteDurable(identity + ".tmp", Encoding.UTF8.GetBytes(Guid.NewGuid().ToString("N")));
                    File.Move(identity + ".tmp", identity);
                }
                Volatile.Write(ref clientId, File.ReadAllText(identity));
                InitializeLocalLogFile();
                foreach (var temporary in Directory.GetDirectories(options.DirectoryPath, "*.tmp")) Directory.Delete(temporary, true);
                foreach (var acknowledged in Directory.GetDirectories(options.DirectoryPath, "*.ack")) Directory.Delete(acknowledged, true);
                uploader = new Thread(UploadLoop) { IsBackground = true, Name = "Unity Telemetry Upload" };
                uploader.Start();
                var nextFlush = Stopwatch.StartNew();
                while (true)
                {
                    try
                    {
                        var stoppingNow = Volatile.Read(ref stopping) != 0;
                        if (stoppingNow && DeadlineExpired) break;
                        if (!stoppingNow && nextFlush.ElapsedMilliseconds < options.FlushIntervalMilliseconds &&
                            Volatile.Read(ref queued) < options.BatchSize && Volatile.Read(ref flushRequested) == 0)
                        {
                            fileWake.WaitOne(10);
                            continue;
                        }
                        Interlocked.Exchange(ref flushRequested, 0);
                        if (pending.Count == 0) Drain(pending);
                        if (pending.Count > 0)
                        {
                            lock (diskGate) Persist(pending);
                            pending.Clear();
                        }
                        nextFlush.Restart();
                        if (stoppingNow && queue.IsEmpty && Volatile.Read(ref capturing) == 0) break;
                    }
                    catch (Exception error)
                    {
                        Volatile.Write(ref lastError, error.GetType().Name + ": " + error.Message);
                        if (Volatile.Read(ref stopping) != 0) break;
                    }
                    if (Volatile.Read(ref stopping) == 0) fileWake.WaitOne(10);
                }
            }
            catch (Exception error)
            {
                Volatile.Write(ref lastError, error.GetType().Name + ": " + error.Message);
                Interlocked.Exchange(ref stopping, 1);
            }
            finally
            {
                Volatile.Write(ref fileStopped, 1);
                uploadWake.Set();
                uploader?.Join();
                shutdownTimer?.Dispose();
                ownership?.Dispose();
            }
        }

        private void UploadLoop()
        {
            if (!options.RetryPendingOnStartup) uploadWake.WaitOne(options.UploadIntervalMilliseconds);
            while (true)
            {
                var stoppingNow = Volatile.Read(ref stopping) != 0;
                if (stoppingNow && (!options.UploadOnQuit || DeadlineExpired)) return;
                var sent = false;
                try { if (options.Enabled) sent = SendNext(); }
                catch (Exception error) { Volatile.Write(ref lastError, error.GetType().Name + ": " + error.Message); }
                if (stoppingNow && !sent && Volatile.Read(ref fileStopped) != 0) return;
                if (!stoppingNow || !sent) uploadWake.WaitOne(stoppingNow ? 10 : options.UploadIntervalMilliseconds);
            }
        }

        private void Drain(List<string> pending)
        {
            for (var count = 0; count < options.BatchSize && queue.TryDequeue(out var record); count++)
            {
                Interlocked.Decrement(ref queued);
                record.Sequence = ++sequence;
                var line = record.Serialize(options, clientId);
                if (Encoding.UTF8.GetByteCount(line) + 1 > options.MaxEventBytes) Interlocked.Increment(ref dropped);
                else pending.Add(line);
            }
        }

        private void Persist(List<string> pending)
        {
            var body = Encoding.UTF8.GetBytes(string.Join("\n", pending) + "\n");
            AppendLocalLog(body);
            long diskBytes = 0;
            foreach (var file in Directory.GetFiles(options.DirectoryPath, "*", SearchOption.AllDirectories))
                diskBytes += new FileInfo(file).Length;
            if (diskBytes + body.Length + 4096 > options.MaxDiskBytes)
            {
                Interlocked.Add(ref dropped, pending.Count);
                Volatile.Write(ref lastError, "Disk quota reached; newest records dropped, existing batches retained.");
                return;
            }
            var batch = Guid.NewGuid().ToString("N");
            var temporary = Path.Combine(options.DirectoryPath, "staging.tmp");
            if (Directory.Exists(temporary)) Directory.Delete(temporary, true);
            Directory.CreateDirectory(temporary);
            using (var stream = new FileStream(Path.Combine(temporary, "headers"), FileMode.Create, FileAccess.Write))
            {
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    writer.Write(options.Endpoint); writer.Write(options.ProjectId);
                    writer.Write(options.BuildId); writer.Write(options.Gzip);
                }
                stream.Flush(true);
            }
            WriteDurable(Path.Combine(temporary, "body.jsonl"), body);
            Directory.Move(temporary, Path.Combine(options.DirectoryPath, batch + ".batch"));
        }

        private bool SendNext()
        {
            var batches = Directory.GetDirectories(options.DirectoryPath, "*.batch");
            Array.Sort(batches, StringComparer.Ordinal);
            foreach (var batch in batches)
            {
                var retryPath = Path.Combine(batch, "retry");
                var attempt = 0;
                if (File.Exists(retryPath))
                {
                    var parts = File.ReadAllText(retryPath).Split('|');
                    attempt = int.Parse(parts[0], CultureInfo.InvariantCulture);
                    if (DateTime.UtcNow.Ticks < long.Parse(parts[1], CultureInfo.InvariantCulture)) continue;
                }
                string endpoint, project, build;
                bool gzip;
                using (var reader = new BinaryReader(File.OpenRead(Path.Combine(batch, "headers"))))
                {
                    endpoint = reader.ReadString(); project = reader.ReadString(); build = reader.ReadString();
                    gzip = reader.ReadBoolean();
                }
                var body = File.ReadAllBytes(Path.Combine(batch, "body.jsonl"));
                if (gzip)
                {
                    using (var compressed = new MemoryStream())
                    {
                        using (var zip = new GZipStream(compressed, CompressionMode.Compress, true)) zip.Write(body, 0, body.Length);
                        body = compressed.ToArray();
                    }
                }
                var status = Post(endpoint, project, build, Path.GetFileNameWithoutExtension(batch), body, gzip);
                if (status == 200 || status == 201)
                {
                    lock (diskGate)
                    {
                        Directory.Move(batch, Path.ChangeExtension(batch, ".ack"));
                        Directory.Delete(Path.ChangeExtension(batch, ".ack"), true);
                    }
                    Interlocked.Increment(ref delivered);
                }
                else if (status >= 400 && status < 500 && status != 408 && status != 425 && status != 429 || status >= 300 && status < 400)
                {
                    File.WriteAllText(Path.Combine(batch, "rejection.txt"), "HTTP " + status.ToString(CultureInfo.InvariantCulture));
                    lock (diskGate) Directory.Move(batch, Path.ChangeExtension(batch, ".rejected"));
                    Interlocked.Increment(ref rejected);
                    Volatile.Write(ref lastError, "Permanent HTTP " + status + "; batch quarantined.");
                }
                else
                {
                    attempt = Math.Min(attempt + 1, 30);
                    var delay = Math.Min(options.RetryMaxMilliseconds, options.RetryBaseMilliseconds * Math.Pow(2, attempt - 1));
                    var next = DateTime.UtcNow.AddMilliseconds(delay * (0.75 + random.NextDouble() * 0.25)).Ticks;
                    var state = attempt.ToString(CultureInfo.InvariantCulture) + "|" + next.ToString(CultureInfo.InvariantCulture);
                    lock (diskGate)
                    {
                        WriteDurable(retryPath + ".tmp", Encoding.UTF8.GetBytes(state));
                        if (File.Exists(retryPath)) File.Delete(retryPath);
                        File.Move(retryPath + ".tmp", retryPath);
                    }
                    Volatile.Write(ref lastError, "Transient HTTP/network status " + status + "; retry scheduled.");
                }
                return true;
            }
            return false;
        }

        private int Post(string endpoint, string project, string build, string batch, byte[] body, bool gzip)
        {
            var request = (HttpWebRequest)WebRequest.Create(endpoint);
            Volatile.Write(ref activeRequest, request);
            request.Method = "POST";
            request.ContentType = "application/x-ndjson";
            request.Timeout = options.RequestTimeoutMilliseconds;
            request.ReadWriteTimeout = options.RequestTimeoutMilliseconds;
            request.AllowAutoRedirect = false;
            request.Headers["X-Project-Id"] = project;
            request.Headers["X-Build-Id"] = build;
            request.Headers["X-Batch-Id"] = batch;
            if (gzip) request.Headers["Content-Encoding"] = "gzip";
            request.ContentLength = body.Length;
            try
            {
                if (Volatile.Read(ref stopping) != 0 && (!options.UploadOnQuit || DeadlineExpired)) return 0;
                using (var stream = request.GetRequestStream()) stream.Write(body, 0, body.Length);
                using (var response = (HttpWebResponse)request.GetResponse()) return (int)response.StatusCode;
            }
            catch (WebException error)
            {
                using (var response = error.Response as HttpWebResponse)
                    return response == null ? 0 : (int)response.StatusCode;
            }
            finally { Volatile.Write(ref activeRequest, null); }
        }

        private void InitializeLocalLogFile()
        {
            if (!options.SaveLocalLogFile || string.IsNullOrWhiteSpace(options.LocalLogDirectoryPath)) return;
            try
            {
                Directory.CreateDirectory(options.LocalLogDirectoryPath);
                var safeVersion = SanitizeFileNameSegment(options.Version);
                var currentSession = Volatile.Read(ref sessionId) ?? "";
                var shortSession = currentSession.Length > 8 ? currentSession.Substring(0, 8) : currentSession;
                var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                var fileName = string.IsNullOrEmpty(shortSession)
                    ? $"telemetry-{safeVersion}-{stamp}.ndjson"
                    : $"telemetry-{safeVersion}-{stamp}-{shortSession}.ndjson";
                Volatile.Write(ref localLogFilePath, Path.Combine(options.LocalLogDirectoryPath, fileName));
            }
            catch (Exception error)
            {
                Volatile.Write(ref lastError, "LocalLogInit " + error.GetType().Name + ": " + error.Message);
            }
        }

        private void AppendLocalLog(byte[] body)
        {
            var path = Volatile.Read(ref localLogFilePath);
            if (string.IsNullOrEmpty(path) || body == null || body.Length == 0) return;
            try
            {
                using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
                {
                    stream.Write(body, 0, body.Length);
                    stream.Flush(true);
                }
            }
            catch (Exception error)
            {
                Volatile.Write(ref lastError, "LocalLogWrite " + error.GetType().Name + ": " + error.Message);
            }
        }

        private static string SanitizeFileNameSegment(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "unknown";
            var invalid = Path.GetInvalidFileNameChars();
            var builder = new StringBuilder(value.Length);
            foreach (var c in value.Trim())
            {
                if (Array.IndexOf(invalid, c) >= 0 || char.IsWhiteSpace(c)) builder.Append('_');
                else builder.Append(c);
            }
            return builder.Length > 0 ? builder.ToString() : "unknown";
        }

        private static void WriteDurable(string path, byte[] bytes)
        {
            using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
        }
    }
}
