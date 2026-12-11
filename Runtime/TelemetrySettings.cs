using UnityEngine;

namespace UnityTestHub.Telemetry
{
    [CreateAssetMenu(menuName = "Unity Test Hub/Telemetry Settings", fileName = "TelemetrySettings")]
    public sealed class TelemetrySettings : ScriptableObject
    {
        public bool autoStart = true;
        public string projectId = "my-project";
        public string buildId = "";
        public string versionOverride = "";
        public string commit = "";
        public string developmentUrl = "http://localhost:8080";
        public string releaseUrl = "";
        public bool captureUnityLogs = true;
        public bool saveLocalLogFile = true;
        public string localLogFolderName = "TelemetryLogs";
        public bool gzip = true;
        public bool telemetryEnabled = true;
        public TelemetryLevel minimumLevel = TelemetryLevel.Info;
        [Min(1)] public int flushIntervalMilliseconds = 100;
        [Min(1)] public int uploadIntervalMilliseconds = 5000;
        public bool retryPendingOnStartup = true;
        public bool uploadOnQuit = true;
        [Min(0)] public int shutdownTimeoutMilliseconds = 2000;
        [Min(1)] public int queueCapacity = 2048;
        [Range(1, 1024)] public int batchSize = 100;
        [Min(1024)] public int maxEventBytes = 65536;
        [Min(1)] public int maxDiskMegabytes = 32;
        [Min(1)] public int requestTimeoutSeconds = 10;
    }
}
