using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace UnityTestHub.Telemetry.Editor
{
    public static class TelemetrySettingsProvider
    {
        private const string SettingsPath = "Project/Unity Test Hub/Telemetry";
        private const string AssetPath = "Assets/Resources/TelemetrySettings.asset";
        private static bool showAdvanced;

        [MenuItem("Tools/Unity Test Hub/Telemetry Settings")]
        public static void OpenSettings()
        {
            SettingsService.OpenProjectSettings(SettingsPath);
        }

        [SettingsProvider]
        public static SettingsProvider CreateProvider()
        {
            return new SettingsProvider(SettingsPath, SettingsScope.Project)
            {
                label = "Telemetry",
                keywords = new[] { "telemetry", "collector", "server", "url", "endpoint", "logs" },
                guiHandler = _ => DrawGui()
            };
        }

        public static TelemetrySettings FindOrLoadSettings()
        {
            var settings = Resources.Load<TelemetrySettings>("TelemetrySettings");
            if (settings != null) return settings;
            return AssetDatabase.LoadAssetAtPath<TelemetrySettings>(AssetPath);
        }

        public static TelemetrySettings CreateSettingsAsset()
        {
            var directory = Path.GetDirectoryName(AssetPath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
                AssetDatabase.Refresh();
            }

            var settings = ScriptableObject.CreateInstance<TelemetrySettings>();
            AssetDatabase.CreateAsset(settings, AssetPath);
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            return settings;
        }

        private static void DrawGui()
        {
            var settings = FindOrLoadSettings();
            if (settings == null)
            {
                EditorGUILayout.HelpBox(
                    "Resources/TelemetrySettings.asset 파일이 없습니다. 생성하면 에디터에서 서버 주소와 텔레메트리 설정을 바로 편집할 수 있습니다.",
                    MessageType.Info);
                if (GUILayout.Button("Create TelemetrySettings Asset", GUILayout.Height(28)))
                {
                    settings = CreateSettingsAsset();
                    Selection.activeObject = settings;
                }
                return;
            }

            var serialized = new SerializedObject(settings);
            serialized.Update();

            EditorGUILayout.LabelField("Server Endpoints", EditorStyles.boldLabel);
            var devUrlProp = serialized.FindProperty("developmentUrl");
            var relUrlProp = serialized.FindProperty("releaseUrl");
            EditorGUILayout.PropertyField(devUrlProp, new GUIContent("Development URL", "Editor 및 Development Build에서 사용할 Collector 서버 주소"));
            DrawUrlValidation(devUrlProp.stringValue, required: true);
            EditorGUILayout.PropertyField(relUrlProp, new GUIContent("Release URL", "Release Build에서 사용할 Collector 서버 주소"));
            DrawUrlValidation(relUrlProp.stringValue, required: false);

            EditorGUILayout.Space(8);
            EditorGUILayout.LabelField("Identity & Capture", EditorStyles.boldLabel);
            EditorGUILayout.PropertyField(serialized.FindProperty("projectId"));
            EditorGUILayout.PropertyField(serialized.FindProperty("autoStart"));
            EditorGUILayout.PropertyField(serialized.FindProperty("telemetryEnabled"));
            EditorGUILayout.PropertyField(serialized.FindProperty("captureUnityLogs"));
            EditorGUILayout.PropertyField(serialized.FindProperty("saveLocalLogFile"), new GUIContent("Save Local Log File", "Collector로 전송하는 것과 동일한 NDJSON 로그 파일을 빌드 폴더 내부에 저장합니다."));
            EditorGUILayout.PropertyField(serialized.FindProperty("localLogFolderName"), new GUIContent("Local Log Folder", "빌드 폴더 내부에 생성할 로그 폴더 이름 (기본값: TelemetryLogs)"));
            EditorGUILayout.PropertyField(serialized.FindProperty("minimumLevel"));

            EditorGUILayout.Space(8);
            showAdvanced = EditorGUILayout.Foldout(showAdvanced, "Advanced Settings", true);
            if (showAdvanced)
            {
                EditorGUI.indentLevel++;
                DrawIfPresent(serialized, "buildId");
                DrawIfPresent(serialized, "versionOverride");
                DrawIfPresent(serialized, "commit");
                DrawIfPresent(serialized, "gzip");
                DrawIfPresent(serialized, "flushIntervalMilliseconds");
                DrawIfPresent(serialized, "uploadIntervalMilliseconds");
                DrawIfPresent(serialized, "retryPendingOnStartup");
                DrawIfPresent(serialized, "uploadOnQuit");
                DrawIfPresent(serialized, "shutdownTimeoutMilliseconds");
                DrawIfPresent(serialized, "queueCapacity");
                DrawIfPresent(serialized, "batchSize");
                DrawIfPresent(serialized, "maxEventBytes");
                DrawIfPresent(serialized, "maxDiskMegabytes");
                DrawIfPresent(serialized, "requestTimeoutSeconds");
                EditorGUI.indentLevel--;
            }

            if (serialized.ApplyModifiedProperties())
            {
                EditorUtility.SetDirty(settings);
                AssetDatabase.SaveAssets();
            }

            EditorGUILayout.Space(10);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Select Asset"))
                {
                    Selection.activeObject = settings;
                    EditorGUIUtility.PingObject(settings);
                }
            }
        }

        private static void DrawIfPresent(SerializedObject serialized, string propertyName)
        {
            var prop = serialized.FindProperty(propertyName);
            if (prop != null) EditorGUILayout.PropertyField(prop);
        }

        private static void DrawUrlValidation(string url, bool required)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                if (required)
                    EditorGUILayout.HelpBox("Development URL이 비어 있습니다. 예: http://127.0.0.1:8080", MessageType.Warning);
                return;
            }

            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                !string.IsNullOrEmpty(uri.UserInfo))
            {
                EditorGUILayout.HelpBox("유효한 http:// 또는 https:// 절대 URL을 입력하세요.", MessageType.Error);
            }
        }
    }
}
