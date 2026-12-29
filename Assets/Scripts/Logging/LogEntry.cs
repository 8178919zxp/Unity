using System;

namespace AssetRepairTool.Logging
{
    /// <summary>
    /// 日志执行结果的类型。界面据此决定结果文字颜色。
    /// </summary>
    public enum LogResult
    {
        Success,
        Info,
        Placeholder,
        Warning,
        Error
    }

    /// <summary>
    /// 一条操作日志，创建后不可修改。
    /// </summary>
    public sealed class LogEntry
    {
        public LogEntry(DateTime timestamp, string category, string message, LogResult result)
        {
            Timestamp = timestamp;
            Category = category;
            Message = message;
            Result = result;
        }

        /// <summary>日志产生时间。</summary>
        public DateTime Timestamp { get; }

        /// <summary>操作类型，例如“系统”“导航”“3D 模型”。</summary>
        public string Category { get; }

        /// <summary>操作内容描述。</summary>
        public string Message { get; }

        /// <summary>执行结果类型。</summary>
        public LogResult Result { get; }

        /// <summary>界面显示用的时间文本（时:分:秒）。</summary>
        public string TimeText => Timestamp.ToString("HH:mm:ss");

        /// <summary>界面显示用的结果文本。</summary>
        public string ResultText
        {
            get
            {
                switch (Result)
                {
                    case LogResult.Success: return "成功";
                    case LogResult.Placeholder: return "占位";
                    case LogResult.Warning: return "提示";
                    case LogResult.Error: return "失败";
                    default: return "信息";
                }
            }
        }
    }
}
