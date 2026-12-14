# WorkLog 工作日志 — 项目约定

Windows 桌面便签小工具（吸附桌面、回车即存、托盘常驻、周/月汇总导出 Markdown）。
完全独立项目，与 `D:\OpenCode` 下其他项目零耦合；样式全部自绘，不引入第三方 UI 库。

## 构建 / 运行

- 构建（Debug）：`dotnet build WorkLog.sln -c Debug`
- 构建（Release，须 0 警告）：`dotnet build WorkLog.sln -c Release`
- 运行（Debug）：`dotnet run --project WorkLog`
- 运行（Release exe）：`D:\OpenCode\WorkLog\WorkLog\bin\Release\net8.0-windows\WorkLog.exe`
  （构建前必须先 `Stop-Process -Name WorkLog`——运行中实例锁定 exe 会致 MSB3021/MSB3027 构建失败）
- 调试参数：`WorkLog.exe --seed <json路径>`——预置数据专用：在单实例检查**之前**执行，
  用独立短生命周期 DB 连接逐条写入 `[{"ts":"2026-07-25 09:00:00","content":"上周条目"}]`
  后立即退出（不获取 Mutex、不弹窗口）；ts 为本地时间（容错 `T` 分隔符），损坏 JSON 写入 0 条不崩溃，
  文件缺失以非零退出码结束。正常启动无该参数则完全惰性。
- 发布（可选）：`dotnet publish WorkLog -c Release`

## 测试

- 运行全部测试：`dotnet test WorkLog.Tests`
- 测试项目引用主项目（`net8.0-windows` TFM 必须，引用 WPF 程序集依赖 windows 目标框架）。
- 测试不得依赖真实 `%APPDATA%`；一律使用临时文件库并在测试后删除。

## 数据 / 设置路径

- SQLite 数据库：`%APPDATA%\WorkLog\worklog.db`（目录不存在时先 `Directory.CreateDirectory`）
- 设置文件：`%APPDATA%\WorkLog\settings.json`（字段：Hotkey、WindowX/WindowY、AutoStart；
  缺失/损坏回退默认值并重建；AutoStart 是开机自启的唯一事实来源）
- 开机自启注册表：`HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 值 `WorkLog`（带引号的 exe 路径）
- 应用启动即自动重建上述目录/库/设置（冷启动无需人工干预）

## 代码约定（WPF + WinForms 双启用）

- `UseWPF=true` + `UseWindowsForms=true` 并存 ⇒ 大量类型二义性（`NotifyIcon`、`Application`、`MessageBox` 等）。
- **必须使用 using 别名**，例如：`using NotifyIcon = System.Windows.Forms.NotifyIcon;`
- **禁止整体 `using System.Windows.Forms;`**（`WinForms` 类型只经别名引入）。
- `Nullable=enable` + `ImplicitUsings=enable` 已启用，新代码必须遵循。

## 样式常量位置

- 全局样式常量（字体、强调色 `#4C9EFF`、卡片背景/投影、TextBox/Button 控件模板）统一放在
  `WorkLog\App.xaml` 的 `Application.Resources` 中，后续所有视图共享，禁止在各窗口 XAML 中重复硬编码。

## 工具脚本

- `tools\make_icon.ps1`：重新生成 `WorkLog\Assets\app.ico`（System.Drawing 自绘，多尺寸 16/32/48/256）。
- `tools\smoke.ps1`：GUI 冒烟验证工具，子命令：
  - `screenshot -Out <png> [-Region x,y,w,h]`：全虚拟屏或区域截图（物理像素）
  - `windowrect -Find <条件>`：UIA 定位窗口 → GetWindowRect，输出 `x,y,w,h` 物理像素矩形
  - `pixels -Image <png> -WindowRect x,y,w,h -Points "x,y@断言[; ...]" [-Avg N] [-CardStyle gradient|acrylic] [-BaseImage <baseline>] [-JsonOut <json>]`
    （断言：`alpha[lo,hi]` 相对局部桌面参考色加权推导、`~hex+-tol` 近似色、`|RGB|<=n` 对参考色逐通道差值；
    `-BaseImage` 用无窗口时的桌面截图作精确参考，抗花壁纸；参考色默认取采样点同 Y、卡片左缘外 24px 无投影带）
  - `sendkeys -Text "<载荷>"`：发送按键/文本（非 ASCII 自动走剪贴板粘贴；`{LWIN}d`/`{LWIN}b` 走 keybd_event）
  - `uia -Find <条件>`：UIA 定位窗口/控件；`uia -Invoke <条件>`：触发按钮/菜单项
    （条件：`Name:`/`AutomationId:`/`ClassName:`/`ProcessId:`/`Focused:true`）
  - `mouse -Move x,y | -Click [x,y] | -Drag x1,y1,x2,y2`：真实鼠标驱动（悬停/点击/拖动）
  - `zorder -Find <条件>`：EnumWindows 断言目标窗口为最后可见非桌面窗口
  - `setresolution -Width w -Height h | -Restore`：切换/还原显示分辨率（测试专用，用后必还原）
  - 脚本自带 DPI 前置（PER_MONITOR_AWARE_V2，失败回退并校验 100% 缩放），全程物理像素单一坐标空间。
- 注意：`.ps1` 脚本须保持 ASCII 编码（PowerShell 5.1 按 ANSI 解析无 BOM 文件），注释用英文。

## 版本管理

- **单一版本来源**：`WorkLog\WorkLog.csproj` 的 `<Version>`（SemVer `主.次.修订`）。
  `<AssemblyVersion>`、`<FileVersion>`、`<InformationalVersion>` 显式写出并手工同步为派生值
  （.NET 默认由 Version 派生，显式声明以明确约定，为 GitHub Release 打基础）。
- **SemVer 语义**：主版本 = 破坏性变更/重大重构；次版本 = 新功能；修订 = 修复/小改。
- **升级版本流程**：
  1. 改 csproj 的 `Version` / `AssemblyVersion` / `FileVersion` / `InformationalVersion`（四者同步）；
  2. `dotnet build WorkLog.sln -c Release` 验证 0 警告；
  3. `git tag -a vX.Y.Z -m "<说明>"`（annotated tag，指向当前 HEAD）；
  4. `git push --tags`（将来 GitHub Release 触发）。
- **git tag 约定**：`v{Version}`（如 `v0.1.0`），必须 annotated（`-a`）。
- **当前版本**：`0.7.0`（tag `v0.7.0`）。

## Git

- 独立仓库（本目录），每 todo 一个提交；`bin/`、`obj/`、`.vs/` 绝不入库（`.gitignore` 已配置）。
