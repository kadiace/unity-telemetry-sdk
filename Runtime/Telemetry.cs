using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityTestHub.Telemetry
{
    public static class Telemetry
    {
        private static volatile TelemetryClient client;
        public static TelemetryClient Client => client;
        public static string SessionId => Client?.SessionId ?? "";
        public static void ClearSession() => Client?.ClearSession();
        public static string StartNewSession() => Client?.StartNewSession() ?? "";
        public static void SetSession(string sessionId) => Client?.SetSession(sessionId);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Reset()
        {
            Stop();
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void AutoStart()
        {
            var settings = Resources.Load<TelemetrySettings>("TelemetrySettings");
            if (settings != null && settings.autoStart) Start(settings);
        }

        public static void Start(TelemetrySettings settings)
        {
            if (Client != null) return;
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            if (!settings.telemetryEnabled) return;
#if UNITY_WEBGL && !UNITY_EDITOR
            throw new PlatformNotSupportedException("Telemetry requires threads and a writable filesystem; WebGL is unsupported.");
#else
            var baseUrl = Debug.isDebugBuild || Application.isEditor ? settings.developmentUrl : settings.releaseUrl;
            var buildRoot = Path.GetDirectoryName(Application.dataPath) ?? Application.persistentDataPath;
            var localFolder = string.IsNullOrWhiteSpace(settings.localLogFolderName) ? "TelemetryLogs" : settings.localLogFolderName.Trim();
            var localLogDir = settings.saveLocalLogFile ? Path.Combine(buildRoot, localFolder) : "";
            client = new TelemetryClient(new TelemetryOptions
            {
                Endpoint = (baseUrl ?? "").TrimEnd('/') + "/api/v1/logs/batches",
                ProjectId = settings.projectId, BuildId = ResolveBuildId(Application.buildGUID, settings.buildId, settings.commit),
                Version = string.IsNullOrEmpty(settings.versionOverride) ? Application.version : settings.versionOverride,
                Commit = settings.commit, MinimumLevel = settings.minimumLevel,
                FlushIntervalMilliseconds = settings.flushIntervalMilliseconds,
                UploadIntervalMilliseconds = settings.uploadIntervalMilliseconds,
                RetryPendingOnStartup = settings.retryPendingOnStartup, UploadOnQuit = settings.uploadOnQuit,
                ShutdownTimeoutMilliseconds = settings.shutdownTimeoutMilliseconds,
                DirectoryPath = Path.Combine(Application.persistentDataPath, "unity-telemetry", settings.projectId, Application.isEditor ? "editor" : "player"),
                SaveLocalLogFile = settings.saveLocalLogFile,
                LocalLogDirectoryPath = localLogDir,
                QueueCapacity = settings.queueCapacity, BatchSize = settings.batchSize,
                MaxEventBytes = settings.maxEventBytes, MaxDiskBytes = (long)settings.maxDiskMegabytes * 1024 * 1024,
                RequestTimeoutMilliseconds = checked(settings.requestTimeoutSeconds * 1000), Gzip = settings.gzip
            });
            Client.SetScene(SceneManager.GetActiveScene().name);
            SceneManager.activeSceneChanged += SceneChanged;
            Application.quitting += Stop;
            if (settings.captureUnityLogs) Application.logMessageReceivedThreaded += OnLog;
#endif
        }

        public static bool Event(string name, string dataJson = "", string category = "custom")
            => Client?.Event(name, dataJson, category) ?? false;

        public static bool Event(string name, object data, string category = "custom")
        {
            if (Client == null || data == null || data is UnityEngine.Object || data is IEnumerable) return false;
            var type = data.GetType();
            if (type.IsPrimitive || type.IsEnum || !ValidDto(data, new List<object>())) return false;
            return Client.Event(name, JsonUtility.ToJson(data), category);
        }

        private static bool ValidDto(object value, List<object> ancestors)
        {
            if (value == null) return true;
            if (value is UnityEngine.Object || value is IDictionary || value is Delegate) return false;
            if (value is double number) return !double.IsNaN(number) && !double.IsInfinity(number);
            if (value is float single) return !float.IsNaN(single) && !float.IsInfinity(single);
            var type = value.GetType();
            if (type.IsPrimitive || type.IsEnum || value is string) return true;
            if (ancestors.Count >= 32) return false;
            foreach (var ancestor in ancestors) if (ReferenceEquals(ancestor, value)) return false;
            ancestors.Add(value);
            try
            {
                if (value is IEnumerable items)
                {
                    if (!type.IsArray && (!type.IsGenericType || type.GetGenericTypeDefinition() != typeof(List<>))) return false;
                    foreach (var item in items) if (!ValidDto(item, ancestors)) return false;
                    return true;
                }
                if (!Attribute.IsDefined(type, typeof(SerializableAttribute)) || type.Namespace == "System") return false;
                for (var current = type; current != null; current = current.BaseType)
                    foreach (var field in current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        if (field.IsInitOnly || field.IsNotSerialized ||
                            (!field.IsPublic && !Attribute.IsDefined(field, typeof(SerializeField)))) continue;
                        if (!ValidDto(field.GetValue(value), ancestors)) return false;
                    }
                return true;
            }
            finally { ancestors.RemoveAt(ancestors.Count - 1); }
        }

        public static bool Info(string category, string message) => Client?.Info(message, category) ?? false;
        public static bool Warning(string category, string message) => Client?.Warning(message, category) ?? false;
        public static bool Error(string category, string message, string stackTrace = "") => Client?.Error(message, category, stackTrace) ?? false;
        public static bool Count(string name, long value = 1, string category = "metrics") => Client?.Count(name, value, category) ?? false;
        public static bool Measure(string name, double value, string unit = "", string category = "metrics") => Client?.Measure(name, value, unit, category) ?? false;
        public static void Flush() => Client?.Flush();
        public static void Upload() => Client?.Upload();

        public static string ResolveBuildId(string buildGuid, string fallback, string commit = "")
        {
            if (!string.IsNullOrWhiteSpace(buildGuid) && buildGuid.Replace("-", "").Trim('0').Length != 0) return buildGuid;
            if (!string.IsNullOrWhiteSpace(fallback)) return fallback;
            if (!string.IsNullOrWhiteSpace(commit)) return commit;
            return "editor";
        }

        public static bool Metric(string name, double value, string unit = "", string category = "metrics")
            => Client?.Metric(name, value, unit, category) ?? false;

        public static void Stop()
        {
            Application.logMessageReceivedThreaded -= OnLog;
            Application.quitting -= Stop;
            SceneManager.activeSceneChanged -= SceneChanged;
            var previousClient = Client;
            client = null;
            previousClient?.Shutdown();
        }

        private static void SceneChanged(Scene previous, Scene current) => Client?.SetScene(current.name);

        private static void OnLog(string message, string stack, LogType type)
        {
            var level = type == LogType.Warning ? "warning" : type == LogType.Log ? "info" : "error";
            Client?.Log(message, level, "unity", stack);
        }
    }
}
