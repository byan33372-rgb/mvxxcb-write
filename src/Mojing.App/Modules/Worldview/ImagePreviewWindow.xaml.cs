using System.IO;
using System.Windows;

namespace Mojing.App.Modules.Worldview;

/// <summary>
/// 词条图片原图查看窗口（所属 Mojing.App/Modules/Worldview，视图层编排件）：
/// 仅负责按原图绝对路径展示大图与图注标题，不含业务状态。
/// </summary>
public partial class ImagePreviewWindow : Window
{
    /// <param name="originalPath">原图绝对路径（attachments/ 下 rel_path 解析结果）。</param>
    /// <param name="caption">图注（标题条展示，可空）。</param>
    public ImagePreviewWindow(string originalPath, string caption)
    {
        InitializeComponent();
        // 标题：图注优先，空则回退文件名（展示层文案，不影响数据）
        var fileName = string.IsNullOrEmpty(originalPath) ? "" : Path.GetFileName(originalPath);
        TitleText.Text = string.IsNullOrWhiteSpace(caption) ? fileName : $"{caption}　·　{fileName}";
        try
        {
            // 原图按需加载：位图缓存避免整图常驻（AD-042 内存缓存精神；DecodePixel 不设为保留原始分辨率）
            if (File.Exists(originalPath))
            {
                var bitmap = new System.Windows.Media.Imaging.BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad; // 读入即释放文件句柄
                bitmap.UriSource = new Uri(originalPath, UriKind.Absolute);
                bitmap.EndInit();
                bitmap.Freeze(); // 跨线程安全 + 不可变
                OriginalImage.Source = bitmap;
            }
            else
            {
                TitleText.Text = "原图文件不存在（可能已被移动或清理）。";
            }
        }
        catch
        {
            // 解码失败：显示占位说明，不抛窗（Modules/04 §6.2 占位图口径）
            TitleText.Text = "原图无法解码显示。";
        }
    }
}
