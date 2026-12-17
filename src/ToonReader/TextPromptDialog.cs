using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ToonReader;

/// <summary>深色主题的多行文本输入框（书签备注）。返回 null 表示取消。</summary>
public static class TextPromptDialog
{
    public static string? Show(Window? owner, string title, string message, string initialText = "",
        bool multiline = true, string confirmText = "保存")
    {
        var win = new Window
        {
            Title = title,
            Width = 560,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            WindowStartupLocation = owner is not null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Owner = owner,
            Background = new SolidColorBrush(Color.FromRgb(0x16, 0x1A, 0x22)),
            Foreground = Brushes.White,
        };

        var root = new Grid { Margin = new Thickness(20, 16, 20, 16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var msg = new TextBlock
        {
            Text = message,
            Foreground = new SolidColorBrush(Color.FromRgb(0xC9, 0xD2, 0xE0)),
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
        };
        Grid.SetRow(msg, 0);
        root.Children.Add(msg);

        var box = new TextBox
        {
            Text = initialText,
            FontSize = 14,
            Padding = new Thickness(9, 7, 9, 7),
            Background = new SolidColorBrush(Color.FromRgb(0x0F, 0x13, 0x1A)),
            Foreground = Brushes.White,
            CaretBrush = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x3A, 0x48, 0x5E)),
            BorderThickness = new Thickness(1),
            AcceptsReturn = multiline,
            TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            MinHeight = multiline ? 128 : 34,
            MaxLength = 4000,
            VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
        };
        Grid.SetRow(box, 1);
        root.Children.Add(box);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0),
        };
        var cancel = MakeButton("取消", false);
        var ok = MakeButton(confirmText, true);
        ok.IsDefault = false;
        cancel.Margin = new Thickness(0, 0, 8, 0);
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        Grid.SetRow(buttons, 2);
        root.Children.Add(buttons);
        win.Content = root;

        cancel.Click += (_, _) => { win.DialogResult = false; };
        ok.Click += (_, _) => { win.DialogResult = true; };
        win.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                win.DialogResult = false;
                e.Handled = true;
            }
            else if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                win.DialogResult = true;
                e.Handled = true;
            }
            else if (e.Key == Key.Enter && !multiline && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            {
                win.DialogResult = true;
                e.Handled = true;
            }
        };
        win.Loaded += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
        };
        bool? result = win.ShowDialog();
        return result == true ? box.Text : null;
    }

    private static Button MakeButton(string text, bool primary)
    {
        var style = new Style(typeof(Button));
        style.Setters.Add(new Setter(Control.BackgroundProperty,
            new SolidColorBrush(primary ? Color.FromRgb(0x3E, 0x7F, 0xC0) : Color.FromRgb(0x24, 0x2B, 0x38))));
        style.Setters.Add(new Setter(Control.ForegroundProperty, Brushes.White));
        style.Setters.Add(new Setter(Control.BorderBrushProperty,
            new SolidColorBrush(primary ? Color.FromRgb(0x5B, 0x9D, 0xDD) : Color.FromRgb(0x42, 0x4E, 0x62))));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(16, 6, 16, 6)));
        style.Setters.Add(new Setter(Control.MinWidthProperty, 84.0));
        style.Setters.Add(new Setter(Control.FontSizeProperty, 13.0));
        style.Setters.Add(new Setter(FrameworkElement.CursorProperty, Cursors.Hand));
        style.Setters.Add(new Setter(Control.FocusVisualStyleProperty, null));

        var tpl = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.Name = "bd";
        bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        bd.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        bd.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        cp.SetValue(FrameworkElement.MarginProperty, new TemplateBindingExtension(Control.PaddingProperty));
        cp.SetValue(ContentPresenter.RecognizesAccessKeyProperty, true);
        bd.AppendChild(cp);
        tpl.VisualTree = bd;
        style.Setters.Add(new Setter(Control.TemplateProperty, tpl));
        return new Button { Content = text, Style = style };
    }
}
