using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using Mojing.Core.Enums;
using Mojing.Core.Services;

namespace Mojing.App.Services;

/// <summary>
/// 通用选择对话框（所属 Mojing.App/Services，UX/02 §14 模态规格：480px 居中、右对齐按钮排）。
/// 支持 2~3 个自定义按钮文案：确认弹窗（确定/取消）与切章保护三选一（重试/放弃修改/取消切换）共用。
/// 纯视图件：无业务状态，ShowDialog 返回后读取 SelectedIndex（-1 = Esc/关窗取消）。
/// </summary>
public sealed class ChoiceDialog : Window
{
    /// <summary>用户点击的按钮序号（ShowDialog 返回后读取；-1 = 取消）。</summary>
    public int SelectedIndex { get; private set; } = -1;

    /// <param name="title">窗口标题（同时作为弹窗标题）。</param>
    /// <param name="message">正文消息（含影响面说明，\n 换行）。</param>
    /// <param name="danger">true 时主按钮使用危险主按钮样式（删除/彻底删除类确认）。</param>
    /// <param name="buttons">按钮文案（首个为主按钮；末个为取消语义并响应 Esc）。</param>
    public ChoiceDialog(string title, string message, bool danger, params string[] buttons)
    {
        Title = title;
        Width = 480;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "BgAppBrush");
        SetResourceReference(FontFamilyProperty, "FontUi");
        SetResourceReference(FontSizeProperty, "FontSizeBase");

        var content = new StackPanel();
        // 标题与消息正文（影响面/后果说明，UX/02 §14 弹窗文案规范）
        content.Children.Add(MakeText(title, "MoPageTitleText"));
        var messageText = MakeText(message, "MoSecondaryText");
        messageText.Margin = new Thickness(0, 8, 0, 0);
        messageText.TextWrapping = TextWrapping.Wrap;
        content.Children.Add(messageText);

        // 按钮排：右对齐；首按钮 = 主操作（danger 时为危险主样式），末按钮 = 取消（IsCancel 响应 Esc）
        var buttonRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 24, 0, 0) };
        for (var i = 0; i < buttons.Length; i++)
        {
            var index = i; // 闭包捕获局部序号
            var button = new Button { Content = buttons[i], Margin = new Thickness(i == 0 ? 0 : 8, 0, 0, 0) };
            if (i == 0)
            {
                button.IsDefault = true; // 回车 = 主操作
                button.SetResourceReference(StyleProperty, danger ? "MoDangerPrimaryButtonStyle" : "MoPrimaryButtonStyle");
            }
            else
            {
                button.SetResourceReference(StyleProperty, "MoSecondaryButtonStyle");
                if (i == buttons.Length - 1)
                {
                    button.IsCancel = true; // Esc = 取消语义
                }
            }
            button.Click += (_, _) => { SelectedIndex = index; DialogResult = true; };
            buttonRow.Children.Add(button);
        }
        content.Children.Add(buttonRow);

        Content = MakeDialogShell(content);
    }

    /// <summary>包一层 MoDialogBorderStyle 弹窗容器（bg-float + 圆角 + 阴影 + 24 内边距）。</summary>
    private Border MakeDialogShell(UIElement inner)
    {
        var border = new Border { Margin = new Thickness(24), Child = inner };
        border.SetResourceReference(StyleProperty, "MoDialogBorderStyle");
        return border;
    }

    /// <summary>按令牌样式名创建 TextBlock。</summary>
    private static TextBlock MakeText(string text, string styleKey)
    {
        var textBlock = new TextBlock { Text = text };
        textBlock.SetResourceReference(FrameworkElement.StyleProperty, styleKey);
        return textBlock;
    }
}

/// <summary>
/// 通用单/双行输入对话框（所属 Mojing.App/Services）：新建卷/章、重命名、手动命名快照共用。
/// 名称必填校验由调用方（VM）按数据层契约语义执行；本窗口只负责输入与回读。
/// </summary>
public sealed class PromptDialog : Window
{
    private readonly TextBox _valueBox = new(); // 主输入框（名称）
    private readonly TextBox? _noteBox;         // 备注输入框（仅 withNote=true 时创建）

    /// <summary>用户确认后的名称值。</summary>
    public string Value => _valueBox.Text;

    /// <summary>用户确认后的备注值（未启用备注时为空串）。</summary>
    public string Note => _noteBox?.Text ?? string.Empty;

    /// <summary>用户是否点击了确定。</summary>
    public bool Confirmed { get; private set; }

