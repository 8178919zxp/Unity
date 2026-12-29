using System;
using AssetRepairTool.Logging;
using UnityEngine.UIElements;

namespace AssetRepairTool.UI
{
    /// <summary>
    /// 底部日志面板视图：订阅 LoggingService 的事件，把日志渲染为表格行。
    /// 同时负责清空按钮、空状态提示、条目计数以及追加后自动滚动到底部。
    /// </summary>
    public sealed class LogPanelView : IDisposable
    {
        private readonly VisualElement _panel;
        private readonly ScrollView _scroll;
        private readonly VisualElement _rows;
        private readonly Label _emptyLabel;
        private readonly Label _countLabel;
        private readonly Button _clearButton;
        private readonly LoggingService _logging;
        private bool _visible = true;

        public LogPanelView(VisualElement panel, LoggingService logging)
        {
            _panel = panel;
            _logging = logging;

            _scroll = panel.Q<ScrollView>("log-scroll");
            _emptyLabel = panel.Q<Label>("log-empty");
            _countLabel = panel.Q<Label>("log-count");
            _clearButton = panel.Q<Button>("btn-clear-log");

            // 日志只纵向滚动，横向滚动条始终隐藏。
            _scroll.mode = ScrollViewMode.Vertical;
            _scroll.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            _scroll.verticalScrollerVisibility = ScrollerVisibility.Auto;

            // 在代码中创建日志行容器并加入 ScrollView 的内容容器，
            // 确保它位于滚动区域内，而不是被当成 ScrollView 的普通子节点。
            _rows = new VisualElement();
            _rows.AddToClassList("log-rows");
            _scroll.Add(_rows);

            _clearButton.clicked += OnClearClicked;

            _logging.EntryAdded += OnEntryAdded;
            _logging.EntryRemoved += OnEntryRemoved;
            _logging.Cleared += OnCleared;

            RefreshState();
        }

        /// <summary>当前日志面板是否可见。</summary>
        public bool IsVisible => _visible;

        /// <summary>显示或隐藏整个日志面板（供“视图”菜单调用）。</summary>
        public void SetVisible(bool visible)
        {
            _visible = visible;
            _panel.style.display = visible ? DisplayStyle.Flex : DisplayStyle.None;
        }

        /// <summary>切换日志面板显示状态，并返回切换后的可见性。</summary>
        public bool ToggleVisible()
        {
            SetVisible(!_visible);
            return _visible;
        }

        private void OnClearClicked()
        {
            // 清空动作只改变日志数据，界面由 Cleared 事件统一刷新。
            _logging.Clear();
        }

        private void OnEntryAdded(LogEntry entry)
        {
            var row = CreateRow(entry);
            _rows.Add(row);
            RefreshState();
            ScrollToBottomDeferred();
        }

        private void OnEntryRemoved(LogEntry entry)
        {
            // 超过上限时会移除最早的一条，它对应列表中的第一行。
            if (_rows.childCount > 0)
            {
                _rows.RemoveAt(0);
            }

            RefreshState();
        }

        private void OnCleared()
        {
            _rows.Clear();
            // 清空后回到顶部，避免残留的滚动偏移影响后续新增日志的位置。
            if (_scroll.verticalScroller != null)
            {
                _scroll.verticalScroller.value = 0f;
            }

            RefreshState();
        }

        private VisualElement CreateRow(LogEntry entry)
        {
            var row = new VisualElement();
            row.AddToClassList("log-row");
            row.tooltip = entry.Message;

            var time = new Label(entry.TimeText);
            time.AddToClassList("log-cell");
            time.AddToClassList("log-cell--time");

            var category = new Label(entry.Category);
            category.AddToClassList("log-cell");
            category.AddToClassList("log-cell--category");

            var message = new Label(entry.Message);
            message.AddToClassList("log-cell");
            message.AddToClassList("log-cell--message");

            var result = new Label(entry.ResultText);
            result.AddToClassList("log-cell");
            result.AddToClassList("log-cell--result");
            result.AddToClassList(GetResultStyleClass(entry.Result));

            row.Add(time);
            row.Add(category);
            row.Add(message);
            row.Add(result);
            return row;
        }

        private static string GetResultStyleClass(LogResult result)
        {
            switch (result)
            {
                case LogResult.Success: return "log-result--success";
                case LogResult.Placeholder: return "log-result--placeholder";
                case LogResult.Warning: return "log-result--warning";
                case LogResult.Error: return "log-result--error";
                default: return "log-result--info";
            }
        }

        /// <summary>根据当前日志数量更新计数文字、空状态与滚动区显示。</summary>
        private void RefreshState()
        {
            int count = _logging.Entries.Count;
            _countLabel.text = $"共 {count} 条";

            bool isEmpty = count == 0;
            _emptyLabel.EnableInClassList("hidden", !isEmpty);
            _scroll.style.display = isEmpty ? DisplayStyle.None : DisplayStyle.Flex;
        }

        /// <summary>等待布局完成后把纵向滚动条拉到底部，保证最新日志可见。</summary>
        private void ScrollToBottomDeferred()
        {
            _scroll.schedule.Execute(() =>
            {
                if (_scroll.verticalScroller == null)
                {
                    return;
                }

                // 内容不足一屏时回到顶部；内容超出一屏时滚动到底部显示最新日志。
                bool overflow = _rows.layout.height > _scroll.layout.height;
                _scroll.verticalScroller.value = overflow ? _scroll.verticalScroller.highValue : 0f;
            }).ExecuteLater(30);
        }

        public void Dispose()
        {
            if (_clearButton != null)
            {
                _clearButton.clicked -= OnClearClicked;
            }

            _logging.EntryAdded -= OnEntryAdded;
            _logging.EntryRemoved -= OnEntryRemoved;
            _logging.Cleared -= OnCleared;
        }
    }
}
