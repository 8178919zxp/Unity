using System;
using System.IO;
using AssetRepairTool.UI;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UIElements;

namespace AssetRepairTool.EditorTools
{
    /// <summary>
    /// 编辑器辅助工具：生成运行时主题、PanelSettings、Main 场景，并提供 Windows x64 构建入口。
    /// 这些操作只在编辑器/CI 中使用，不会进入运行时构建。
    /// </summary>
    public static class ProjectSetup
    {
        private const string ThemePath = "Assets/UI Toolkit/UnityDefaultRuntimeTheme.tss";
        private const string PanelSettingsPath = "Assets/UI/PanelSettings.asset";
        private const string MainScenePath = "Assets/Scenes/Main.unity";
        private const string MainUxmlPath = "Assets/UI/UXML/Main.uxml";
        private const string ModelUxmlPath = "Assets/UI/UXML/Modules/ModelPage.uxml";
        private const string AudioUxmlPath = "Assets/UI/UXML/Modules/AudioPage.uxml";
        private const string ImageUxmlPath = "Assets/UI/UXML/Modules/ImagePage.uxml";
        private const string SkyboxUxmlPath = "Assets/UI/UXML/Modules/SkyboxPage.uxml";
        private const string BuildOutputPath = "Build/AssetRepairTool.exe";

        /// <summary>批处理入口：生成所有配置并创建 Main 场景。</summary>
        public static void SetupScene()
        {
            ConfigurePlayerSettings();
            ThemeStyleSheet theme = EnsureRuntimeTheme();
            PanelSettings panelSettings = EnsurePanelSettings(theme);
            CreateMainScene(panelSettings);
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Debug.Log("[ProjectSetup] 场景与 UI 资源配置完成。");
        }

        /// <summary>批处理入口：配置并构建 Windows x64 独立程序。</summary>
        public static void BuildWindows()
        {
            if (!File.Exists(MainScenePath))
            {
                throw new InvalidOperationException("未找到 Main.unity，请先调用 SetupScene。");
            }

            var options = new BuildPlayerOptions
            {
                scenes = new[] { MainScenePath },
                locationPathName = BuildOutputPath,
                target = BuildTarget.StandaloneWindows64,
                options = BuildOptions.None
            };

            BuildReport report = BuildPipeline.BuildPlayer(options);
            BuildSummary summary = report.summary;
            Debug.Log($"[ProjectSetup] 构建结果={summary.result}，大小={summary.totalSize} 字节，错误={summary.totalErrors}，耗时={summary.totalTime}");

            if (summary.result != BuildResult.Succeeded)
            {
                throw new Exception($"Windows x64 构建失败：{summary.result}");
            }
        }

        /// <summary>批处理入口：配置场景后立即构建，适合一条命令完成阶段验证。</summary>
        public static void SetupAndBuild()
        {
            SetupScene();
            BuildWindows();
        }

        /// <summary>编辑器辅助入口：打开 Main 场景并进入 Play Mode，用于验证编辑器内运行效果。</summary>
        public static void OpenMainSceneAndPlay()
        {
            EditorSceneManager.OpenScene(MainScenePath, OpenSceneMode.Single);
            EditorApplication.isPlaying = true;
            Debug.Log("[ProjectSetup] 已打开 Main.unity 并请求进入 Play Mode。");
        }

        private static void ConfigurePlayerSettings()
        {
            PlayerSettings.productName = "素材修复工具";
            PlayerSettings.companyName = "Asset Repair Tool";
            PlayerSettings.defaultScreenWidth = 1600;
            PlayerSettings.defaultScreenHeight = 900;
            PlayerSettings.fullScreenMode = FullScreenMode.Windowed;
            PlayerSettings.resizableWindow = true;
            PlayerSettings.runInBackground = true;
            PlayerSettings.usePlayerLog = true;
        }

