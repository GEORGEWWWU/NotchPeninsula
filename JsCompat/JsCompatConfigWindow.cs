using System.Globalization;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

// WinForms 也在这个进程里（UseWindowsForms=true），以下类型两边同名，这里统一钉死用 WPF 的。
using Application = System.Windows.Application;
using DropShadowEffect = System.Windows.Media.Effects.DropShadowEffect;
using RectangleGeometry = System.Windows.Media.RectangleGeometry;
using Rect = System.Windows.Rect;
using Colors = System.Windows.Media.Colors;
using SystemColors = System.Windows.SystemColors;
using Border = System.Windows.Controls.Border;
using ComboBox = System.Windows.Controls.ComboBox;
using Cursors = System.Windows.Input.Cursors;
using Orientation = System.Windows.Controls.Orientation;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using FontWeights = System.Windows.FontWeights;
using Grid = System.Windows.Controls.Grid;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using MessageBox = System.Windows.MessageBox;
using MouseButtonState = System.Windows.Input.MouseButtonState;
using ScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility;
using ScrollViewer = System.Windows.Controls.ScrollViewer;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using StackPanel = System.Windows.Controls.StackPanel;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using TextWrapping = System.Windows.TextWrapping;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace NotchPeninsula.JsCompat;

/// <summary>
/// 岛仔插件设置项编辑窗。照岛仔自己的设置页排：上面一个启用开关，下面按清单里的
/// <c>settings</c> schema 逐项生成控件（text / date / switch / choice / number / list）。
///
/// <para><b>为什么单独开窗：</b>NPS 设置中心是 Skia 自绘的，塞不下任意 schema 的表单；
/// 而且插件清单是外部输入，字段可以随时变。用 WPF 现成控件生成一张表单，比在自绘体系里
/// 造一套「输入框 / 日期选择器 / 下拉框」省事得多，也不会把主窗口的渲染循环拖慢。</para>
///
/// <para><b>保存落在哪：</b><c>plugins\js\_state\&lt;id&gt;.settings.json</c>，下次 refresh 时
/// 由 <see cref="JsCompatService.BuildInput"/> 原样喂给脚本 —— 和岛仔的 settings 语义一致。</para>
/// </summary>
internal sealed class JsCompatConfigWindow : Window
{
    private static readonly Brush Bg = new SolidColorBrush(Color.FromRgb(0x1F, 0x1F, 0x1F));
    private static readonly Brush CardBg = new SolidColorBrush(Color.FromRgb(0x28, 0x28, 0x28));
    private static readonly Brush FieldBg = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33));
    private static readonly Brush LineBrush = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3A));
    private static readonly Brush TextBrush = new SolidColorBrush(Color.FromRgb(0xEB, 0xEB, 0xEB));
    private static readonly Brush SubTextBrush = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A));
    private static readonly Brush AccentBrush = new SolidColorBrush(Color.FromRgb(0x4C, 0x9A, 0xFF));

    private readonly JsCompatEntry _entry;
    private readonly Dictionary<string, Func<JsonNode?>> _readers = new(StringComparer.Ordinal);

    public JsCompatConfigWindow(JsCompatEntry entry)
    {
        _entry = entry;

        Title = entry.Name + " · 设置";
        Width = 560;
        Height = 680;
        MinWidth = 420;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        // 自绘圆角必须是透明窗口：WindowStyle=None 的默认窗口是直角，边缘会显生硬。
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Foreground = TextBrush;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        FontSize = 13;

        Content = BuildRoot();
    }

    private FrameworkElement BuildRoot()
    {
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 标题栏
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 底部按钮

        root.Children.Add(BuildTitleBar());

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(16, 8, 10, 8),
            Content = BuildBody(),
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        var footer = BuildFooter();
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        // 阴影需要 10px 的透明留白，所以外层 Border 往里缩一圈；圆角 10 与 NPS 面板口径接近。
        var shell = new Border
        {
            Margin = new Thickness(10),
            CornerRadius = new CornerRadius(10),
            Background = Bg,
            BorderBrush = LineBrush,
            BorderThickness = new Thickness(1),
            Child = root,
            Effect = new DropShadowEffect
            {
                BlurRadius = 18,
                ShadowDepth = 3,
                Direction = 270,
                Opacity = 0.55,
                Color = Colors.Black,
            },
        };

        // 透明窗口下 Border 的圆角不会自动裁子元素：用 Clip 兜住，免得滚动内容从圆角外漏出来。
        shell.SizeChanged += (_, e) =>
        {
            shell.Clip = new RectangleGeometry(
                new Rect(0, 0, e.NewSize.Width, e.NewSize.Height), 10, 10);
        };

        return shell;
    }

    private FrameworkElement BuildTitleBar()
    {
        var bar = new Grid { Height = 44, Background = Brushes.Transparent };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var title = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16, 0, 0, 0),
        };
        title.Children.Add(new TextBlock
        {
            Text = _entry.Name,
            FontWeight = FontWeights.SemiBold,
            FontSize = 14,
            Foreground = TextBrush,
        });
        if (_entry.Package.Version.Length > 0)
        {
            title.Children.Add(new TextBlock
            {
                Text = "  v" + _entry.Package.Version,
                FontSize = 11,
                Foreground = SubTextBrush,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        bar.Children.Add(title);

        var close = new Button
        {
            Content = "\uE711",
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 11,
            Width = 44,
            Height = 32,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = SubTextBrush,
            Cursor = Cursors.Hand,
            ToolTip = "关闭",
        };
        close.Click += (_, _) => Close();
        Grid.SetColumn(close, 1);
        bar.Children.Add(close);

        bar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        };

        return bar;
    }

    private FrameworkElement BuildBody()
    {
        var panel = new StackPanel { Margin = new Thickness(0, 4, 0, 8) };

        // ── 启用开关 ──
        var enableRow = Row("启用插件", "关掉后停止刷新，岛上内容也会撤下");
        var enableSwitch = Switch(_entry.Enabled);
        enableSwitch.Click += (_, _) => JsCompatService.Instance.SetEnabled(_entry.Id, enableSwitch.IsChecked == true);
        ((Grid)enableRow).Children.Add(PlaceRight(enableSwitch));
        panel.Children.Add(Card(enableRow));

        var defs = _entry.Package.Settings;
        if (defs.Count == 0)
        {
            panel.Children.Add(SectionTitle("设置"));
            panel.Children.Add(Card(new TextBlock
            {
                Text = "这个插件没有可配置项。",
                Foreground = SubTextBrush,
                Margin = new Thickness(0, 2, 0, 2),
            }));
            return panel;
        }

        var values = JsCompatService.Instance.GetSettingValues(_entry);

        panel.Children.Add(SectionTitle("设置"));
        foreach (var def in defs)
        {
            JsonNode? current = values[def.Key];
            panel.Children.Add(Card(BuildField(def, current)));
        }

        return panel;
    }

    private FrameworkElement BuildField(IslandSettingDef def, JsonNode? current)
    {
        string key = def.Key;
        string type = def.Type.ToLowerInvariant();
        string raw = NodeText(current) is { Length: > 0 } r ? r : def.Default;

        if (def.IsSwitch)
        {
            bool on = raw.Equals("true", StringComparison.OrdinalIgnoreCase)
                      || (current is JsonValue bv && bv.TryGetValue<bool>(out var b) && b);
            var sw = Switch(on);
            _readers[key] = () => JsonValue.Create(sw.IsChecked == true);
            var row = Row(def.Label, "");
            ((Grid)row).Children.Add(PlaceRight(sw));
            return row;
        }

        if (type == "choice" && def.Choices.Count > 0)
        {
            var combo = new ComboBox
            {
                MinWidth = 180,
                Background = FieldBg,
                Foreground = TextBrush,
                BorderBrush = LineBrush,
                Padding = new Thickness(6, 3, 6, 3),
            };

            // 默认 ComboBox 的下拉项和弹层用的是系统浅色（白底浅字，几乎看不见）。
            // 覆盖这几个系统色键，等于给内置模板换一套深色皮肤，不用重写 ControlTemplate。
            combo.Resources[SystemColors.WindowBrushKey] = FieldBg;
            combo.Resources[SystemColors.ControlBrushKey] = FieldBg;
            combo.Resources[SystemColors.ControlTextBrushKey] = TextBrush;
            combo.Resources[SystemColors.HighlightBrushKey] = AccentBrush;
            combo.Resources[SystemColors.HighlightTextBrushKey] = Brushes.White;
            combo.Resources[SystemColors.InactiveSelectionHighlightBrushKey] = FieldBg;
            combo.Resources[SystemColors.InactiveSelectionHighlightTextBrushKey] = TextBrush;
            int selected = 0;
            for (int i = 0; i < def.Choices.Count; i++)
            {
                combo.Items.Add(def.Choices[i].Label);
                if (string.Equals(def.Choices[i].Value, raw, StringComparison.OrdinalIgnoreCase)) selected = i;
            }
            combo.SelectedIndex = selected;
            _readers[key] = () => JsonValue.Create(def.Choices[Math.Max(0, combo.SelectedIndex)].Value);

            var row = Row(def.Label, "");
            ((Grid)row).Children.Add(PlaceRight(combo));
            return row;
        }

        if (type == "list")
        {
            var box = Editor(raw, multiline: true, height: 84);
            _readers[key] = () =>
            {
                string text = box.Text.Trim();
                if (text.Length == 0) return new JsonArray();
                return JsonNode.Parse(text) ?? new JsonArray();
            };

            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = def.Label,
                Foreground = TextBrush,
                Margin = new Thickness(0, 0, 0, 6),
            });
            stack.Children.Add(box);
            stack.Children.Add(new TextBlock
            {
                Text = def.MaxItems > 0 ? $"JSON 数组，最多 {def.MaxItems} 项" : "JSON 数组",
                Foreground = SubTextBrush,
                FontSize = 11,
                Margin = new Thickness(0, 4, 0, 0),
            });
            return stack;
        }

        var field = Editor(raw, multiline: false, height: 0);
        if (type is "date")
            field.ToolTip = "形如 2026-12-31";
        else if (type is "color")
            field.ToolTip = "颜色名或 #RRGGBB";

        _readers[key] = () =>
        {
            string text = field.Text.Trim();
            if (type == "number" && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
                return JsonValue.Create(n);
            return JsonValue.Create(text);
        };

        var line = Row(def.Label, HintFor(def));
        ((Grid)line).Children.Add(PlaceRight(field));
        return line;
    }

    private static string HintFor(IslandSettingDef def)
        => def.Type.ToLowerInvariant() switch
        {
            "date" => "日期",
            "number" => "数字",
            "icon" => "图标名",
            "color" => "颜色",
            _ => "",
        };

    private FrameworkElement BuildFooter()
    {
        var bar = new Grid { Margin = new Thickness(16, 8, 16, 14) };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var save = Button("保存", primary: true);
        save.Click += (_, _) => Save();
        Grid.SetColumn(save, 1);
        bar.Children.Add(save);

        var cancel = Button("取消", primary: false);
        cancel.Margin = new Thickness(8, 0, 0, 0);
        cancel.Click += (_, _) => Close();
        Grid.SetColumn(cancel, 2);
        bar.Children.Add(cancel);

        return bar;
    }

    private void Save()
    {
        var values = new JsonObject();
        foreach (var (key, read) in _readers)
        {
            try { values[key] = read(); }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"「{key}」的值无法解析：{ex.Message}", "设置",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        if (!JsCompatService.Instance.SaveSettingValues(_entry.Id, values))
        {
            MessageBox.Show(this, "保存失败，日志里会有详细信息。", "设置",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        Close();
    }

    // ---- 小控件工厂（统一深色，免得到处重复设属性）----

    private static FrameworkElement Card(FrameworkElement child)
        => new Border
        {
            Background = CardBg,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 8),
            Child = child,
        };

    private static FrameworkElement SectionTitle(string text)
        => new TextBlock
        {
            Text = text,
            Foreground = SubTextBrush,
            FontSize = 12,
            Margin = new Thickness(4, 8, 0, 8),
        };

    private static FrameworkElement Row(string label, string hint)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(new TextBlock { Text = label, Foreground = TextBrush, TextWrapping = TextWrapping.Wrap });
        if (hint.Length > 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = hint,
                Foreground = SubTextBrush,
                FontSize = 11,
                Margin = new Thickness(0, 2, 0, 0),
            });
        }
        grid.Children.Add(stack);
        return grid;
    }

    private static FrameworkElement PlaceRight(FrameworkElement child)
    {
        child.HorizontalAlignment = HorizontalAlignment.Right;
        child.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(child, 1);
        return child;
    }

    private static TextBox Editor(string text, bool multiline, double height)
    {
        var box = new TextBox
        {
            Text = text,
            MinWidth = 180,
            Background = FieldBg,
            Foreground = TextBrush,
            BorderBrush = LineBrush,
            CaretBrush = TextBrush,
            Padding = new Thickness(8, 5, 8, 5),
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        if (multiline)
        {
            box.AcceptsReturn = true;
            box.TextWrapping = TextWrapping.Wrap;
            box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            box.Height = height;
            box.FontFamily = new FontFamily("Consolas");
            box.FontSize = 12;
        }
        return box;
    }

    private static CheckBox Switch(bool value)
        => new()
        {
            IsChecked = value,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = TextBrush,
            Cursor = Cursors.Hand,
        };

    private static Button Button(string text, bool primary)
    {
        var button = new Button
        {
            Content = text,
            MinWidth = 84,
            Height = 32,
            Background = primary ? AccentBrush : FieldBg,
            Foreground = primary ? Brushes.White : TextBrush,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal,
            Padding = new Thickness(14, 0, 14, 0),
        };
        return button;
    }

    private static string NodeText(JsonNode? node)
    {
        if (node is not JsonValue v) return "";
        if (v.TryGetValue<string>(out var s)) return s;
        if (v.TryGetValue<bool>(out var b)) return b ? "true" : "false";
        if (v.TryGetValue<double>(out var d)) return d.ToString("0.####", CultureInfo.InvariantCulture);
        if (v.TryGetValue<int>(out var i)) return i.ToString(CultureInfo.InvariantCulture);
        return "";
    }

    /// <summary>打开某个包的设置窗（宿主 UI 线程调用）。</summary>
    public static void Show(JsCompatEntry entry)
    {
        var win = new JsCompatConfigWindow(entry);

        var owner = Application.Current?.MainWindow;
        if (owner != null && !ReferenceEquals(owner, win) && owner.IsLoaded)
        {
            win.Owner = owner;
            win.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }

        win.ShowDialog();
    }
}
