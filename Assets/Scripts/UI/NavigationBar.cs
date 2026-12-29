using System;
using System.Collections.Generic;
using AssetRepairTool.Core;
using UnityEngine.UIElements;

namespace AssetRepairTool.UI
{
    /// <summary>
    /// 左侧导航栏控制器：负责监听四个导航按钮的点击，并维护“当前选中”的视觉状态。
    /// 它不关心页面如何显示，只通过 ModuleClicked 事件通知主控制器。
    /// </summary>
    public sealed class NavigationBar
    {
        private readonly Dictionary<ModuleType, Button> _buttons = new Dictionary<ModuleType, Button>();

        /// <summary>用户点击某个导航入口时触发，参数为对应模块类型。</summary>
        public event Action<ModuleType> ModuleClicked;

        public NavigationBar(VisualElement sidebar)
        {
            Register(sidebar, ModuleType.Model3D, "nav-model");
            Register(sidebar, ModuleType.Audio, "nav-audio");
            Register(sidebar, ModuleType.Image, "nav-image");
            Register(sidebar, ModuleType.Skybox, "nav-skybox");
        }

        private void Register(VisualElement sidebar, ModuleType type, string buttonName)
        {
            if (sidebar == null)
            {
                UnityEngine.Debug.LogError("[NavigationBar] 未找到左侧导航容器。");
                return;
            }

            var button = sidebar.Q<Button>(buttonName);
            if (button == null)
            {
                UnityEngine.Debug.LogError($"[NavigationBar] 未找到导航按钮：{buttonName}");
                return;
            }

            _buttons[type] = button;
            button.clicked += () => ModuleClicked?.Invoke(type);
        }

        /// <summary>更新导航选中状态：选中的按钮添加高亮样式类，其余移除。</summary>
        public void SetSelected(ModuleType selected)
        {
            foreach (var pair in _buttons)
            {
                if (pair.Key == selected)
                {
                    pair.Value.AddToClassList("nav-item--selected");
                }
                else
                {
                    pair.Value.RemoveFromClassList("nav-item--selected");
                }
            }
        }
    }
}
