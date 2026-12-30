using System.Collections.Generic;
using AssetRepairTool.Core;
using AssetRepairTool.Import;
using AssetRepairTool.Images;
using AssetRepairTool.Logging;
using AssetRepairTool.Model;
using AssetRepairTool.Modules;
using AssetRepairTool.Platform;
using AssetRepairTool.Recheck;
using AssetRepairTool.Services;
using UnityEngine;
using UnityEngine.UIElements;

namespace AssetRepairTool.UI
{
    /// <summary>
    /// 主界面控制器：整个界面的入口（挂在 Main.unity 的 AssetRepairApp 对象上）。
    /// 职责：创建日志服务、初始化导航/菜单/日志面板、实例化四个模块页面并负责页面切换。
    /// 各子视图与模块的细节都不在这里实现，保持职责单一。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class MainViewController : MonoBehaviour
    {
        [Header("界面资源（由编辑器脚本自动绑定）")]
        [SerializeField] private UIDocument _uiDocument;
        [SerializeField] private VisualTreeAsset _modelPageTemplate;
        [SerializeField] private VisualTreeAsset _audioPageTemplate;
        [SerializeField] private VisualTreeAsset _imagePageTemplate;
        [SerializeField] private VisualTreeAsset _skyboxPageTemplate;

        private readonly Dictionary<ModuleType, ModulePageController> _pages =
            new Dictionary<ModuleType, ModulePageController>();

        private LoggingService _logging;
        private AssetImportService _assetService;
        private AssetTaskGate _taskGate;
        private ModelInspectionService _modelInspectionService;
        private ModelRepairService _modelRepairService;
        private ImageRepairService _imageRepairService;
        private AudioRepairService _audioRepairService;
        private SkyboxRepairService _skyboxRepairService;
        private IFileSavePicker _fileSavePicker;
        private IFileRecheckService _recheckService;
        private NavigationBar _navigation;
        private LogPanelView _logPanel;
        private TopMenuBar _topMenuBar;
        private VisualElement _workspaceHost;
        private ModulePageController _currentPage;
        private bool _initialized;

        /// <summary>日志服务，供后续扩展模块（如真实导入流程）写入操作日志。</summary>
        public LoggingService Logging => _logging;

        /// <summary>
        /// 由编辑器配置脚本调用，为控制器绑定界面与四个模块的 UXML 模板。
        /// 这样场景生成脚本无需依赖私有字段名。
        /// </summary>
        public void ConfigureReferences(
            UIDocument uiDocument,
            VisualTreeAsset modelPageTemplate,
            VisualTreeAsset audioPageTemplate,
            VisualTreeAsset imagePageTemplate,
            VisualTreeAsset skyboxPageTemplate)
        {
            _uiDocument = uiDocument;
            _modelPageTemplate = modelPageTemplate;
            _audioPageTemplate = audioPageTemplate;
            _imagePageTemplate = imagePageTemplate;
            _skyboxPageTemplate = skyboxPageTemplate;
        }

        private void Awake()
        {
            if (_uiDocument == null)
            {
                _uiDocument = GetComponent<UIDocument>();
            }
        }

        private void Start()
        {
            Initialize();

            // 独立构建可选冒烟测试：仅在命令行显式带 -art-smoke-test 时执行，正常启动不受影响。
            if (RuntimeSmokeTest.TryRun())
            {
                Application.Quit(RuntimeSmokeTest.LastFailedCount == 0 ? 0 : 1);
            }
        }

        private void Initialize()
        {
            if (_initialized)
            {
                return;
            }

            if (_uiDocument == null || _uiDocument.rootVisualElement == null)
            {
                Debug.LogError("[MainViewController] 缺少 UIDocument 或界面尚未加载，无法初始化主界面。");
                return;
            }

            VisualElement root = _uiDocument.rootVisualElement;

            // 1. 数据层：日志服务、素材导入服务（平台文件选择器 + 四类真实读取器）
            //    与统一任务前文件状态复检门禁，都不依赖界面元素。
            _logging = new LoggingService();
            _assetService = new AssetImportService(
                _logging,
                FilePickerFactory.Create(),
                AssetInfoReaderRegistry.CreateDefault());
            _recheckService = new AssetFileRecheckService();
            _taskGate = new AssetTaskGate(_logging, _recheckService);

            // 模型域组合根：创建编解码器注册表并注册当前唯一已实现的 OBJ 编解码器（只读检测/写入由编解码器自行声明）。
            var modelCodecRegistry = new ModelCodecRegistry();
            modelCodecRegistry.Register(new ObjModelCodec());
            _modelInspectionService = new ModelInspectionService(
                _logging,
                _taskGate,
                _recheckService,
                modelCodecRegistry);

            // 修复服务：复用编解码器注册表与统一门禁，仅注册 OBJ 第一批规则（删除未使用顶点/UV/法线）。
            _modelRepairService = new ModelRepairService(
                _logging,
                _taskGate,
                _recheckService,
                modelCodecRegistry,
                ModelRepairRuleRegistry.CreateDefault());
            // 图片模块组合根：与模型模块共用统一门禁、复检与保存对话框，注册 3 条安全的结构修复规则。
            // 天空盒标准化另存复用同一份图片规则注册表，避免两套规则行为不一致。
            var imageRules = ImageRepairRuleRegistry.CreateDefault();
            _imageRepairService = new ImageRepairService(
                _logging,
                _taskGate,
                _recheckService,
                imageRules);
            // 音频模块组合根：WAV 结构检测 + 长度字段修复，共用同一门禁/复检/日志。
            _audioRepairService = new AudioRepairService(_logging, _taskGate, _recheckService);
            _skyboxRepairService = new SkyboxRepairService(_logging, _taskGate, _recheckService, imageRules);
            _fileSavePicker = FilePickerFactory.CreateSavePicker();

            // 2. 日志面板：订阅日志服务事件，负责日志的显示、滚动和清空。
            var logPanelElement = root.Q<VisualElement>("log-panel");
            if (logPanelElement == null)
            {
                Debug.LogError("[MainViewController] Main.uxml 中缺少 log-panel 节点。");
                return;
            }

            _logPanel = new LogPanelView(logPanelElement, _logging);

            // 3. 顶部菜单栏。
            _topMenuBar = new TopMenuBar(root, _logging, ToggleLogPanel);

            // 4. 左侧导航栏。
            var sidebar = root.Q<VisualElement>("sidebar");
            _navigation = new NavigationBar(sidebar);
            _navigation.ModuleClicked += ShowModule;

            // 5. 工作区与四个模块页面。
            _workspaceHost = root.Q<VisualElement>("workspace-host");
            if (_workspaceHost == null)
            {
                Debug.LogError("[MainViewController] Main.uxml 中缺少 workspace-host 节点。");
                return;
            }

            CreatePages();
            foreach (var page in _pages.Values)
            {
                page.Root.style.display = DisplayStyle.None;
                _workspaceHost.Add(page.Root);
                page.Initialize();
            }

            _initialized = true;

            // 6. 启动日志与默认页面：先记录启动成功，再进入默认的 3D 模型模块。
            _logging.Add("系统", $"软件启动成功 · {AppInfo.ProductName} {AppInfo.Version}", LogResult.Success);
            ShowModule(ModuleType.Model3D);
        }

        private void CreatePages()
        {
            RegisterPage(new ModelPageController(
                _modelPageTemplate,
                _logging,
                _assetService,
                _taskGate,
                _modelInspectionService,
                _modelRepairService,
                _fileSavePicker,
                _recheckService));
            RegisterPage(new AudioPageController(_audioPageTemplate, _logging, _assetService, _taskGate,
                _audioRepairService, _fileSavePicker, _recheckService));
            RegisterPage(new ImagePageController(_imagePageTemplate, _logging, _assetService, _taskGate,
                _imageRepairService, _fileSavePicker, _recheckService));
            RegisterPage(new SkyboxPageController(_skyboxPageTemplate, _logging, _assetService, _taskGate,
                _skyboxRepairService, _fileSavePicker));
        }

        private void RegisterPage(ModulePageController page)
        {
            if (page.Root == null)
            {
                Debug.LogError($"[MainViewController] 模块 {page.ModuleType} 的页面模板未绑定，无法创建页面。");
                return;
            }

            _pages[page.ModuleType] = page;
        }

        /// <summary>切换到指定模块页面，并记录一条导航日志。</summary>
        public void ShowModule(ModuleType moduleType)
        {
            if (!_pages.TryGetValue(moduleType, out var page))
            {
                Debug.LogError($"[MainViewController] 未注册模块页面：{moduleType}");
                return;
            }

            // 重复点击当前模块时不重复切换，也不重复写日志。
            if (_currentPage == page)
            {
                return;
            }

            if (_currentPage != null)
            {
                _currentPage.OnDeactivated();
                _currentPage.Root.style.display = DisplayStyle.None;
            }

            _currentPage = page;
            page.Root.style.display = DisplayStyle.Flex;
            _navigation.SetSelected(moduleType);
            page.OnActivated();

            // 以数字或字母开头的模块名（如 “3D 模型”）与“已进入”之间保留一个空格。
            string separator = IsAsciiAlphanumericStart(page.ModuleName) ? " " : string.Empty;
            _logging.Add("导航", $"已进入{separator}{page.ModuleName}模块", LogResult.Success);
        }

        private static bool IsAsciiAlphanumericStart(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            char first = text[0];
            return first < 128 && char.IsLetterOrDigit(first);
        }

        private bool ToggleLogPanel()
        {
            return _logPanel != null && _logPanel.ToggleVisible();
        }

        private void OnDestroy()
        {
            if (_navigation != null)
            {
                _navigation.ModuleClicked -= ShowModule;
            }

            // 先释放各页面资源（图片页会销毁预览纹理），再释放服务与日志面板。
            foreach (var page in _pages.Values)
            {
                page.Dispose();
            }

            _pages.Clear();

            if (_assetService != null)
            {
                _assetService.Dispose();
                _assetService = null;
            }

            if (_logPanel != null)
            {
                _logPanel.Dispose();
                _logPanel = null;
            }
        }
    }
}
