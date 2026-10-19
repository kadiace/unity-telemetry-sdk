using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using UnityEditor;
using UnityEngine;
using UnityTestHub.Telemetry;

public static class TelemetrySmoke
{
    [Serializable] private sealed class EventData { public bool ok = true; public double number = 42; }
    [Serializable] private sealed class InvalidData { public UnityEngine.Object reference; }

    public static void RunLive()
    {
        var settings = ScriptableObject.CreateInstance<TelemetrySettings>();
        settings.projectId = "unity-live-" + Guid.NewGuid().ToString("N");
        settings.buildId = "unity-live-build";
        settings.developmentUrl = "http://127.0.0.1:8080";
        settings.uploadIntervalMilliseconds = 100;
        settings.flushIntervalMilliseconds = 100;
        settings.requestTimeoutSeconds = 3;
        var directory = Path.Combine(Application.persistentDataPath, "unity-telemetry", settings.projectId);
        Telemetry.Start(settings);
        var client = Telemetry.Client;
        try
        {
            var firstSession = Telemetry.SessionId;
            var thread = new Thread(() => Debug.Log("unity-live-threaded-log"));
            thread.Start();
            if (!thread.Join(5000) || !Telemetry.Event("unity.live", new EventData()))
                throw new Exception("Live Unity capture failed.");
            Telemetry.ClearSession();
            if (Telemetry.SessionId != "" || Telemetry.Event("unity.ignored", new EventData()))
                throw new Exception("Cleared session should ignore events.");
            var secondSession = Telemetry.StartNewSession();
            if (string.IsNullOrEmpty(secondSession) || secondSession == firstSession || !Telemetry.Event("unity.live.session2", new EventData()))
                throw new Exception("Second session capture failed.");
            Telemetry.Flush();
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (client.DeliveredBatchCount == 0 && DateTime.UtcNow < deadline) Thread.Sleep(50);
            Thread.Sleep(300);
            if (client.DeliveredBatchCount == 0) throw new Exception("Live Collector upload failed: " + client.LastError);
            var url1 = settings.developmentUrl + "/api/v1/sessions/" + firstSession + "/logs?project_id=" + settings.projectId;
            var req1 = (HttpWebRequest)WebRequest.Create(url1);
            req1.Timeout = 5000;
            using (var response = req1.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream()))
            {
                var body = reader.ReadToEnd();
                if (!body.Contains("unity-live-threaded-log") || !body.Contains("unity.live") || body.Contains("unity.ignored") || body.Contains("unity.live.session2"))
                    throw new Exception("Collector session 1 mismatch: " + body);
            }
            var url2 = settings.developmentUrl + "/api/v1/sessions/" + secondSession + "/logs?project_id=" + settings.projectId;
            var req2 = (HttpWebRequest)WebRequest.Create(url2);
            req2.Timeout = 5000;
            using (var response = req2.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream()))
            {
                var body = reader.ReadToEnd();
                if (!body.Contains("unity.live.session2") || body.Contains("unity.live\""))
                    throw new Exception("Collector session 2 mismatch: " + body);
            }
            Debug.Log("TELEMETRY_LIVE_PASS " + Application.unityVersion + " sessions=" + firstSession + "," + secondSession);
        }
        finally
        {
            Telemetry.Stop();
            UnityEngine.Object.DestroyImmediate(settings);
            if (client.IsStopped && Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    public static void Run()
    {
        var settings = ScriptableObject.CreateInstance<TelemetrySettings>();
        settings.projectId = "unity-smoke-" + Guid.NewGuid().ToString("N");
        settings.buildId = "editor";
        settings.developmentUrl = "http://127.0.0.1:1";
        settings.requestTimeoutSeconds = 1;
        settings.uploadOnQuit = false;
        settings.versionOverride = "smoke-version";
        settings.commit = "smoke-commit";
        var directory = Path.Combine(Application.persistentDataPath, "unity-telemetry", settings.projectId);
        Telemetry.Start(settings);
        var client = Telemetry.Client;
        try
        {
            var guid = Guid.NewGuid().ToString("N");
            if (Telemetry.ResolveBuildId(guid, "hardcoded", "commit") != guid ||
                Telemetry.ResolveBuildId("", "fallback", "commit") != "fallback" ||
                Telemetry.ResolveBuildId(new string('0', 32), "", "commit") != "commit")
                throw new Exception("Build GUID priority/fallback failed.");
            var thread = new Thread(() => Debug.Log("telemetry-threaded-smoke"));
            thread.Start();
            if (!thread.Join(5000)) throw new Exception("Log thread did not complete.");
            if (!Telemetry.Event("unity_smoke", new EventData()) || !Telemetry.Measure("smoke_value", 42, "count") ||
                !Telemetry.Count("smoke_count", 2) || !Telemetry.Info("smoke", "explicit-info") ||
                !Telemetry.Warning("smoke", "explicit-warning") || !Telemetry.Error("smoke", "explicit-error"))
                throw new Exception("Public event/metric enqueue failed.");
            if (Telemetry.Event("invalid", settings) || Telemetry.Event("invalid", new object()) ||
                Telemetry.Event("invalid", new Dictionary<string, int>()) || Telemetry.Event("invalid", new[] { 1, 2 }) ||
                Telemetry.Event("invalid", new InvalidData { reference = settings }) ||
                Telemetry.Event("invalid", new EventData { number = double.NaN }))
                throw new Exception("Invalid event DTO accepted.");
            Telemetry.Stop();
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!client.IsStopped && DateTime.UtcNow < deadline) Thread.Sleep(20);
            if (!client.IsStopped || client.DroppedCount != 0) throw new Exception("Worker shutdown failed: " + client.LastError);
            var body = "";
            foreach (var file in Directory.GetFiles(directory, "body.jsonl", SearchOption.AllDirectories)) body += File.ReadAllText(file);
            if (!body.Contains("telemetry-threaded-smoke") || !body.Contains("unity_smoke") || !body.Contains("smoke_value"))
                throw new Exception("Missing persisted Unity telemetry: " + client.LastError);
            var expectedBuild = Telemetry.ResolveBuildId(Application.buildGUID, settings.buildId, settings.commit);
            if (!body.Contains("\"build_id\":\"" + expectedBuild + "\"") || !body.Contains("\"version\":\"smoke-version\"") ||
                !body.Contains("\"commit\":\"smoke-commit\"") || !body.Contains("\"category\":\"smoke\"") ||
                !body.Contains("explicit-error") || !body.Contains("smoke_count"))
                throw new Exception("Missing facade/injected identity values.");
            File.WriteAllText("ValidationResults.json", "{\"success\":true,\"unity_version\":\"" + Application.unityVersion + "\",\"threaded_logs\":true,\"durable_jsonl\":true}");
            Debug.Log("TELEMETRY_SMOKE_PASS " + Application.unityVersion);
        }
        finally
        {
            Telemetry.Stop();
            UnityEngine.Object.DestroyImmediate(settings);
            if (client.IsStopped && Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }
}
