using System;
using System.IO;
using AssetRepairTool.Diagnostics;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace AssetRepairTool.EditorTools
{
    /// <summary>
    /// 第一步技术验证专用编辑器工具：创建独立的 FilePickerProbe 场景、构建探针独立程序、进入编辑器 Play Mode。
    /// 不会修改正式 Main 场景与构建配置。
    /// </summary>
    public static class FilePickerProbeSetup
    {
        public const string ProbeScenePath = "Assets/Scenes/FilePickerProbe.unity";
        public const string ProbeBuildPath = "Build/Probe/FilePickerProbe.exe";

        /// <summary>创建探针场景（仅包含 FilePickerProbeRunner 对象）。</summary>
        public static void CreateProbeScene()
        {
            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var probeObject = new GameObject("FilePickerProbe");
            probeObject.AddComponent<FilePickerProbeRunner>();

            Directory.CreateDirectory("Assets/Scenes");
            if (!EditorSceneManager.SaveScene(scene, ProbeScenePath))
            {
                throw new InvalidOperationException($"保存探针场景失败：{ProbeScenePath}");
            }

            AssetDatabase.SaveAssets();
            Debug.Log("[FilePickerProbeSetup] 探针场景已创建：" + ProbeScenePath);
        }

        public static void EnsureProbeScene()
        {
            if (!File.Exists(ProbeScenePath))
            {
                CreateProbeScene();
            }
        }

        /// <summary>批处理入口：构建 Windows x64 探针程序到 Build/Probe/FilePickerProbe.exe。</summary>
        public static void BuildProbeWindows()
        {
            EnsureProbeScene();

            var options = new BuildPlayerOptions
            {
                scenes = new[] { ProbeScenePath },
                locationPathName = ProbeBuildPath,
                target = BuildTarget.StandaloneWindows64,
                options = BuildOptions.None
            };

            BuildReport report = BuildPipeline.BuildPlayer(options);
            BuildSummary summary = report.summary;
            Debug.Log($"[FilePickerProbeSetup] 探针构建结果={summary.result}，大小={summary.totalSize} 字节，错误={summary.totalErrors}，耗时={summary.totalTime}");

            if (summary.result != BuildResult.Succeeded)
            {
                throw new Exception($"探针 Windows x64 构建失败：{summary.result}");
            }
        }

        /// <summary>编辑器入口：打开探针场景并进入 Play Mode（配合环境变量自动执行对话框测试）。</summary>
        public static void OpenProbeSceneAndPlay()
        {
            if (!File.Exists(ProbeScenePath))
            {
                CreateProbeScene();
            }

            EditorSceneManager.OpenScene(ProbeScenePath, OpenSceneMode.Single);
            EditorApplication.isPlaying = true;
            Debug.Log("[FilePickerProbeSetup] 已打开 FilePickerProbe 场景并请求进入 Play Mode。");
        }
    }
}
