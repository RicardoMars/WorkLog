using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WorkLog.Services;
// WPF + WinForms 双启用：隐式 using 带入 System.Drawing/System.Windows.Forms，按项目约定用别名消歧。
using Application = System.Windows.Application;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;

namespace WorkLog.Views;

/// <summary>
/// 卡片多层背景合成（todo 17 界面美化 B）。三层结构（自底向上）：
///   1. 底层——背景图片按 BackgroundCrop（归一化裁剪）+ BackgroundFit（填充方式）渲染；
///      元素 Opacity = CardOpacity（滑块语义：卡片"不透明程度"——越低越透、桌面越可见）；
///      无背景图 / 路径无效 / 文件缺失 / 非图片文件时回退主题渐变（绝不抛异常、绝不崩溃）。
///   2. 中层——黑色半透明遮罩（可读性压暗）。遮罩上限钳制在 25%：
///      数学上遮罩层只会抬高合成 alpha（遮罩 = 1-CardOpacity 在低不透明度时反而让卡片更实），
///      故底层 Opacity 承担透明度方向（越低越透），遮罩固定 ≤ 25% 保证方向单调且文字可读。
///   3. 上层——窗口原有内容（文字/控件不透明，不随卡片透明度变化）。
/// 三窗口（MainWidget / SummaryWindow / SettingsWindow）共用同一 Apply 入口；
/// 主题深/浅继续作用于渐变兜底（App.OnStartup 已按 settings.Theme 覆盖资源 key）。
/// </summary>
public static class CardBackground
{
    /// <summary>遮罩压暗上限（25%）：再高会掩盖透明度方向（见类注释）。</summary>
    private const double ShadeCap = 0.25;

    /// <summary>
    /// 收起态顶部过渡色缓存（todo 18）：背景图加载成功后从图片顶部区域提取一次，
    /// 无背景图 / 提取失败时为 null（渐变兜底可自由收缩，无需切换）。
    /// 注意：Apply 为三窗口共用静态方法，后调用的窗口会覆盖本静态值——依赖方
    /// （MainWidget）必须经 Apply 的 out 参数取自己 settings 对应的顶部色，勿依赖此静态值。
    /// </summary>
    public static SolidColorBrush? TopColorBrush { get; private set; }

    /// <summary>
    /// 把多层背景应用到卡片的两个层 Border 上（XAML 中位于内容层之下、CardBorder 之内，
    /// x:Name=CardImageLayer / CardShadeLayer）。调用时机：窗口构造后（settings 已加载）。
    /// 四参重载额外输出本 settings 对应的收起态顶部过渡色（无背景图/失败为 null）。
    /// </summary>
    public static void Apply(Border imageLayer, Border shadeLayer, SettingsData settings)
    {
        Apply(imageLayer, shadeLayer, settings, out _);
    }

    /// <summary>
    /// 同上，带 out 顶部过渡色（todo 18）：MainWidget 用它取得自己 settings 的顶部色
    /// （三窗口共用静态 Apply，静态缓存会被其他窗口覆盖，故经 out 参数交付）；
    /// SummaryWindow/SettingsWindow 用三参重载忽略该值。
    /// </summary>
    public static void Apply(Border imageLayer, Border shadeLayer, SettingsData settings, out SolidColorBrush? topColor)
    {
        imageLayer.Background = BuildBackgroundBrush(settings, out topColor);
        TopColorBrush = topColor;
        // 底层不透明度 = 卡片不透明度（滑块语义）：50% → 底图/渐变以半透明透出桌面。
        imageLayer.Opacity = Math.Clamp(settings.CardOpacity, 0.50, 0.95);
        shadeLayer.Background = new SolidColorBrush(Colors.Black);
        // 遮罩 = min(25%, 1-CardOpacity)：默认 75% → 25% 黑；再钳制防手改 settings.json 极端值。
        // 上限封顶后，合成 alpha = a_base + (1-a_base)*shade 随 CardOpacity 严格单调
        // （越低越透），文字可读性由 ≤25% 压暗 + 渐变深色共同保证。
        shadeLayer.Opacity = Math.Clamp(Math.Min(ShadeCap, 1.0 - settings.CardOpacity), 0.05, ShadeCap);
    }

