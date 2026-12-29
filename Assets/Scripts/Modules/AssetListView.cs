using System;
using System.Collections.Generic;
using AssetRepairTool.AssetData;
using UnityEngine;
using UnityEngine.UIElements;

namespace AssetRepairTool.Modules
{
    /// <summary>
    /// 通用素材列表视图（四个模块共用）：
    /// 只负责文件名/格式/大小/状态/移除按钮的渲染、行选中高亮、计数、空状态与清空按钮；
    /// 不包含任何图片、音频、模型等专属预览或解析逻辑。
    /// </summary>
    public sealed class AssetListView : IDisposable
    {
        private readonly VisualElement _rows;
        private readonly Label _countLabel;
        private readonly VisualElement _emptyState;
        private readonly Button _clearButton;
        private readonly List<VisualElement> _rowElements = new List<VisualElement>();
        private IReadOnlyList<AssetItem> _items = Array.Empty<AssetItem>();
        private string _selectedId;

        /// <summary>点击某一行（非“移除”按钮）时触发。</summary>
        public event Action<AssetItem> ItemSelected;

        /// <summary>点击某行的“移除”按钮时触发。</summary>
        public event Action<AssetItem> RemoveRequested;

        /// <summary>点击“清空列表”按钮时触发。</summary>
        public event Action ClearRequested;

        public AssetListView(VisualElement pageRoot)
        {
            _rows = pageRoot.Q<VisualElement>("asset-rows");
            _countLabel = pageRoot.Q<Label>("asset-count");
            _emptyState = pageRoot.Q<VisualElement>("asset-empty");
            _clearButton = pageRoot.Q<Button>("btn-clear-list");

            if (_rows == null || _countLabel == null || _emptyState == null || _clearButton == null)
            {
                Debug.LogError("[AssetListView] 页面缺少列表节点（asset-rows / asset-count / asset-empty / btn-clear-list）。");
            }

            if (_clearButton != null)
            {
                _clearButton.clicked += OnClearClicked;
            }
        }

        public string SelectedId => _selectedId;

        /// <summary>重新渲染列表。若原选中项仍存在则保留选中状态，否则清除选中。</summary>
        public void SetItems(IReadOnlyList<AssetItem> items)
        {
            _items = items ?? Array.Empty<AssetItem>();

            if (_rows == null)
            {
                return;
            }

            _rows.Clear();
            _rowElements.Clear();

            bool selectedStillExists = false;
            if (!string.IsNullOrEmpty(_selectedId))
            {
                for (int i = 0; i < _items.Count; i++)
                {
                    if (_items[i].Id == _selectedId)
                    {
                        selectedStillExists = true;
                        break;
                    }
                }
            }

            if (!selectedStillExists)
            {
                _selectedId = null;
            }

            for (int i = 0; i < _items.Count; i++)
            {
                AssetItem item = _items[i];
                VisualElement row = CreateRow(item);
                if (item.Id == _selectedId)
                {
                    row.AddToClassList("asset-row--selected");
                }

                _rows.Add(row);
                _rowElements.Add(row);
            }

            if (_countLabel != null)
            {
                _countLabel.text = $"{_items.Count} 个文件";
            }

            if (_emptyState != null)
            {
                _emptyState.EnableInClassList("hidden", _items.Count > 0);
            }

            if (_clearButton != null)
            {
                _clearButton.SetEnabled(_items.Count > 0);
            }
        }

        /// <summary>设置选中行；传 null 或空字符串清除选中。</summary>
        public void SetSelected(string assetId)
        {
            _selectedId = string.IsNullOrEmpty(assetId) ? null : assetId;
            for (int i = 0; i < _rowElements.Count && i < _items.Count; i++)
            {
                bool selected = _selectedId != null && _items[i].Id == _selectedId;
                _rowElements[i].EnableInClassList("asset-row--selected", selected);
            }
        }

        private VisualElement CreateRow(AssetItem item)
        {
            var row = new VisualElement();
            row.AddToClassList("asset-row");
            row.tooltip = item.FullPath;

            var name = new Label(item.FileName);
            name.AddToClassList("asset-row__cell");
            name.AddToClassList("asset-row__name");
            name.tooltip = item.FullPath;

            var format = new Label(item.FormatName);
            format.AddToClassList("asset-row__cell");
            format.AddToClassList("asset-row__format");

            var size = new Label(item.SizeText);
            size.AddToClassList("asset-row__cell");
            size.AddToClassList("asset-row__size");

            var status = new Label(item.StatusText);
            status.AddToClassList("asset-row__cell");
            status.AddToClassList("asset-row__status");
            status.AddToClassList(item.Status == AssetImportStatus.Partial
                ? "asset-row__status--partial"
                : "asset-row__status--ready");

            var action = new VisualElement();
            action.AddToClassList("asset-row__action");

            var removeButton = new Button(() => RemoveRequested?.Invoke(item));
            removeButton.text = "移除";
            removeButton.tooltip = "从列表移除记录（不会删除磁盘文件）";
            removeButton.AddToClassList("btn");
            removeButton.AddToClassList("btn--ghost");
            removeButton.AddToClassList("btn--small");
            removeButton.AddToClassList("asset-row__remove");
            action.Add(removeButton);

            row.Add(name);
            row.Add(format);
            row.Add(size);
            row.Add(status);
            row.Add(action);

            row.RegisterCallback<ClickEvent>(evt =>
            {
                // 点击“移除”按钮或其内部文本节点时不触发行选中。
                if (evt.target is VisualElement target && IsInsideButton(target))
                {
                    return;
                }

                ItemSelected?.Invoke(item);
            });

            return row;
        }

        private static bool IsInsideButton(VisualElement element)
        {
            VisualElement current = element;
            while (current != null)
            {
                if (current is Button)
                {
                    return true;
                }

                current = current.parent;
            }

            return false;
        }

        private void OnClearClicked()
        {
            ClearRequested?.Invoke();
        }

        public void Dispose()
        {
            if (_clearButton != null)
            {
                _clearButton.clicked -= OnClearClicked;
            }

            ItemSelected = null;
            RemoveRequested = null;
            ClearRequested = null;
        }
    }
}