    /// <param name="title">窗口标题。</param>
    /// <param name="label">输入项标签。</param>
    /// <param name="defaultValue">初始值（重命名时传原标题）。</param>
    /// <param name="withNote">是否显示备注输入行（版本快照命名时启用）。</param>
    /// <param name="noteLabel">备注输入项标签。</param>
    public PromptDialog(string title, string label, string defaultValue, bool withNote = false, string noteLabel = "备注")
    {
        Title = title;
        Width = 480;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "BgAppBrush");
        SetResourceReference(FontFamilyProperty, "FontUi");
        SetResourceReference(FontSizeProperty, "FontSizeBase");

        _valueBox.SetResourceReference(StyleProperty, "MoInputTextBoxStyle");
        _valueBox.Text = defaultValue;
        _valueBox.SelectAll(); // 重命名场景全选便于直接改写

        var content = new StackPanel();
        content.Children.Add(MakeText(title, "MoPageTitleText"));
        var labelText = MakeText(label, "MoSectionTitleText"); // 标签文案与局部控件名区分，避免与入参同名遮蔽
        labelText.Margin = new Thickness(0, 16, 0, 6);
        content.Children.Add(labelText);
        content.Children.Add(_valueBox);

        if (withNote)
        {
            _noteBox = new TextBox();
            _noteBox.SetResourceReference(StyleProperty, "MoInputTextBoxStyle");
            _noteBox.Height = 60; // 两行备注
            _noteBox.VerticalContentAlignment = VerticalAlignment.Top;
            _noteBox.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            var noteLabelText = MakeText(noteLabel, "MoSectionTitleText");
            noteLabelText.Margin = new Thickness(0, 12, 0, 6);
            content.Children.Add(noteLabelText);
            content.Children.Add(_noteBox);
        }

        // 按钮排：取消（Esc）+ 确定（回车）
        var buttonRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        var cancel = new Button { Content = "取消", IsCancel = true };
        cancel.SetResourceReference(StyleProperty, "MoSecondaryButtonStyle");
        var ok = new Button { Content = "确定", IsDefault = true, Margin = new Thickness(8, 0, 0, 0) };
        ok.SetResourceReference(StyleProperty, "MoPrimaryButtonStyle");
        ok.Click += (_, _) => { Confirmed = true; DialogResult = true; }; // 空值校验由调用方执行
        cancel.Click += (_, _) => DialogResult = false;
        buttonRow.Children.Add(cancel);
        buttonRow.Children.Add(ok);
        content.Children.Add(buttonRow);

        Content = MakeDialogShell(content);
        Loaded += (_, _) => _valueBox.Focus(); // 进入即聚焦名称框
    }

    private Border MakeDialogShell(UIElement inner)
    {
        var border = new Border { Margin = new Thickness(24), Child = inner };
        border.SetResourceReference(StyleProperty, "MoDialogBorderStyle");
        return border;
    }

    private static TextBlock MakeText(string text, string styleKey)
    {
        var textBlock = new TextBlock { Text = text };
        textBlock.SetResourceReference(FrameworkElement.StyleProperty, styleKey);
        return textBlock;
    }
}

/// <summary>
/// 添加批注对话框（所属 Mojing.App/Services，UX/04 §1 行内批注框规格：320px 选类型 + 输入内容）。
/// 选区原文只读预览；类型仅开放 Comment/Highlight/Question 三种人工可建类型（MaterialRef 由素材插入自动生成，AD-014）。
/// </summary>
public sealed class AnnotationDialog : Window
{
    private static readonly string[] KindLabels = { "批注", "高亮", "疑问" }; // 与 KindOptions 一一对应

    private readonly ComboBox _kindBox = new();   // 批注类型选择
    private readonly TextBox _noteBox = new();    // 批注内容输入

    /// <summary>用户是否点击了确定。</summary>
    public bool Confirmed { get; private set; }

    /// <summary>选择的批注类型。</summary>
    public AnnotationKind Kind { get; private set; }

    /// <summary>输入的批注内容。</summary>
    public string Note => _noteBox.Text;

    /// <param name="defaultKind">默认选中的类型。</param>
    /// <param name="selectedText">选区原文预览。</param>
    public AnnotationDialog(AnnotationKind defaultKind, string selectedText)
    {
        Title = "添加批注";
        Width = 480;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "BgAppBrush");
        SetResourceReference(FontFamilyProperty, "FontUi");
        SetResourceReference(FontSizeProperty, "FontSizeBase");

        foreach (var label in KindLabels)
        {
            _kindBox.Items.Add(label);
        }
        _kindBox.SelectedIndex = defaultKind switch
        {
            AnnotationKind.Highlight => 1,
            AnnotationKind.Question => 2,
            _ => 0, // 默认批注；MaterialRef 不在人工可建范围
        };