    /// <summary>
    /// 丙烯酸生效分支（DWM 模糊 + 主题 tint 由 CardBorder.Background 承担）：
    /// 清空两层，让模糊桌面 + tint 直接透出——与 todo 4/15/16 的既有丙烯酸外观完全一致，
    /// 否则图/渐变层会盖住模糊。三窗口在 TryEnableAcrylic 成功分支调用。
    /// </summary>
    public static void ApplyAcrylic(Border imageLayer, Border shadeLayer)
    {
        imageLayer.Background = null;
        imageLayer.Opacity = 1;
        shadeLayer.Background = null;
        shadeLayer.Opacity = 0;
    }

    /// <summary>底层刷：背景图片（裁剪+填充）→ 任何失败回退主题渐变；out 为对应顶部过渡色。</summary>
    private static Brush BuildBackgroundBrush(SettingsData settings, out SolidColorBrush? topColor)
    {
        if (!string.IsNullOrWhiteSpace(settings.BackgroundImagePath)
            && TryLoadImage(settings.BackgroundImagePath) is { } bitmap)
        {
            topColor = ExtractTopColor(bitmap, settings);
            return BuildImageBrush(bitmap, settings);
        }
        topColor = null;
        // 主题渐变兜底：FindResource 在窗口解析时已取到当前主题（深/浅）变体。
        return Application.Current.Resources["CardGradientBrush"] as Brush
               ?? new SolidColorBrush(Color.FromArgb(0xD6, 0x21, 0x2B, 0x36));
    }

