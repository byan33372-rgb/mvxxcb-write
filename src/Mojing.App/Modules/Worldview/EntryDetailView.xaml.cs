using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace Mojing.App.Modules.Worldview;

/// <summary>
/// 词条详情视图（所属 Mojing.App/Modules/Worldview）：只承载视图编排手势——
/// 字段失焦保存、图注失焦保存、缩略图点击看原图、图片重排按钮、别名输入回车；业务全部经 DataContext 命令完成。
/// </summary>
public partial class EntryDetailView : UserControl
{
    /// <summary>构造：组件初始化（业务编排全部经 DataContext 绑定完成）。</summary>
    public EntryDetailView()
    {
        InitializeComponent();
    }

    /// <summary>详情 VM 便捷取用。</summary>
    private EntryDetailViewModel? Vm => DataContext as EntryDetailViewModel;

    // ============ 属性字段 ============

    /// <summary>字段编辑器失焦 → 保存该行（文本类控件行内编辑落库入口，Modules/04 §5）。</summary>
    private void OnFieldEditorLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: EntryFieldRowViewModel row })
        {
            _ = Vm?.SaveFieldAsync(row);
        }
    }

    // ============ 图片集 ============

    /// <summary>图注失焦 → 保存（Modules/04 §6.3 行内编辑失焦保存）。</summary>
    private void OnImageCaptionLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: EntryImageRowViewModel row })
        {
            _ = Vm?.SaveImageCaptionAsync(row);
        }
    }

    /// <summary>缩略图点击 → 打开原图查看器（大图按原图路径展示；占位图缺失时点击不动作）。</summary>
    private void OnThumbClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: EntryImageRowViewModel row } && Vm is not null)
        {
            if (row.IsThumbMissing && string.IsNullOrEmpty(row.OriginalPath))
            {
                return; // 缩略图与原图均不可用：不打开查看器
            }
            var window = new ImagePreviewWindow(row.OriginalPath, row.Caption)
            {
                Owner = Window.GetWindow(this),
            };
            window.ShowDialog();
        }
    }

    /// <summary>图片前移一位（重排：视图先动，VM 落库连续 sort_order）。</summary>
    private void OnImageMoveUp(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: EntryImageRowViewModel row })
        {
            _ = Vm?.MoveImageAsync(row, -1);
        }
    }

    /// <summary>图片后移一位。</summary>
    private void OnImageMoveDown(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: EntryImageRowViewModel row })
        {
            _ = Vm?.MoveImageAsync(row, +1);
        }
    }

    // ============ 别名 ============

    /// <summary>别名输入框回车 → 触发添加命令。</summary>
    private void OnAliasInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Vm?.AddAliasCommand.Execute(null);
            e.Handled = true;
        }
    }
}