        _noteBox.SetResourceReference(StyleProperty, "MoInputTextBoxStyle");
        _noteBox.AcceptsReturn = true; // 批注内容允许换行
        _noteBox.Height = 88;
        _noteBox.VerticalContentAlignment = VerticalAlignment.Top;
        _noteBox.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _noteBox.MaxLength = 2000; // 批注内容长度上限（防超长文本入库）

        var content = new StackPanel();
        content.Children.Add(MakeText("添加批注", "MoPageTitleText"));

        // 选区原文预览（只读，创建快照的依据展示）
        var excerptLabel = MakeText("选中原文", "MoSectionTitleText");
        excerptLabel.Margin = new Thickness(0, 16, 0, 6);
        var excerpt = new TextBlock { Text = string.IsNullOrEmpty(selectedText) ? "（无选区文字）" : selectedText };
        excerpt.SetResourceReference(ForegroundProperty, "TextSecondaryStrongBrush");
        excerpt.TextWrapping = TextWrapping.Wrap;
        excerpt.MaxHeight = 64;
        var excerptBox = new Border { Child = excerpt, Padding = new Thickness(8, 6, 8, 6), MaxHeight = 76 };
        excerptBox.SetResourceReference(BackgroundProperty, "BgPanelBrush");
        excerptBox.SetResourceReference(BorderBrushProperty, "DividerBrush");
        excerptBox.SetResourceReference(Border.BorderThicknessProperty, new Thickness(1));
        excerptBox.SetResourceReference(Border.CornerRadiusProperty, "RadiusControl");
        content.Children.Add(excerptLabel);
        content.Children.Add(excerptBox);

        var kindLabel = MakeText("类型", "MoSectionTitleText");
        kindLabel.Margin = new Thickness(0, 12, 0, 6);
        content.Children.Add(kindLabel);
        content.Children.Add(_kindBox);

        var noteLabel = MakeText("内容", "MoSectionTitleText");
        noteLabel.Margin = new Thickness(0, 12, 0, 6);
        content.Children.Add(noteLabel);
        content.Children.Add(_noteBox);

        // 按钮排：取消（Esc）+ 保存（回车）
        var buttonRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        var cancel = new Button { Content = "取消", IsCancel = true };
        cancel.SetResourceReference(StyleProperty, "MoSecondaryButtonStyle");
        var ok = new Button { Content = "保存批注", IsDefault = true, Margin = new Thickness(8, 0, 0, 0) };
        ok.SetResourceReference(StyleProperty, "MoPrimaryButtonStyle");
        ok.Click += (_, _) =>
        {
            // 内容允许为空（高亮类可不写说明）；仅记录确认结果
            Kind = _kindBox.SelectedIndex switch
            {
                1 => AnnotationKind.Highlight,
                2 => AnnotationKind.Question,
                _ => AnnotationKind.Comment,
            };
            Confirmed = true;
            DialogResult = true;
        };
        cancel.Click += (_, _) => DialogResult = false;
        buttonRow.Children.Add(cancel);
        buttonRow.Children.Add(ok);
        content.Children.Add(buttonRow);

        Content = MakeDialogShell(content);
        Loaded += (_, _) => _noteBox.Focus(); // 进入即聚焦内容输入
    }

    private Border MakeDialogShell(UIElement inner)
    {
        var border = new Border { Margin = new Thickness(24), Child = inner };
        border.SetResourceReference(StyleProperty, "MoDialogBorderStyle");
        return border;
    }

    private static TextBlock MakeText(string text, string styleKey)
    {
        var textBlock = new TextBlock { Text = text };
        textBlock.SetResourceReference(FrameworkElement.StyleProperty, styleKey);
        return textBlock;
    }
}

