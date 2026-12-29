using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Text;
using AssetRepairTool.Platform;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace AssetRepairTool.Diagnostics
{
    /// <summary>
    /// 第一步技术验证用的独立探针（仅放在 FilePickerProbe 场景，不参与正式主界面）：
    /// 验证 Windows IFileOpenDialog 的单选、多选、取消、中文路径与独立构建运行。
    /// 自动化模式通过环境变量驱动：
    ///   FILEPICKER_PROBE_MODE = single | multi | cancel | interactive
    ///   FILEPICKER_PROBE_DIR  = 初始目录（可选）
    ///   FILEPICKER_PROBE_FILTER = 分号分隔通配符（可选）
    ///   FILEPICKER_PROBE_OUT  = 结果 JSON 输出路径（可选）
    /// </summary>
    public sealed class FilePickerProbeRunner : MonoBehaviour
    {
        [Serializable]
        private sealed class ProbeResult
        {
            public string mode;
            public bool allowMultiple;
            public string title;
            public string initialDirectory;
            public string pickerType;
            public string status;
            public int hresult;
            public int count;
            public string[] paths;
            public bool[] exists;
            public string errorMessage;
            public string diagnostics;
            public long durationMs;
            public string unityVersion;
            public string platform;
            public bool isEditor;
            public bool isPlaying;
        }

        private IFilePicker _picker;
        private string _lastJson = "(no result yet)";

        private void Awake()
        {
            _picker = FilePickerFactory.Create();
        }

        private void Start()
        {
            string mode = Environment.GetEnvironmentVariable("FILEPICKER_PROBE_MODE");
            if (string.IsNullOrEmpty(mode))
            {
                mode = "interactive";
            }

            if (!string.Equals(mode, "interactive", StringComparison.OrdinalIgnoreCase))
            {
                StartCoroutine(RunAutomated(mode.ToLowerInvariant()));
            }
        }

        private IEnumerator RunAutomated(string mode)
        {
            // 等待场景与窗口稳定后再弹出模态对话框。
            yield return new WaitForSecondsRealtime(0.8f);

            bool multi = mode == "multi";
            string title = "FilePicker Probe - " + (mode == "cancel" ? "Cancel" : (multi ? "Multi" : "Single"));
            FilePickerRequest request = BuildRequest(title, multi);

            ProbeResult result = ExecutePick(mode, request);
            string compactJson = JsonUtility.ToJson(result);
            Debug.Log("[FILEPICKER_PROBE] " + compactJson);

            string outPath = Environment.GetEnvironmentVariable("FILEPICKER_PROBE_OUT");
            if (!string.IsNullOrEmpty(outPath))
            {
                try
                {
                    string directory = Path.GetDirectoryName(outPath);
                    if (!string.IsNullOrEmpty(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }

                    File.WriteAllText(outPath, JsonUtility.ToJson(result, true), new UTF8Encoding(false));
                }
                catch (Exception ex)
                {
                    Debug.LogError("[FILEPICKER_PROBE] 写入结果文件失败：" + ex.Message);
                }
            }

            // 留出时间让日志刷新，然后自动结束：Editor 中停止 Play Mode，独立构建中退出。
            yield return new WaitForSecondsRealtime(1.0f);
#if UNITY_EDITOR
            UnityEditor.EditorApplication.isPlaying = false;
#else
            Application.Quit();
#endif
        }

        private FilePickerRequest BuildRequest(string title, bool allowMultiple)
        {
            var request = new FilePickerRequest
            {
                Title = title,
                AllowMultiple = allowMultiple,
                InitialDirectory = Environment.GetEnvironmentVariable("FILEPICKER_PROBE_DIR")
            };

            string filterEnv = Environment.GetEnvironmentVariable("FILEPICKER_PROBE_FILTER");
            if (!string.IsNullOrWhiteSpace(filterEnv))
            {
                string[] rawPatterns = filterEnv.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                var patterns = new System.Collections.Generic.List<string>();
                foreach (string raw in rawPatterns)
                {
                    string pattern = raw.Trim();
                    if (pattern.Length > 0)
                    {
                        patterns.Add(pattern);
                    }
                }

                if (patterns.Count > 0)
                {
                    request.Filters.Add(new FileFilter("Probe Files (" + string.Join(";", patterns) + ")", patterns.ToArray()));
                }
            }

            request.Filters.Add(new FileFilter("All Files (*.*)", "*.*"));
            return request;
        }

        private ProbeResult ExecutePick(string mode, FilePickerRequest request)
        {
            var watch = Stopwatch.StartNew();
            FilePickResult pickResult = null;
            string exceptionMessage = null;

            try
            {
                pickResult = _picker.PickFiles(request);
            }
            catch (Exception ex)
            {
                // WindowsFilePicker 自身应吞掉所有异常；这里仅作为探针的最后一道防线。
                exceptionMessage = ex.GetType().Name + ": " + ex.Message;
            }

            watch.Stop();

            string[] paths = pickResult?.Paths ?? Array.Empty<string>();
            bool[] exists = new bool[paths.Length];
            for (int i = 0; i < paths.Length; i++)
            {
                exists[i] = File.Exists(paths[i]);
            }

            var result = new ProbeResult
            {
                mode = mode,
                allowMultiple = request.AllowMultiple,
                title = request.Title,
                initialDirectory = request.InitialDirectory ?? string.Empty,
                pickerType = _picker.GetType().Name,
                status = pickResult != null ? pickResult.Status.ToString() : "Exception",
                hresult = pickResult?.HResult ?? 0,
                count = paths.Length,
                paths = paths,
                exists = exists,
                errorMessage = exceptionMessage ?? pickResult?.ErrorMessage ?? string.Empty,
                diagnostics = pickResult?.Diagnostics ?? string.Empty,
                durationMs = watch.ElapsedMilliseconds,
                unityVersion = Application.unityVersion,
                platform = Application.platform.ToString(),
                isEditor = Application.isEditor,
                isPlaying = Application.isPlaying
            };

            _lastJson = JsonUtility.ToJson(result, true);
            return result;
        }

        private void RunInteractive(bool allowMultiple)
        {
            string title = "FilePicker Probe - " + (allowMultiple ? "Multi" : "Single");
            FilePickerRequest request = BuildRequest(title, allowMultiple);
            ProbeResult result = ExecutePick(allowMultiple ? "multi" : "single", request);
            Debug.Log("[FILEPICKER_PROBE] " + JsonUtility.ToJson(result));
        }

        private void OnGUI()
        {
            GUI.skin.label.fontSize = 16;
            GUI.skin.button.fontSize = 15;

            GUILayout.BeginArea(new Rect(32, 32, Screen.width - 64, Screen.height - 64));
            GUILayout.Label("Windows IFileOpenDialog Probe (Step 1)");
            GUILayout.Space(8);
            GUILayout.Label("Picker: " + (_picker != null ? _picker.GetType().Name : "(null)") + "   Unity " + Application.unityVersion);

            GUILayout.Space(10);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Open Single File", GUILayout.Width(220), GUILayout.Height(40)))
            {
                RunInteractive(false);
            }

            if (GUILayout.Button("Open Multiple Files", GUILayout.Width(220), GUILayout.Height(40)))
            {
                RunInteractive(true);
            }

            GUILayout.EndHorizontal();

            GUILayout.Space(10);
            GUILayout.Label("Last result:");
            GUILayout.TextArea(_lastJson, GUILayout.ExpandHeight(true));
            GUILayout.EndArea();
        }
    }
}
