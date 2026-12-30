using System;
using System.IO;
using AssetRepairTool.AssetData;
using UnityEngine;

namespace AssetRepairTool.Modules
{
    /// <summary>图片预览加载结果，用于驱动图片页面预览区域显示。</summary>
    public sealed class ImagePreviewLoadResult
    {
        public bool HasTexture { get; }
        public Texture2D Texture { get; }
        public string Title { get; }
        public string Description { get; }

        public ImagePreviewLoadResult(bool hasTexture, Texture2D texture, string title, string description)
        {
            HasTexture = hasTexture;
            Texture = texture;
            Title = title ?? string.Empty;
            Description = description ?? string.Empty;
        }
    }

    /// <summary>图片预览资格判断结果（不访问磁盘，可独立测试）。</summary>
    public sealed class ImagePreviewDecision
    {
        public bool CanPreview { get; }
        public string Title { get; }
        public string Description { get; }

        private ImagePreviewDecision(bool canPreview, string title, string description)
        {
            CanPreview = canPreview;
            Title = title ?? string.Empty;
            Description = description ?? string.Empty;
        }

        public static ImagePreviewDecision Allow()
        {
            return new ImagePreviewDecision(true, string.Empty, string.Empty);
        }

        public static ImagePreviewDecision Deny(string title, string description)
        {
            return new ImagePreviewDecision(false, title, description);
        }
    }

    /// <summary>
    /// 图片预览加载器（仅图片页面使用，不从属通用列表视图）。
    /// 资源约束：
    /// - 同一时间最多持有 1 个 Texture2D，加载新图片前先释放旧纹理；
    /// - 仅预览 PNG / JPG / JPEG；
    /// - 文件大小上限 8 MB，像素总数上限 800 万，超限时跳过预览并给出明确说明；
    /// - 预览加载失败只影响预览显示，不会影响已导入的素材记录与基础信息。
    /// </summary>
    public sealed class ImagePreviewLoader
    {
        public const long MaxFileSizeBytes = 8L * 1024 * 1024;
        public const long MaxPixelCount = 8_000_000L;

        private Texture2D _currentTexture;

        /// <summary>当前持有的预览纹理（未加载时为 null）。</summary>
        public Texture2D CurrentTexture => _currentTexture;

        /// <summary>累计成功加载次数（用于验证）。</summary>
        public int LoadSuccessCount { get; private set; }

        /// <summary>累计释放纹理次数（用于验证）。</summary>
        public int ReleaseCount { get; private set; }

        /// <summary>
        /// 根据素材记录判断是否允许加载预览。只做内存字段判断，不访问磁盘、不创建纹理。
        /// </summary>
        public static ImagePreviewDecision Evaluate(AssetItem item)
        {
            if (item == null)
            {
                return ImagePreviewDecision.Deny("图片预览占位区域", "导入并选择 PNG / JPG 后将在此显示预览");
            }

            var info = item.Info as ImageAssetInfo;
            if (info == null)
            {
                return ImagePreviewDecision.Deny("暂无法预览", "缺少图片尺寸信息，不影响已导入的基础信息");
            }

            string extension = item.Extension;
            if (extension != ".png" && extension != ".jpg" && extension != ".jpeg")
            {
                return ImagePreviewDecision.Deny(
                    "暂不提供预览",
                    $"{item.FormatName} 仅读取宽高信息，当前阶段不加载预览");
            }

            if (item.FileSize > MaxFileSizeBytes)
            {
                return ImagePreviewDecision.Deny(
                    "已跳过预览",
                    $"图片文件为 {item.SizeText}，超过 8 MB 预览上限");
            }

            if (info.PixelCount > MaxPixelCount)
            {
                return ImagePreviewDecision.Deny(
                    "已跳过预览",
                    $"像素总数 {info.PixelCount:N0} 超过 800 万上限");
            }

            return ImagePreviewDecision.Allow();
        }

        /// <summary>
        /// 为选中项加载预览。传 null 时仅释放旧纹理并返回默认占位说明。
        /// 该方法不会抛出异常，失败统一转换为占位提示。
        /// </summary>
        public ImagePreviewLoadResult Load(AssetItem item)
        {
            // 切换选中项 / 清空 / 移除前，先释放之前的纹理，保证同一时间最多一张。
            Release();

            ImagePreviewDecision decision = Evaluate(item);
            if (!decision.CanPreview)
            {
                return new ImagePreviewLoadResult(false, null, decision.Title, decision.Description);
            }

            var info = (ImageAssetInfo)item.Info;

            byte[] bytes;
            try
            {
                // 仅在通过 8 MB 上限后才整文件读取用于预览，不会在导入或列表阶段加载像素数据。
                bytes = File.ReadAllBytes(item.FullPath);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
            {
                Debug.LogWarning($"[ImagePreview] 读取预览失败：{item.FileName} · {ex.Message}");
                return new ImagePreviewLoadResult(false, null, "预览加载失败", "读取图片数据失败，不影响已读取的基础信息");
            }

            if (bytes.LongLength > MaxFileSizeBytes)
            {
                return new ImagePreviewLoadResult(false, null, "已跳过预览", "图片文件超过 8 MB 预览上限");
            }

            Texture2D texture = null;
            try
            {
                texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                if (!texture.LoadImage(bytes, true))
                {
                    UnityEngine.Object.Destroy(texture);
                    Debug.LogWarning($"[ImagePreview] 解码失败：{item.FileName}");
                    return new ImagePreviewLoadResult(false, null, "预览加载失败", "图片解码失败，不影响已读取的基础信息");
                }

                texture.name = "ImagePreview_" + item.Id;
                texture.filterMode = FilterMode.Bilinear;
                texture.wrapMode = TextureWrapMode.Clamp;
                _currentTexture = texture;
                LoadSuccessCount++;
                Debug.Log($"[ImagePreview] loaded {item.FileName} ({info.Width}x{info.Height}, {bytes.Length} bytes)");
                return new ImagePreviewLoadResult(true, texture, string.Empty, string.Empty);
            }
            catch (Exception ex)
            {
                if (texture != null)
                {
                    UnityEngine.Object.Destroy(texture);
                }

                Debug.LogWarning($"[ImagePreview] 预览异常：{item.FileName} · {ex.GetType().Name}: {ex.Message}");
                return new ImagePreviewLoadResult(false, null, "预览加载失败", "预览处理异常，不影响已读取的基础信息");
            }
        }

        /// <summary>释放当前预览纹理；没有纹理时为安全空操作。</summary>
        public void Release()
        {
            if (_currentTexture == null)
            {
                return;
            }

            string name = _currentTexture.name;
            UnityEngine.Object.Destroy(_currentTexture);
            _currentTexture = null;
            ReleaseCount++;
            Debug.Log($"[ImagePreview] released {name}");
        }
    }
}
