using System;
using System.Collections.Generic;

namespace AssetRepairTool.Logging
{
    /// <summary>
    /// 操作日志服务：只负责保存日志和在变化时发出事件，不直接操作任何界面控件。
    /// 界面层（LogPanelView）订阅事件后自行刷新显示，从而让日志数据与界面解耦。
    /// </summary>
    public sealed class LoggingService
    {
        public const int DefaultMaxEntries = 200;

        private readonly List<LogEntry> _entries = new List<LogEntry>();
        private readonly int _maxEntries;

        /// <summary>新增一条日志后触发。</summary>
        public event Action<LogEntry> EntryAdded;

        /// <summary>日志数量超过上限、移除最早一条时触发。</summary>
        public event Action<LogEntry> EntryRemoved;

        /// <summary>日志被清空时触发。</summary>
        public event Action Cleared;

        public LoggingService(int maxEntries = DefaultMaxEntries)
        {
            _maxEntries = Math.Max(1, maxEntries);
        }

        /// <summary>当前日志集合（按时间从旧到新排列）。</summary>
        public IReadOnlyList<LogEntry> Entries => _entries;

        public int MaxEntries => _maxEntries;

        /// <summary>追加一条日志，并通知订阅者。</summary>
        public LogEntry Add(string category, string message, LogResult result = LogResult.Info)
        {
            var entry = new LogEntry(DateTime.Now, category, message, result);
            _entries.Add(entry);
            EntryAdded?.Invoke(entry);

            // 超过上限时丢弃最早的一条，避免内存无限增长。
            if (_entries.Count > _maxEntries)
            {
                var oldest = _entries[0];
                _entries.RemoveAt(0);
                EntryRemoved?.Invoke(oldest);
            }

            return entry;
        }

        /// <summary>清空全部日志。</summary>
        public void Clear()
        {
            _entries.Clear();
            Cleared?.Invoke();
        }
    }
}