        private static ThemeStyleSheet EnsureRuntimeTheme()
        {
            Directory.CreateDirectory("Assets/UI Toolkit");

            // 如果工程里还没有默认运行时主题，就写入 Unity 官方的主题入口内容。
            if (!File.Exists(ThemePath))
            {
                File.WriteAllText(ThemePath, "@import url(\"unity-theme://default\");\n\nVisualElement {}\n");
                AssetDatabase.Refresh();
            }

            AssetDatabase.ImportAsset(ThemePath, ImportAssetOptions.ForceUpdate);
            var theme = AssetDatabase.LoadAssetAtPath<ThemeStyleSheet>(ThemePath);
            if (theme == null)
            {
                throw new InvalidOperationException($"无法加载运行时主题：{ThemePath}");
            }

            return theme;
        }

        private static PanelSettings EnsurePanelSettings(ThemeStyleSheet theme)
        {
            Directory.CreateDirectory("Assets/UI");

            PanelSettings panelSettings = AssetDatabase.LoadAssetAtPath<PanelSettings>(PanelSettingsPath);
            if (panelSettings == null)
            {
                panelSettings = ScriptableObject.CreateInstance<PanelSettings>();
                AssetDatabase.CreateAsset(panelSettings, PanelSettingsPath);
            }

            panelSettings.themeStyleSheet = theme;
            // 以 1600×900 为设计基准，随窗口等比缩放，保证 1280×720 / 1920×1080 下布局稳定。
            panelSettings.scaleMode = PanelScaleMode.ScaleWithScreenSize;
            panelSettings.referenceResolution = new Vector2Int(1600, 900);
            panelSettings.screenMatchMode = PanelScreenMatchMode.MatchWidthOrHeight;
            panelSettings.match = 0.5f;

            EditorUtility.SetDirty(panelSettings);
            return panelSettings;
        }

        private static void CreateMainScene(PanelSettings panelSettings)
        {
            VisualTreeAsset mainUxml = LoadRequired<VisualTreeAsset>(MainUxmlPath);
            VisualTreeAsset modelUxml = LoadRequired<VisualTreeAsset>(ModelUxmlPath);
            VisualTreeAsset audioUxml = LoadRequired<VisualTreeAsset>(AudioUxmlPath);
            VisualTreeAsset imageUxml = LoadRequired<VisualTreeAsset>(ImageUxmlPath);
            VisualTreeAsset skyboxUxml = LoadRequired<VisualTreeAsset>(SkyboxUxmlPath);

            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            // 仅用于提供深色背景，避免 Game 视图出现“No cameras rendering”；不渲染任何 3D 内容。
            var cameraObject = new GameObject("UI Background Camera");
            var camera = cameraObject.AddComponent<Camera>();
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color32(20, 23, 27, 255);
            camera.cullingMask = 0;
            camera.orthographic = true;
            camera.depth = -10f;
            camera.allowHDR = false;
            camera.allowMSAA = false;

            var appObject = new GameObject("AssetRepairApp");
            var uiDocument = appObject.AddComponent<UIDocument>();
            uiDocument.panelSettings = panelSettings;
            uiDocument.visualTreeAsset = mainUxml;

            var controller = appObject.AddComponent<MainViewController>();
            controller.ConfigureReferences(uiDocument, modelUxml, audioUxml, imageUxml, skyboxUxml);
            EditorUtility.SetDirty(controller);
            EditorSceneManager.MarkSceneDirty(scene);

            Directory.CreateDirectory("Assets/Scenes");
            if (!EditorSceneManager.SaveScene(scene, MainScenePath))
            {
                throw new InvalidOperationException($"保存场景失败：{MainScenePath}");
            }

            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(MainScenePath, true) };
            AssetDatabase.SaveAssets();
            Debug.Log("[ProjectSetup] Main.unity 已创建并写入 Build Settings。");
        }

        private static T LoadRequired<T>(string assetPath) where T : UnityEngine.Object
        {
            T asset = AssetDatabase.LoadAssetAtPath<T>(assetPath);
            if (asset == null)
            {
                throw new InvalidOperationException($"缺少必需资源：{assetPath}");
            }

            return asset;
        }
    }
}
