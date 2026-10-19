using System;
using System.Globalization;
using System.Text;

namespace UnityTestHub.Telemetry
{
    internal sealed class TelemetryRecord
    {
        internal long Sequence;
        internal DateTime Timestamp;
        internal string SessionId, Kind, Level, Category, Scene, EventName, Message, StackTrace, DataJson;

        internal string Serialize(TelemetryOptions options, string clientId)
        {
            var json = new StringBuilder(512);
            json.Append("{\"schema_version\":1,\"seq\":").Append(Sequence.ToString(CultureInfo.InvariantCulture));
            Field(json, "timestamp_utc", Timestamp.ToString("O", CultureInfo.InvariantCulture));
            Field(json, "project_id", options.ProjectId);
            Field(json, "version", options.Version);
            if (!string.IsNullOrEmpty(options.Commit)) Field(json, "commit", options.Commit);
            Field(json, "build_id", options.BuildId);
            Field(json, "client_id", clientId);
            Field(json, "session_id", SessionId);
            Field(json, "kind", Kind);
            Field(json, "level", Level);
            Field(json, "category", Category);
            Field(json, "scene", Scene);
            Field(json, "event_name", EventName);
            Field(json, "message", Message);
            Field(json, "stack_trace", StackTrace);
            Field(json, "data_json", DataJson);
            return json.Append('}').ToString();
        }

        internal static string Quote(string value)
        {
            var json = new StringBuilder();
            AppendString(json, value ?? "");
            return json.ToString();
        }

        private static void Field(StringBuilder json, string name, string value)
        {
            json.Append(",\"").Append(name).Append("\":");
            AppendString(json, value ?? "");
        }

        private static void AppendString(StringBuilder json, string value)
        {
            json.Append('"');
            foreach (var character in value)
            {
                switch (character)
                {
                    case '"': json.Append("\\\""); break;
                    case '\\': json.Append("\\\\"); break;
                    case '\n': json.Append("\\n"); break;
                    case '\r': json.Append("\\r"); break;
                    case '\t': json.Append("\\t"); break;
                    default:
                        if (character < 32 || char.IsSurrogate(character))
                            json.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                        else json.Append(character);
                        break;
                }
            }
            json.Append('"');
        }
    }
}
