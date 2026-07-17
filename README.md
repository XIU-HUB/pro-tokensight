# Codex 额度桌面小工具

一个原生 Windows 悬浮小工具，实时显示当前 Codex 额度、剩余百分比和重置倒计时。

## 直接使用

双击 [`dist/CodexQuotaWidget.exe`](dist/CodexQuotaWidget.exe) 即可运行。需要先安装 Codex CLI 或 Codex 桌面端，并完成账号登录。

小工具会：

- 监听 Codex 的额度更新事件，并每 60 秒做一次兜底同步；
- 显示当前套餐、各额度窗口剩余比例及本地时间倒计时；
- 保留最后一次成功数据，断线后自动重连；
- 鼠标移入立即展开，移出后立即自动折叠为额度摘要条；
- 展开后可从标题、额度卡片或页脚拖动，右上角按钮仍保持正常点击；
- 折叠条可以贴近工作区右侧和底部，展开时会自动向屏幕内侧延伸；
- 支持始终置顶、托盘显隐、单实例和开机启动；
- 只通过本机 `codex app-server` 读取额度，不读取、保存或记录登录令牌。

关闭按钮会把小工具隐藏到系统托盘。要完全退出，请右键托盘图标并选择“退出”。

折叠条会显示当前套餐、所有额度窗口中的最低剩余百分比和同步状态。从折叠条开始拖动时，小工具会先展开再跟随鼠标移动。

## 隐私、安全与项目声明

- 本项目自身不实现对外网络请求，只通过本机启动的 `codex app-server` 获取额度信息；Codex CLI 或 Codex 桌面端自身的登录、网络通信和数据处理仍遵循其各自的服务条款与隐私政策。
- 小工具不会读取、保存或记录 Codex 登录令牌。它只在 `%LOCALAPPDATA%\CodexQuotaWidget\settings.json` 保存窗口位置和“始终置顶”状态；启用开机启动时，会在当前用户的 Windows `Run` 注册表项中登记程序路径。两处均不保存额度响应或账号凭据。
- 窗口会直接显示套餐、额度百分比、重置时间以及可能存在的附加额度余额。屏幕共享、直播或截图前请隐藏或退出小工具，以免无意披露账号用量信息。
- 本项目是社区维护的非官方工具，与 OpenAI 无隶属、授权、背书或赞助关系。Codex 和 OpenAI 是其各自权利人的商标。

如果发现安全漏洞，请按照 [`SECURITY.md`](SECURITY.md) 通过私密渠道报告，不要在公开 Issue 中提交令牌、完整环境变量、原始 `app-server` 响应或其他敏感信息。

## 随 Codex 自动启动

`CodexQuotaWidget.exe --launch-codex` 会通过 Windows 稳定的 Codex 应用 ID 启动桌面端，然后运行额度小工具。小工具已有单实例保护，重复点击不会产生多个实例。

运行下列脚本会备份桌面原有的 `Codex.lnk`，再将它替换为“Codex + 额度小工具”启动器：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\InstallCodexLauncherShortcut.ps1
```

原快捷方式会保存为桌面的 `Codex (Original).lnk`。这种方式精确对应“点击 Codex 同时启动小工具”；如果从开始菜单或任务栏的原始 Codex 入口启动，则不会经过该包装器。

## 重新构建

运行已编译的 EXE 只需要 Windows 上的 .NET Framework 4.7.2 或更高版本。重新构建需要对应的 .NET Framework 4.7.2 Developer Pack，但不需要 NuGet、Node.js 或 .NET SDK：

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

清理后重新构建：

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Clean
```

运行真实额度协议烟测：

```powershell
powershell -ExecutionPolicy Bypass -File .\test.ps1
```

### 从源码构建与验证

建议从可信来源获取源码、检查变更后在本机运行 `build.ps1 -Clean`。构建结果位于 `dist` 目录；当前仓库附带的预编译 EXE 未进行 Authenticode 签名，Windows SmartScreen 因此可能显示未知发布者提示。对来源或完整性有疑问时，请不要绕过系统警告，改为自行从已检查的源码构建。

`test.ps1` 会连接当前用户已经登录的本机 Codex 服务执行真实协议烟测，不适合在含有未知脚本的环境或共享 CI 凭据中运行。提交构建或测试日志前请先脱敏。

本项目采用 [MIT License](LICENSE)。

## 常见问题

- 显示“未找到可用的 Codex”：确认终端里可以运行 `codex --version`。
- 显示“请确认 Codex 已登录”：在终端执行 `codex login`，登录完成后点小工具右上角刷新。
- 使用自定义 Codex 可执行文件：设置环境变量 `CODEX_QUOTA_CODEX_PATH` 为 `codex.exe` 或 `codex.cmd` 的完整路径。
- 开机启动失效：移动 EXE 后，请在托盘菜单里先关闭再重新开启“开机启动”。