/// <summary>
/// 导出稿件对话框（所属 Mojing.App/Services，UX/02 §14 表单弹窗规格：640px 居中模态、右对齐按钮排）。
/// 范围三档（全部/当前卷/当前章）+ 格式（TXT/Markdown）+ TXT 编码（UTF-8/GB18030）+ 保存路径。
/// 纯视图件：范围默认值按上下文可用性回退（当前章 → 当前卷 → 全部）；业务校验与落盘在 VM/服务层。
/// </summary>
public sealed class ExportDialog : Window
{
    private readonly RadioButton _scopeAll = new() { Content = "全部章节", GroupName = "ExportScope", Margin = new Thickness(0, 2, 0, 2) };
    private readonly RadioButton _scopeVolume;  // 当前卷（无上下文时禁用）
    private readonly RadioButton _scopeChapter; // 当前章（无上下文时禁用）
    private readonly RadioButton _formatTxt = new() { Content = "纯文本（TXT）", GroupName = "ExportFormat", IsChecked = true, Margin = new Thickness(0, 2, 16, 2) };
    private readonly RadioButton _formatMarkdown = new() { Content = "Markdown", GroupName = "ExportFormat", Margin = new Thickness(0, 2, 0, 2) };
    private readonly RadioButton _encodingUtf8 = new() { Content = "UTF-8（无 BOM）", GroupName = "ExportEncoding", IsChecked = true, Margin = new Thickness(0, 2, 16, 2) };
    private readonly RadioButton _encodingGb = new() { Content = "GB18030（中文兼容）", GroupName = "ExportEncoding", Margin = new Thickness(0, 2, 0, 2) };
    private readonly TextBox _pathBox = new();   // 保存路径（只读展示，经"浏览…"写入）
    private readonly TextBlock _errorText = new(); // 行内错误提示（路径为空时，UX/02 §4 错误态）
    private readonly string _defaultFileName;    // 默认导出文件名（随格式切换自动换扩展名）
    private bool _pathEdited;                    // 用户是否手动改过路径（改过则不再随格式切换扩展名）

    /// <summary>对话框结果（ShowDialog 返回后由 DialogService 读取；取消 = Confirmed=false）。</summary>
    public ExportDialogResult Result { get; private set; }
        = new(false, ExportScope.All, false, ExportTextEncoding.Utf8, string.Empty);

    /// <param name="context">写作台上下文（项目名/当前卷/当前章标题；null 项对应档禁用）。</param>
    public ExportDialog(ExportDialogContext context)
    {
        Title = "导出稿件";
        Width = 640;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "BgAppBrush");
        SetResourceReference(FontFamilyProperty, "FontUi");
        SetResourceReference(FontSizeProperty, "FontSizeBase");

        // ---- 范围档（当前章/当前卷不可用时禁用并提示回退） ----
        _scopeVolume = new RadioButton
        {
            GroupName = "ExportScope",
            Margin = new Thickness(0, 2, 0, 2),
            Content = context.CurrentVolumeTitle is null ? "当前卷（未选中卷）" : $"当前卷「{context.CurrentVolumeTitle}」",
            IsEnabled = context.CurrentVolumeTitle is not null,
        };
        _scopeChapter = new RadioButton
        {
            GroupName = "ExportScope",
            Margin = new Thickness(0, 2, 0, 2),
            Content = context.CurrentChapterTitle is null ? "当前章（未选中章）" : $"当前章「{context.CurrentChapterTitle}」",
            IsEnabled = context.CurrentChapterTitle is not null,
        };
        if (_scopeChapter.IsEnabled)
        {
            _scopeChapter.IsChecked = true; // 默认当前章（最常用单章分享场景）
        }
        else if (_scopeVolume.IsEnabled)
        {
            _scopeVolume.IsChecked = true;
        }
        else
        {
            _scopeAll.IsChecked = true;
        }

        // ---- 保存路径（只读展示 + SaveFileDialog 浏览） ----
        _defaultFileName = context.ProjectTitle;
        _pathBox.SetResourceReference(StyleProperty, "MoInputTextBoxStyle");
        _pathBox.IsReadOnly = true;
        _pathBox.Text = DefaultFileName(false);
        _pathBox.TextChanged += (_, _) => _pathEdited = true;
        var browseButton = new Button { Content = "浏览…", Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top };
        browseButton.SetResourceReference(StyleProperty, "MoSecondaryButtonStyle");
        browseButton.Click += (_, _) => BrowsePath();

        var content = new StackPanel();
        content.Children.Add(MakeText("导出稿件", "MoPageTitleText"));

        var scopeLabel = MakeText("导出范围", "MoSectionTitleText");
        scopeLabel.Margin = new Thickness(0, 16, 0, 6);
        content.Children.Add(scopeLabel);
        content.Children.Add(_scopeAll);
        content.Children.Add(_scopeVolume);
        content.Children.Add(_scopeChapter);

