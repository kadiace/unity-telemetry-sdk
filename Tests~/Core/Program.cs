using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using UnityTestHub.Telemetry;

internal static class Program
{
    private static void Main()
    {
        var root = Path.Combine(Path.GetTempPath(), "telemetry-validation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            ContractAndConcurrency(Path.Combine(root, "contract"));
            RestartRetry(Path.Combine(root, "retry"));
            PermanentAndThrottle(Path.Combine(root, "status"));
            BoundsAndBadInput(Path.Combine(root, "bounds"));
            FacadeAndConfiguration(Path.Combine(root, "configuration"));
            IndependentPersistenceAndShutdown(Path.Combine(root, "independent"));
            SessionLifecycle(Path.Combine(root, "session"));
            Console.WriteLine("PASS: all telemetry surface checks");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void SessionLifecycle(string directory)
    {
        using (var server = new Collector())
        {
            var options = Options(directory, server.Url);
            options.FlushIntervalMilliseconds = 200;
            var client = new TelemetryClient(options);
            var firstSession = client.SessionId;
            Check(!string.IsNullOrEmpty(firstSession), "initial session issued");
            Check(client.Event("session_one"), "capture in first session");
            client.ClearSession();
            Check(client.SessionId == "", "session cleared");
            Check(!client.Info("ignored on title"), "log ignored while session cleared");
            Check(!client.Event("ignored_event"), "event ignored while session cleared");
            var secondSession = client.StartNewSession();
            Check(!string.IsNullOrEmpty(secondSession) && secondSession != firstSession, "new session issued");
            Check(client.Event("session_two"), "capture in second session");
            client.Flush();
            Wait(() => server.Requests.Sum(r => Lines(r.Body).Length) == 2, "both session records delivered");
            var records = server.Requests.SelectMany(r => Lines(r.Body)).Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();
            Check(records.Length == 2, "only 2 records delivered (cleared logs dropped)");
            Check(records[0].GetProperty("session_id").GetString() == firstSession && records[0].GetProperty("event_name").GetString() == "session_one", "first session record");
            Check(records[1].GetProperty("session_id").GetString() == secondSession && records[1].GetProperty("event_name").GetString() == "session_two", "second session record");
            Check(server.Requests.All(r => r.Session == null), "no X-Session-Id header");
            Stop(client);
            Console.WriteLine("PASS: ClearSession ignores logs, StartNewSession resumes with new session_id in JSON");
        }
    }

    private static void ContractAndConcurrency(string directory)
    {
        using (var server = new Collector())
        {
            var options = Options(directory, server.Url);
            var client = new TelemetryClient(options);
            client.SetScene("Test Scene");
            Parallel.For(0, 100, index => Check(client.Log("line\n\"\\" + index + " \ud83d\ude00", "info", "test", "stack\ntrace"), "enqueue"));
            Check(client.Event("test_event", "{\"nested\":true}"), "event enqueue");
            Check(client.Metric("frame_time", 12.5, "ms"), "metric enqueue");
            Wait(() => server.Requests.Sum(request => Lines(request.Body).Length) == 102 && client.DeliveredBatchCount >= 2, "contract delivery");
            var sequences = new List<long>();
            foreach (var request in server.Requests)
            {
                Check(request.Gzip && request.ContentType == "application/x-ndjson", "HTTP encoding/type");
                Check(request.Project == "test-project" && request.Build == "build-1", "identity headers");
                Check(request.Path == "/api/v1/logs/batches" && request.Batch.Length == 32, "route/batch");
                foreach (var line in Lines(request.Body))
                {
                    using (var json = JsonDocument.Parse(line))
                    {
                        var record = json.RootElement;
                        Check(record.EnumerateObject().Count() == 16, "all 16 schema fields");
                        Check(record.GetProperty("schema_version").GetInt32() == 1, "schema version");
                        Check(request.Session == null, "no X-Session-Id header");
                        Check(record.GetProperty("session_id").GetString() == client.SessionId, "session_id in body");
                        Check(record.GetProperty("project_id").GetString() == request.Project, "project header matches body");
                        Check(record.GetProperty("build_id").GetString() == request.Build, "build header matches body");
                        Check(record.GetProperty("scene").GetString() == "Test Scene", "scene snapshot");
                        Check(DateTime.Parse(record.GetProperty("timestamp_utc").GetString()).Kind != DateTimeKind.Unspecified, "UTC timestamp");
                        sequences.Add(record.GetProperty("seq").GetInt64());
                        var kind = record.GetProperty("kind").GetString();
                        if (kind == "log") Check(record.GetProperty("message").GetString().Contains("\n\"\\"), "string round trip");
                        else using (var data = JsonDocument.Parse(record.GetProperty("data_json").GetString()))
                            Check(data.RootElement.ValueKind == JsonValueKind.Object, "double-encoded data_json");
                    }
                }
            }
            Check(sequences.OrderBy(value => value).SequenceEqual(Enumerable.Range(1, 102).Select(value => (long)value)), "concurrent sequence uniqueness");
            Stop(client);
            Check(Directory.GetDirectories(directory, "*.batch").Length == 0, "acknowledged batches removed");
            Console.WriteLine("PASS: gzip HTTP, schema, escaping, 100 concurrent logs, event, metric, acknowledgments");
        }
    }

    private static void RestartRetry(string directory)
    {
        using (var server = new Collector(503, 200))
        {
            var options = Options(directory, server.Url);
            options.RetryBaseMilliseconds = 1500;
            options.RetryMaxMilliseconds = 1500;
            var first = new TelemetryClient(options);
            first.Event("restart", "{\"value\":1}");
            Wait(() => Directory.Exists(directory) && Directory.GetFiles(directory, "retry", SearchOption.AllDirectories).Length == 1, "durable retry state");
            var originalClient = first.ClientId;
            var originalSession = first.SessionId;
            Stop(first);
            var restarted = new TelemetryClient(options);
            Wait(() => restarted.DeliveredBatchCount == 1, "restart delivery");
            Check(restarted.ClientId == originalClient && restarted.SessionId != originalSession, "stable client/new session");
            var requests = server.Requests.ToArray();
            Check(requests.Length == 2 && requests[0].Batch == requests[1].Batch && requests[0].Body == requests[1].Body, "immutable retry/idempotency");
            Check(requests[1].Session == null, "recovered batch has no X-Session-Id header");
            using (var json = JsonDocument.Parse(Lines(requests[1].Body)[0]))
                Check(json.RootElement.GetProperty("session_id").GetString() == originalSession, "recovered batch original session in body");
            Stop(restarted);
            Console.WriteLine("PASS: 503 durable backoff, restart recovery, stable batch/body/client and original headers");
        }
    }

    private static void PermanentAndThrottle(string directory)
    {
        using (var server = new Collector(400, 429, 200))
        {
            var options = Options(directory, server.Url);
            options.Gzip = false;
            options.BatchSize = 1;
            var client = new TelemetryClient(options);
            client.Event("permanent");
            Wait(() => client.RejectedBatchCount == 1, "400 quarantined");
            Check(Directory.GetDirectories(directory, "*.rejected").Length == 1, "rejected retained");
            client.Event("throttled");
            Wait(() => client.DeliveredBatchCount == 1, "429 retried");
            var requests = server.Requests.ToArray();
            Check(requests.Length == 3 && requests[1].Batch == requests[2].Batch && !requests[1].Gzip, "429 retry and plain NDJSON");
            Stop(client);
            Console.WriteLine("PASS: 400 permanent quarantine, 429 retry, uncompressed NDJSON");
        }
    }

    private static void BoundsAndBadInput(string directory)
    {
        using (var server = new Collector())
        {
            var options = Options(directory, server.Url);
            options.QueueCapacity = 4;
            options.MaxEventBytes = 1024;
            options.MaxDiskBytes = 1024;
            var client = new TelemetryClient(options);
            Check(!client.Metric("bad", double.NaN), "reject NaN");
            Check(!client.Log(new string('x', 2048)), "oversize rejected at boundary");
            var watch = Stopwatch.StartNew();
            Parallel.For(0, 10000, index => client.Log("burst"));
            watch.Stop();
            Check(watch.ElapsedMilliseconds < 5000 && client.DroppedCount > 0, "non-waiting bounded callback");
            Stop(client);
            Check(server.Requests.IsEmpty, "quota does not upload unpersisted records");
            Check(!client.Event("stopped"), "stopped client refuses records");
            var invalid = Options(directory, server.Url);
            invalid.ProjectId = "bad\r\nheader";
            try { new TelemetryClient(invalid); throw new Exception("accepted invalid ID"); }
            catch (ArgumentException) { }
            invalid = Options(directory, server.Url);
            invalid.Version = " ";
            try { new TelemetryClient(invalid); throw new Exception("accepted blank version"); }
            catch (ArgumentException) { }
            invalid = Options(directory, server.Url);
            invalid.ProjectId = ".hidden";
            try { new TelemetryClient(invalid); throw new Exception("accepted incompatible project ID"); }
            catch (ArgumentException) { }
            var categoryClient = new TelemetryClient(Options(directory + "-category", server.Url));
            Check(!categoryClient.Log("bad", "info", " ") &&
                !categoryClient.Log("bad", "info", new string('x', 257)) &&
                categoryClient.Log("good", "info", "system"), "invalid category rejected without affecting valid log");
            Wait(() => categoryClient.DeliveredBatchCount == 1, "valid category delivered");
            Check(categoryClient.RejectedBatchCount == 0, "invalid category did not quarantine valid log");
            Stop(categoryClient);
            Console.WriteLine("PASS: bounded burst (" + watch.ElapsedMilliseconds + "ms), quota, invalid metric, oversized record, bad header, stop");
        }
    }

    private static TelemetryOptions Options(string directory, string url) => new TelemetryOptions
    {
        DirectoryPath = directory, Endpoint = url + "api/v1/logs/batches", ProjectId = "test-project",
        BuildId = "build-1", Version = "1.2.3", RetryBaseMilliseconds = 100, RetryMaxMilliseconds = 200
    };

    private static void FacadeAndConfiguration(string directory)
    {
        using (var server = new Collector(201))
        {
            var options = Options(directory, server.Url);
            options.MinimumLevel = TelemetryLevel.Warning;
            options.FlushIntervalMilliseconds = 30000;
            options.UploadIntervalMilliseconds = 30000;
            options.RetryPendingOnStartup = false;
            options.Commit = "commit-abc";
            var client = new TelemetryClient(options);
            options.MinimumLevel = TelemetryLevel.Error;
            Check(!client.Info("filtered") && !client.Event("filtered") && !client.Log("invalid", "bogus"), "minimum/valid level");
            Check(client.Warning("warning") && client.Error("error"), "warning/error facade and options snapshot");
            Thread.Sleep(200);
            Check(Directory.GetFiles(directory, "body.jsonl", SearchOption.AllDirectories).Length == 0 && server.Requests.IsEmpty, "flush interval");
            client.Flush();
            Wait(() => Directory.GetFiles(directory, "body.jsonl", SearchOption.AllDirectories).Length == 1, "explicit flush");
            Check(server.Requests.IsEmpty, "upload interval");
            client.Upload();
            Wait(() => client.DeliveredBatchCount == 1, "HTTP 201 acknowledgment");
            using (var json = JsonDocument.Parse(Lines(server.Requests.First().Body)[0]))
                Check(json.RootElement.GetProperty("commit").GetString() == "commit-abc", "commit injection");
            Stop(client);
            Check(Directory.GetDirectories(directory, "*.batch").Length == 0, "201 cleanup");

            options = Options(directory + "-quit", server.Url);
            options.UploadIntervalMilliseconds = 30000;
            options.RetryPendingOnStartup = false;
            client = new TelemetryClient(options);
            Check(client.Count("counter", long.MaxValue) && client.Measure("duration", 2.5, "ms"), "count/measure facade");
            Check(!client.Event(" ") && !client.Measure("", 1), "event/metric names");
            Check(client.Shutdown(2000), "upload-on-quit shutdown");
            Check(client.DeliveredBatchCount == 1, "quit uploads published final batch");
            Check(server.Requests.Last().Body.Contains(long.MaxValue.ToString()), "count preserves integer precision");

            options = Options(directory + "-disabled", server.Url);
            options.Enabled = false;
            client = new TelemetryClient(options);
            Check(!client.Info("disabled") && client.Shutdown(), "disabled capture");
            Check(!Directory.Exists(options.DirectoryPath), "disabled has no file/network side effects");
            Console.WriteLine("PASS: facade, level/enable/snapshot, flush/upload intervals, HTTP 201, commit, exact Count, upload-on-quit");
        }
    }

    private static void IndependentPersistenceAndShutdown(string directory)
    {
        using (var server = new Collector())
        {
            server.DelayMilliseconds = 2000;
            var options = Options(directory, server.Url);
            options.RequestTimeoutMilliseconds = 10000;
            options.UploadIntervalMilliseconds = 10;
            var client = new TelemetryClient(options);
            client.Info("network-blocked");
            Wait(() => !server.Requests.IsEmpty, "request in flight");
            client.Info("persist-during-request");
            client.Flush();
            var watch = Stopwatch.StartNew();
            Wait(() => Directory.GetFiles(directory, "body.jsonl", SearchOption.AllDirectories).Length >= 2, "independent persistence");
            Check(watch.ElapsedMilliseconds < 1000, "network does not block file worker");
            watch.Restart();
            var stoppedAtDeadline = client.Shutdown(150);
            Check(watch.ElapsedMilliseconds < 750, "bounded shutdown wait");
            Check(!stoppedAtDeadline, "unfinished shutdown reports false");
            var returnedAfter = watch.ElapsedMilliseconds;
            Wait(() => client.IsStopped, "aborted request worker exit");
            Check(Directory.GetDirectories(directory, "*.batch").Length + client.DeliveredBatchCount == 2, "deadline retains or acknowledges durable pending: " +
                string.Join(",", Directory.GetDirectories(directory)) + "; delivered=" + client.DeliveredBatchCount + "; " + client.LastError);
            Console.WriteLine("PASS: persistence during stalled HTTP; bounded shutdown returned false in " + returnedAfter +
                "ms, workers exited after " + watch.ElapsedMilliseconds + "ms; durable batches retained or acknowledged");
        }
    }

    private static string[] Lines(string body) => body.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
    private static void Stop(TelemetryClient client) { client.Dispose(); Wait(() => client.IsStopped, "worker shutdown"); }
    private static void Check(bool condition, string label) { if (!condition) throw new Exception(label); }
    private static void Wait(Func<bool> predicate, string label)
    {
        var watch = Stopwatch.StartNew();
        while (!predicate())
        {
            if (watch.ElapsedMilliseconds > 15000) throw new Exception("Timed out: " + label);
            Thread.Sleep(20);
        }
    }

    private sealed class Request
    {
        internal string Body, Project, Build, Session, Batch, ContentType, Path;
        internal bool Gzip;
    }

    private sealed class Collector : IDisposable
    {
        private readonly HttpListener listener = new HttpListener();
        private readonly Task task;
        internal readonly ConcurrentQueue<Request> Requests = new ConcurrentQueue<Request>();
        internal int DelayMilliseconds;
        internal string Url { get; }

        internal Collector(params int[] statuses)
        {
            var portProbe = new TcpListener(IPAddress.Loopback, 0);
            portProbe.Start();
            var port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
            portProbe.Stop();
            Url = "http://127.0.0.1:" + port + "/";
            listener.Prefixes.Add(Url);
            listener.Start();
            task = Task.Run(() =>
            {
                var index = 0;
                try
                {
                    while (listener.IsListening)
                    {
                        var context = listener.GetContext();
                        var request = context.Request;
                        var gzip = request.Headers["Content-Encoding"] == "gzip";
                        string body;
                        using (var stream = gzip ? (Stream)new GZipStream(request.InputStream, CompressionMode.Decompress) : request.InputStream)
                        using (var reader = new StreamReader(stream, Encoding.UTF8)) body = reader.ReadToEnd();
                        Requests.Enqueue(new Request { Body = body, Gzip = gzip, Project = request.Headers["X-Project-Id"],
                            Build = request.Headers["X-Build-Id"], Session = request.Headers["X-Session-Id"],
                            Batch = request.Headers["X-Batch-Id"], ContentType = request.ContentType, Path = request.Url.AbsolutePath });
                        if (DelayMilliseconds > 0) Thread.Sleep(DelayMilliseconds);
                        context.Response.StatusCode = index < statuses.Length ? statuses[index] : 200;
                        index++;
                        context.Response.ContentType = "application/json";
                        var response = Encoding.UTF8.GetBytes("{\"accepted\":true}");
                        context.Response.OutputStream.Write(response, 0, response.Length);
                        context.Response.Close();
                    }
                }
                catch (HttpListenerException) { }
                catch (ObjectDisposedException) { }
            });
        }

        public void Dispose() { listener.Close(); task.GetAwaiter().GetResult(); }
    }
}
