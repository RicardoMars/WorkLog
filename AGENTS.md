# WorkLog 工作日志 — 项目约定

Windows 桌面便签小工具（吸附桌面、回车即存、托盘常驻、周/月汇总导出 Markdown）。
完全独立项目，与 `D:\OpenCode` 下其他项目零耦合；样式全部自绘，不引入第三方 UI 库。

## 构建 / 运行

- 构建（Debug）：`dotnet build WorkLog.sln -c Debug`
- 运行：`dotnet run --project WorkLog`
- 发布（可选）：`dotnet publish WorkLog -c Release`

## 测试

- 运行全部测试：`dotnet test WorkLog.Tests`
- 测试项目引用主项目（`net8.0-windows` TFM 必须，引用 WPF 程序集依赖 windows 目标框架）。
- 测试不得依赖真实 `%APPDATA%`；一律使用临时文件库并在测试后删除。

## 数据 / 设置路径

- SQLite 数据库：`%APPDATA%\WorkLog\worklog.db`（目录不存在时先 `Directory.CreateDirectory`）
- 设置文件：`%APPDATA%\WorkLog\settings.json`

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
- `tools\smoke.ps1`：GUI 冒烟验证工具（截图 / 像素采样 / SendKeys / UIA），各 GUI todo 的验收依据
  （在后续 todo 中创建）。
- 注意：`.ps1` 脚本须保持 ASCII 编码（PowerShell 5.1 按 ANSI 解析无 BOM 文件），注释用英文。

## Git

- 独立仓库（本目录），每 todo 一个提交；`bin/`、`obj/`、`.vs/` 绝不入库（`.gitignore` 已配置）。
