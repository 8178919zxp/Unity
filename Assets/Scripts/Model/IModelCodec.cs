using System.Collections.Generic;

namespace AssetRepairTool.Model
{
    /// <summary>
    /// 模型格式编解码器统一接口。一个格式（FormatId）由一个编解码器实现，
    /// 由它自行声明实际支持的能力（ModelCapabilities）与负责的扩展名（Extensions）；
    /// 业务层与界面只依赖本接口，不直接依赖任何第三方库或具体格式解析器。
    /// 实现约定：
    /// - FormatId 为小写无点格式 ID（如 "obj"）；Extensions 为小写带点扩展名（如 ".obj"）；
    /// - Capabilities 必须如实声明实际能力，未声明的能力不得对外宣称支持；
    /// - CanRead / CanWrite 返回该扩展名是否支持读取 / 写入（应与 Capabilities 保持一致）；
    /// - Read / Inspect 只能只读访问源文件，不得修改源文件；
    /// - Write 只能写入 outputPath 指定的新文件，不得覆盖源文件；默认覆盖已有输出文件须受
    ///   ModelWriteOptions.AllowOverwrite 控制；
    /// - 对可预期的文件/格式错误优先返回 Failed / Unsupported 报告；注册表仍会对未捕获异常兜底。
    /// </summary>
    public interface IModelCodec
    {
        /// <summary>格式 ID（小写、无点），例如 "obj"。</summary>
        string FormatId { get; }

        /// <summary>该编解码器声明负责的扩展名列表（小写、带点，可为多个）。</summary>
        IReadOnlyList<string> Extensions { get; }

        /// <summary>实际支持的读取/检测/写入与数据结构能力声明。</summary>
        ModelCapabilities Capabilities { get; }

        /// <summary>判断指定扩展名（如 ".obj" 或 "obj"）是否支持读取。</summary>
        bool CanRead(string extension);

        /// <summary>判断指定扩展名（如 ".obj" 或 "obj"）是否支持写入。</summary>
        bool CanWrite(string extension);

        /// <summary>只读解析模型文件为统一文档；失败时返回 Failed 结果而不是抛出未处理异常。</summary>
        ModelReadResult Read(string fullPath);

        /// <summary>只读检测模型文件并返回检测报告；不支持检测或失败时返回对应报告。</summary>
        ModelInspectionReport Inspect(string fullPath);

        /// <summary>将统一文档另存为新文件；失败时返回 Failed 结果而不是抛出未处理异常。</summary>
        ModelWriteResult Write(ModelDocument document, string outputPath, ModelWriteOptions options);
    }
}
