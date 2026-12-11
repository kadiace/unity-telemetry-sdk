using System;

namespace UnityTestHub.Telemetry
{
    public enum TelemetryLevel { Info, Warning, Error }

    public sealed class TelemetryOptions
    {
        public string Endpoint;
        public string ProjectId;
        public string BuildId;
        public string Version;
        public string Commit;
        public string DirectoryPath;
        public bool SaveLocalLogFile = true;
        public string LocalLogDirectoryPath = "";
        public int QueueCapacity = 2048;
        public int BatchSize = 100;
        public int MaxEventBytes = 64 * 1024;
        public long MaxDiskBytes = 32 * 1024 * 1024;
        public int RequestTimeoutMilliseconds = 10000;
        public int RetryBaseMilliseconds = 1000;
        public int RetryMaxMilliseconds = 60000;
        public bool Gzip = true;
        public bool Enabled = true;
        public TelemetryLevel MinimumLevel = TelemetryLevel.Info;
        public int FlushIntervalMilliseconds = 100;
        public int UploadIntervalMilliseconds = 5000;
        public bool RetryPendingOnStartup = true;
        public bool UploadOnQuit = true;
        public int ShutdownTimeoutMilliseconds = 2000;

        internal TelemetryOptions Snapshot()
        {
            var result = (TelemetryOptions)MemberwiseClone();
            if (!Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri) ||
                (uri.Scheme != "http" && uri.Scheme != "https") || !string.IsNullOrEmpty(uri.UserInfo))
                throw new ArgumentException("Endpoint must be an absolute HTTP(S) URL without credentials.");
            ValidateId(ProjectId, "ProjectId");
            ValidateId(BuildId, "BuildId");
            if (string.IsNullOrWhiteSpace(Version) || Version.Length > 256)
                throw new ArgumentException("Version must be nonempty and at most 256 characters.");
            if (string.IsNullOrWhiteSpace(DirectoryPath)) throw new ArgumentException("DirectoryPath is required.");
            if (QueueCapacity < 1 || BatchSize < 1 || BatchSize > 1024 || MaxEventBytes < 1024 ||
                MaxDiskBytes < MaxEventBytes || RequestTimeoutMilliseconds < 1 || RetryBaseMilliseconds < 1 ||
                RetryMaxMilliseconds < RetryBaseMilliseconds || FlushIntervalMilliseconds < 1 ||
                UploadIntervalMilliseconds < 1 || ShutdownTimeoutMilliseconds < 0 ||
                MinimumLevel < TelemetryLevel.Info || MinimumLevel > TelemetryLevel.Error)
                throw new ArgumentException("Invalid telemetry capacity or timing settings.");
            return result;
        }

        private static void ValidateId(string value, string name)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 128) throw new ArgumentException(name + " is required (1-128 ASCII characters).");
            if (!IsAsciiLetterOrDigit(value[0])) throw new ArgumentException(name + " must start with an ASCII letter or digit.");
            foreach (var character in value)
                if (!(character >= 'a' && character <= 'z') && !(character >= 'A' && character <= 'Z') &&
                    !(character >= '0' && character <= '9') && character != '-' && character != '_' && character != '.')
                    throw new ArgumentException(name + " permits ASCII letters, digits, dot, underscore and hyphen.");
        }

        private static bool IsAsciiLetterOrDigit(char value) =>
            (value >= 'a' && value <= 'z') || (value >= 'A' && value <= 'Z') || (value >= '0' && value <= '9');
    }
}
