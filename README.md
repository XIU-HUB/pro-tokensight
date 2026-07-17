# Codex 额度桌面小工具

一个原生 Windows 悬浮小工具，实时显示当前 Codex 额度、剩余百分比、重置倒计时和本地开发环境摘要。当前版本：**v2.0.0**。
有疑问发送至作者邮箱   1677415442@qq.com
## 直接使用

双击 [`dist/CodexQuotaWidget.exe`](dist/CodexQuotaWidget.exe) 即可运行。需要先安装 Codex CLI 或 Codex 桌面端，并完成账号登录。

小工具会：

- 监听 Codex 的额度更新事件，并每 5 秒做一次兜底同步；
- 显示当前套餐、各额度窗口剩余比例及本地时间倒计时；
- 保留最后一次成功数据，断线后自动重连；
- 鼠标移入立即展开，移出后立即自动折叠为额度摘要条；
- 悬停展开时显示仓库、分支、变更统计、GitHub CLI 状态和 Codex 后台连接状态，环境信息每 5 秒自动刷新；
- 展开后可从标题、额度卡片或页脚拖动，右上角按钮仍保持正常点击；
- 折叠条可以贴近工作区右侧和底部，展开时会自动向屏幕内侧延伸；
- 支持始终置顶、托盘显隐、单实例和开机启动；
- 只通过本机 `codex app-server` 读取额度，不读取、保存或记录登录令牌。

关闭按钮会把小工具隐藏到系统托盘。要完全退出，请右键托盘图标并选择“退出”。

折叠条会显示当前套餐、所有额度窗口中的最低剩余百分比和同步状态。从折叠条开始拖动时，小工具会先展开再跟随鼠标移动。

## 悬停环境信息（v2.0）

鼠标移入小工具后，展开区域会显示当前工作区的本地环境摘要：

- 仓库名称与当前分支；
- 工作区变更文件数，以及已跟踪文件的新增、删除行数；
- GitHub CLI 是否可用；
- 本机 `codex app-server` 的连接状态；
- 同一工作区最近活动的 Codex 任务名称，以及该任务的直接子任务数量；
- 任务入口来源（Codex 应用/IDE、CLI、`exec` 或 app-server）；
- 环境信息最近一次更新时间。

环境信息在启动时立即读取，之后每 5 秒自动刷新一次；每次从折叠状态展开时也会立即刷新，点击右上角刷新按钮同样会同时刷新额度和环境信息。Git/GitHub CLI 的发现结果与远程主机元数据会短时缓存，避免 5 秒刷新造成不必要的进程开销。小工具不会为了刷新这些信息连接额外的远程服务。

默认情况下，小工具会从自身所在位置附近寻找 Git 仓库。如果 EXE 不在需要观察的仓库中，可以设置可选环境变量 `CODEX_WIDGET_WORKSPACE`，值为目标工作区或仓库根目录的完整本地路径。例如：

```powershell
[Environment]::SetEnvironmentVariable(
    'CODEX_WIDGET_WORKSPACE',
    'D:\\Projects\\my-project',
    'User')
```

重新启动小工具后生效。该变量只决定本地 Git 信息的读取位置，不会改变 Codex 的工作区，也不会被写入项目文件。

Codex 没有向独立小工具公开“当前聚焦任务”。因此“最近任务”按工作区最近活动推断，并通过公开的 `thread/list` 元数据接口读取；子任务只统计该任务的直接子任务，不读取完成结果或消息正文。截图里的完整计划步骤、后台终端详情和附件/API 来源列表没有适合此用途的稳定接口，界面会提示在 Codex 内查看，不会扫描私有会话文件来补齐。

## 隐私、安全与项目声明

- 本项目自身不实现对外网络请求，只通过本机启动的 `codex app-server` 获取额度信息；Codex CLI 或 Codex 桌面端自身的登录、网络通信和数据处理仍遵循其各自的服务条款与隐私政策。
- 环境信息功能只读取所选工作区的本地 Git 元数据，例如仓库名称、分支、文件状态与增删行统计；它不读取仓库文件正文，不保存 Git 输出，也不会由本工具上传这些信息。GitHub CLI 一项只检查本机命令是否可用。
- 小工具通过本机 app-server 的公开 `thread/list` 接口、限定当前工作区并启用 `useStateDbOnly`，只读取最近任务名称、状态、入口来源与直接子任务数量；不读取 turns/items、计划正文、用户消息、子任务消息或附件内容，也不扫描 Codex 私有会话文件。
- 小工具不会读取、保存或记录 Codex 登录令牌。它只在 `%LOCALAPPDATA%\CodexQuotaWidget\settings.json` 保存窗口位置和“始终置顶”状态；启用开机启动时，会在当前用户的 Windows `Run` 注册表项中登记程序路径。两处均不保存额度响应或账号凭据。
- 窗口会直接显示套餐、额度百分比、重置时间、最近任务名称以及可能存在的附加额度余额。屏幕共享、直播或截图前请隐藏或退出小工具，以免无意披露账号或项目活动信息。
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
- 环境信息没有找到目标仓库：将 `CODEX_WIDGET_WORKSPACE` 设置为目标工作区或仓库根目录的完整本地路径，然后重新启动小工具。
- 开机启动失效：移动 EXE 后，请在托盘菜单里先关闭再重新开启“开机启动”。