        var formatLabel = MakeText("导出格式", "MoSectionTitleText");
        formatLabel.Margin = new Thickness(0, 14, 0, 6);
        content.Children.Add(formatLabel);
        content.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { _formatTxt, _formatMarkdown } });

        var encodingLabel = MakeText("TXT 编码（Markdown 固定 UTF-8）", "MoSectionTitleText");
        encodingLabel.Margin = new Thickness(0, 14, 0, 6);
        content.Children.Add(encodingLabel);
        var encodingRow = new StackPanel { Orientation = Orientation.Horizontal, Children = { _encodingUtf8, _encodingGb } };
        content.Children.Add(encodingRow);

        var pathLabel = MakeText("保存路径", "MoSectionTitleText");
        pathLabel.Margin = new Thickness(0, 14, 0, 6);
        content.Children.Add(pathLabel);
        // 路径行：路径框占满 + 浏览按钮右置（两列布局避免重叠）
        var pathRow = new Grid();
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_pathBox, 0);
        Grid.SetColumn(browseButton, 1);
        pathRow.Children.Add(_pathBox);
        pathRow.Children.Add(browseButton);
        content.Children.Add(pathRow);
        content.Children.Add(_errorText);

        // 编码区随格式联动：Markdown 固定 UTF-8，编码档禁用（视觉降透明由禁用态样式承担）
        _formatMarkdown.Checked += (_, _) => { _encodingUtf8.IsEnabled = false; _encodingGb.IsEnabled = false; };
        _formatTxt.Checked += (_, _) => { _encodingUtf8.IsEnabled = true; _encodingGb.IsEnabled = true; };

        // ---- 按钮排：取消（Esc）+ 导出（回车） ----
        var buttonRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        var cancel = new Button { Content = "取消", IsCancel = true };
        cancel.SetResourceReference(StyleProperty, "MoSecondaryButtonStyle");
        var ok = new Button { Content = "导出", IsDefault = true, Margin = new Thickness(8, 0, 0, 0) };
        ok.SetResourceReference(StyleProperty, "MoPrimaryButtonStyle");
        ok.Click += (_, _) => Confirm();
        cancel.Click += (_, _) => DialogResult = false;
        buttonRow.Children.Add(cancel);
        buttonRow.Children.Add(ok);
        content.Children.Add(buttonRow);

        Content = MakeDialogShell(content);
    }

    /// <summary>默认导出文件名（随格式切扩展名；路径未被用户改过时自动跟随）。</summary>
    private string DefaultFileName(bool markdown)
    {
        var name = string.IsNullOrWhiteSpace(_defaultFileName) ? "稿件" : _defaultFileName;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), name + (markdown ? ".md" : ".txt"));
    }

    /// <summary>SaveFileDialog 选择保存路径（格式决定过滤器与默认扩展名，同名覆盖由系统 OverwritePrompt 提示）。</summary>
    private void BrowsePath()
    {
        var markdown = _formatMarkdown.IsChecked == true;
        var dialog = new SaveFileDialog
        {
            Title = "选择导出位置",
            FileName = _pathEdited ? Path.GetFileName(_pathBox.Text) : _defaultFileName,
            Filter = markdown
                ? "Markdown 文档 (*.md)|*.md|所有文件 (*.*)|*.*"
                : "文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*",
            AddExtension = true,
            OverwritePrompt = true, // 同名覆盖由系统确认，避免静默覆盖（安全/02 覆盖确认语义）
        };
        if (dialog.ShowDialog(this) == true)
        {
            _pathBox.Text = dialog.FileName;
        }
    }

    /// <summary>确认导出：路径非空校验（空 = 行内错误提示，UX/02 §4 错误态）；通过则组装结果关窗。</summary>
    private void Confirm()
    {
        var path = _pathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(path))
        {
            _errorText.Text = "请先选择保存路径。";
            _errorText.SetResourceReference(ForegroundProperty, "ErrorBrush");
            _errorText.Margin = new Thickness(0, 6, 0, 0);
            _errorText.Visibility = Visibility.Visible;
            return;
        }
        var markdown = _formatMarkdown.IsChecked == true;
        Result = new ExportDialogResult(
            Confirmed: true,
            Scope: _scopeChapter.IsChecked == true ? ExportScope.CurrentChapter
                 : _scopeVolume.IsChecked == true ? ExportScope.CurrentVolume
                 : ExportScope.All,
            Markdown: markdown,
            Encoding: markdown || _encodingUtf8.IsChecked == true ? ExportTextEncoding.Utf8 : ExportTextEncoding.Gb18030,
            TargetPath: path);
        DialogResult = true;
    }

    private Border MakeDialogShell(UIElement inner)
    {
        var border = new Border { Margin = new Thickness(24), Child = inner };
        border.SetResourceReference(StyleProperty, "MoDialogBorderStyle");
        return border;
    }

    private static TextBlock MakeText(string text, string styleKey)
    {
        var textBlock = new TextBlock { Text = text };
        textBlock.SetResourceReference(FrameworkElement.StyleProperty, styleKey);
        return textBlock;
    }
}
