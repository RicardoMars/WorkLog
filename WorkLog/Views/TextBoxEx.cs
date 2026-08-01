using System.Windows;

namespace WorkLog.Views;

/// <summary>
/// TextBox 附加占位文本属性（todo 15 设置中心）：全局 TextBox 模板中的占位符
/// 由该属性驱动（{Binding (TextBoxEx.Placeholder)}），使设置窗口等普通文本框
/// 不再误显示快速记录输入框的占位文案；未设置时占位文本为空、自然不可见。
/// </summary>
public static class TextBoxEx
{
    public static readonly DependencyProperty PlaceholderProperty = DependencyProperty.RegisterAttached(
        "Placeholder", typeof(string), typeof(TextBoxEx), new PropertyMetadata(string.Empty));

    public static string GetPlaceholder(DependencyObject obj) => (string)obj.GetValue(PlaceholderProperty);

    public static void SetPlaceholder(DependencyObject obj, string value) => obj.SetValue(PlaceholderProperty, value);
}