    /// <summary>
    /// 提取图片顶部区域的单一过渡色（todo 18 收起态背景）：取裁剪区顶边向下约 4% 高度、
    /// 多行像素平均（非单像素——单行可能落在边缘/噪点），返回冻结的 SolidColorBrush。
    /// 基于裁剪区顶边提取（与 BuildImageBrush 同源解析）：展开态卡片顶缘显示的就是裁剪区
    /// 顶部，收起态单色与该处衔接视觉才连续（"滑出/滑入"）。任何失败（空图/越界/非 Bgra32
    /// 可转换格式/CopyPixels 异常）返回 null——调用方回退渐变，绝不崩溃。
    /// </summary>
    private static SolidColorBrush? ExtractTopColor(BitmapImage bitmap, SettingsData settings)
    {
        try
        {
            int pw = bitmap.PixelWidth;
            int ph = bitmap.PixelHeight;
            if (pw <= 0 || ph <= 0)
            {
                return null;
            }
            // 与 BuildImageBrush 同源的裁剪矩形，并与全图取交集钳制（防手改 settings.json 越界）。
            var crop = new Rect(0, 0, 1, 1);
            if (SettingsData.TryParseCrop(settings.BackgroundCrop, out double cx, out double cy, out double cw, out double ch))
            {
                crop = new Rect(cx, cy, cw, ch);
            }
            crop.Intersect(new Rect(0, 0, 1, 1));
            if (crop.IsEmpty)
            {
                return null;
            }
            int x0 = Math.Clamp((int)Math.Floor(crop.X * pw), 0, pw - 1);
            int x1 = Math.Clamp((int)Math.Ceiling((crop.X + crop.Width) * pw), x0 + 1, pw);
            int y0 = Math.Clamp((int)Math.Floor(crop.Y * ph), 0, ph - 1);
            int y1 = Math.Clamp((int)Math.Ceiling((crop.Y + crop.Height) * ph), y0 + 1, ph);
            // 顶部约 4% 高度（至少 1 行）——多行平均抗噪。
            int rows = Math.Max(1, (int)Math.Round((y1 - y0) * 0.04));
            rows = Math.Min(rows, y1 - y0);
            if (rows <= 0)
            {
                return null;
            }
            // 统一转 Bgra32：索引/灰度等格式的 CopyPixels 字节序不可信，先归一化。
            var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
            converted.Freeze();
            const int bpp = 4;   // Bgra32 = 每像素 4 字节（B,G,R,A 字节序）
            int stride = pw * bpp;
            var buffer = new byte[stride * rows];
            converted.CopyPixels(new Int32Rect(0, y0, pw, rows), buffer, stride, 0);

            long r = 0, g = 0, b = 0, n = 0;
            for (int y = 0; y < rows; y++)
            {
                int line = y * stride;
                for (int x = x0; x < x1; x++)
                {
                    int i = line + x * bpp;
                    b += buffer[i];
                    g += buffer[i + 1];
                    r += buffer[i + 2];
                    n++;
                }
            }
            if (n == 0)
            {
                return null;
            }
            var brush = new SolidColorBrush(Color.FromRgb((byte)(r / n), (byte)(g / n), (byte)(b / n)));
            brush.Freeze();
            return brush;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 加载图片（BitmapImage）：OnLoad 立即解码并释放文件句柄（背景图文件可随时被替换）；
    /// IgnoreImageCache 保证同名文件内容变化后重载生效。任何失败（路径无效/非图片/读取
    /// 失败）返回 null——调用方回退渐变。
    /// </summary>
    public static BitmapImage? TryLoadImage(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            bitmap.UriSource = new Uri(path, UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 裁剪 + 填充的 ImageBrush：Viewbox（Absolute=图片像素坐标）= 归一化裁剪矩形映射
    /// （"0,0,1,1" = 全图，裁剪不拉伸变形——先切后铺）；Stretch/Viewport/TileMode 按填充方式：
    ///   fill   = Fill 铺满（拉伸变形）；fit = Uniform 完整显示（留边）；
    ///   center = None 原始像素大小居中；tile = 每个 tile 等于裁剪区原始像素大小、Tile 平铺
    ///   （裁剪区像素级 1:1 重复，多块重复效果）。
    /// </summary>
    private static ImageBrush BuildImageBrush(BitmapImage bitmap, SettingsData settings)
    {
        var crop = new Rect(0, 0, 1, 1);
        if (SettingsData.TryParseCrop(settings.BackgroundCrop, out double cx, out double cy, out double cw, out double ch))
        {
            crop = new Rect(cx, cy, cw, ch);
        }
        double pw = bitmap.PixelWidth;
        double ph = bitmap.PixelHeight;
        var viewbox = new Rect(crop.X * pw, crop.Y * ph, crop.Width * pw, crop.Height * ph);

        var brush = new ImageBrush(bitmap)
        {
            Viewbox = viewbox,
            ViewboxUnits = BrushMappingMode.Absolute,
        };
        switch (settings.BackgroundFit)
        {
            case "fit":
                brush.Stretch = Stretch.Uniform;
                brush.AlignmentX = AlignmentX.Center;
                brush.AlignmentY = AlignmentY.Center;
                break;
            case "center":
                brush.Stretch = Stretch.None;
                brush.AlignmentX = AlignmentX.Center;
                brush.AlignmentY = AlignmentY.Center;
                break;
            case "tile":
                // 平铺：viewport（Absolute）= 裁剪区像素尺寸，Stretch=Fill 把裁剪区 1:1
                // 映射进每个 tile，TileMode.Tile 让 tile 跨元素重复。
                brush.Stretch = Stretch.Fill;
                brush.TileMode = TileMode.Tile;
                brush.ViewportUnits = BrushMappingMode.Absolute;
                brush.Viewport = new Rect(0, 0, viewbox.Width, viewbox.Height);
                break;
            default: // "fill"
                brush.Stretch = Stretch.Fill;
                break;
        }
        brush.Freeze();
        return brush;
    }
}
