using System;
using System.Collections.Generic;
using AssetRepairTool.Core;
using AssetRepairTool.Logging;
using UnityEngine;
using UnityEngine.UIElements;

namespace AssetRepairTool.UI
{
    /// <summary>
    /// 顶部菜单栏控制器：处理“文件 / 编辑 / 视图 / 工具 / 帮助”点击，并显示轻量下拉菜单。
    /// 菜单项只提供基础交互或占位提示，不承担真实业务逻辑。
    /// </summary>
    public sealed class TopMenuBar
    {
        private sealed class MenuItemModel
        {
            public string Label;
            public Action OnClick;
            public bool Enabled = true;
        }

        private readonly VisualElement _root;
        private readonly LoggingService _logging;
        private readonly VisualElement _dismissLayer;
        private readonly VisualElement _popup;
        private readonly Label _popupTitle;
        private readonly VisualElement _popupItems;
        private readonly Dictionary<string, Button> _triggers = new Dictionary<string, Button>();
        private readonly Dictionary<string, List<MenuItemModel>> _menus = new Dictionary<string, List<MenuItemModel>>();
        private string _openMenuName;

        public TopMenuBar(VisualElement root, LoggingService logging, Func<bool> toggleLogPanel)
        {
            _root = root;
            _logging = logging;

            _dismissLayer = root.Q<VisualElement>("menu-dismiss-layer");
            _popup = root.Q<VisualElement>("menu-popup");
            _popupTitle = root.Q<Label>("menu-popup-title");
            _popupItems = root.Q<VisualElement>("menu-popup-items");

            // 点击空白遮罩层时关闭菜单。
            _dismissLayer.RegisterCallback<PointerDownEvent>(_ => CloseMenu());

            RegisterTrigger(root, "menu-file", "文件");
            RegisterTrigger(root, "menu-edit", "编辑");
            RegisterTrigger(root, "menu-view", "视图");
            RegisterTrigger(root, "menu-tools", "工具");
            RegisterTrigger(root, "menu-help", "帮助");

            BuildMenus(toggleLogPanel);
        }

        private void RegisterTrigger(VisualElement root, string buttonName, string menuName)
        {
            var button = root.Q<Button>(buttonName);
            if (button == null)
            {
                Debug.LogError($"[TopMenuBar] 未找到菜单按钮：{buttonName}");
                return;
            }

            _triggers[menuName] = button;
            button.clicked += () => ToggleMenu(menuName, button);
        }

        private void BuildMenus(Func<bool> toggleLogPanel)
        {
            _menus["文件"] = new List<MenuItemModel>
            {
                new MenuItemModel
                {
                    Label = "导入素材（占位）",
                    OnClick = () => _logging.Add("文件", "「导入素材」为界面占位操作，请在左侧选择模块后使用页面内的导入按钮", LogResult.Placeholder)
                },
                new MenuItemModel
                {
                    Label = "新建任务（占位）",
                    OnClick = () => _logging.Add("文件", "「新建任务」为界面占位操作，当前版本未实现任务管理", LogResult.Placeholder)
                },
                new MenuItemModel
                {
                    Label = "退出程序",
                    OnClick = () =>
                    {
                        _logging.Add("文件", "正在退出素材修复工具", LogResult.Info);
                        Application.Quit();
                    }
                }
            };

            _menus["编辑"] = new List<MenuItemModel>
            {
                new MenuItemModel { Label = "撤销（暂不可用）", Enabled = false },
                new MenuItemModel { Label = "重做（暂不可用）", Enabled = false },
                new MenuItemModel
                {
                    Label = "清空操作日志",
                    OnClick = () => _logging.Clear()
                }
            };

            _menus["视图"] = new List<MenuItemModel>
            {
                new MenuItemModel
                {
                    Label = "显示 / 隐藏操作日志",
                    OnClick = () =>
                    {
                        bool visible = toggleLogPanel();
                        _logging.Add("视图", visible ? "已显示底部操作日志面板" : "已隐藏底部操作日志面板", LogResult.Info);
                    }
                },
                new MenuItemModel
                {
                    Label = "重置界面状态（占位）",
                    OnClick = () => _logging.Add("视图", "「重置界面状态」为界面占位操作，当前版本未实现布局自定义", LogResult.Placeholder)
                }
            };

            _menus["工具"] = new List<MenuItemModel>
            {
                new MenuItemModel
                {
                    Label = "检测运行环境",
                    OnClick = () =>
                    {
                        _logging.Add(
                            "系统",
                            $"Unity {Application.unityVersion} · {Application.platform} · 窗口 {Screen.width}×{Screen.height}",
                            LogResult.Success);
                    }
                },
                new MenuItemModel
                {
                    Label = "重新扫描素材（占位）",
                    OnClick = () => _logging.Add("工具", "「重新扫描素材」为界面占位操作，当前版本尚未接入素材解析", LogResult.Placeholder)
                }
            };

            _menus["帮助"] = new List<MenuItemModel>
            {
                new MenuItemModel
                {
                    Label = "关于素材修复工具",
                    OnClick = () => _logging.Add("帮助", $"{AppInfo.ProductName} {AppInfo.Version} · {AppInfo.PhaseLabel} · 本地离线桌面软件", LogResult.Info)
                },
                new MenuItemModel
                {
                    Label = "使用说明（占位）",
                    OnClick = () => _logging.Add("帮助", "「使用说明」为界面占位内容，后续版本将提供完整文档", LogResult.Placeholder)
                }
            };
        }

        private void ToggleMenu(string menuName, Button trigger)
        {
            if (_openMenuName == menuName)
            {
                CloseMenu();
                return;
            }

            OpenMenu(menuName, trigger);
        }

        private void OpenMenu(string menuName, Button trigger)
        {
            if (!_menus.TryGetValue(menuName, out var items))
            {
                return;
            }

            _openMenuName = menuName;
            _popupTitle.text = menuName;
            _popupItems.Clear();

            foreach (var item in items)
            {
                var itemButton = new Button();
                itemButton.text = item.Label;
                itemButton.AddToClassList("menu-popup__item");

                if (!item.Enabled)
                {
                    itemButton.SetEnabled(false);
                }
                else
                {
                    var captured = item;
                    itemButton.clicked += () =>
                    {
                        CloseMenu();
                        captured.OnClick?.Invoke();
                    };
                }

                _popupItems.Add(itemButton);
            }

            // 把下拉菜单放到被点击按钮的正下方，并避免超出窗口右边界。
            Rect rootRect = _root.worldBound;
            Rect triggerRect = trigger.worldBound;
            const float popupWidth = 212f;
            float left = triggerRect.xMin - rootRect.xMin;
            float maxLeft = Mathf.Max(0f, rootRect.width - popupWidth - 8f);
            if (left > maxLeft)
            {
                left = maxLeft;
            }

            _popup.style.left = left;
            _popup.style.top = triggerRect.yMax - rootRect.yMin + 2f;

            _popup.RemoveFromClassList("hidden");
            _dismissLayer.RemoveFromClassList("hidden");
        }

        private void CloseMenu()
        {
            _openMenuName = null;
            _popup.AddToClassList("hidden");
            _dismissLayer.AddToClassList("hidden");
        }
    }
}
