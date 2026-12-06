# Lumen

[English](README.md) · [下载](https://github.com/katzzy/Lumen/releases) · [MIT 许可证](LICENSE)

Lumen 是原生 Windows x64 串口与 SSH 终端，使用 C#、.NET 10 和 WPF 开发。每个标签页都有独立的连接、终端历史和会话设置。终端仿真使用随程序发布的 Windows x64 版 libghostty-vt。

## 安装

从 [GitHub Releases](https://github.com/katzzy/Lumen/releases) 下载安装版或 ZIP。运行 `setup.exe` 可为当前 Windows 用户安装 Lumen。使用 ZIP 时，先解压，再运行 `Lumen.exe`。

| 发布包 | 运行时 | 会话配置 |
| --- | --- | --- |
| `portable` 便携包 | 自带运行时 | 保存到程序目录下的 `data/sessions.json`，请解压到可写目录。 |
| `setup` 安装版 | 自带运行时 | 保存到 `%LOCALAPPDATA%/Lumen2/sessions.json`。 |
| `light` 轻量包 | 需要 .NET 10 Desktop Runtime（x64） | 保存到 `%LOCALAPPDATA%/Lumen2/sessions.json`。 |

Windows 系统要求见 [Microsoft 的 .NET 支持矩阵](https://learn.microsoft.com/dotnet/core/install/windows#supported-versions)。

## 快速开始

1. 点击 **+** 或按 **Ctrl+T** 新建串口或 SSH 会话。勾选 **Save for later** 后可从 **Saved sessions** 再次打开。点击 Lumen 图标返回启动页，可直接打开最近使用的已保存会话。
2. 使用串口时，先选择 COM 口和波特率。展开 **Advanced serial settings**，可在连接前调整数据位、校验、停止位、流控、DTR/RTS、编码、换行和自动重连。
3. 使用 SSH 时，输入主机、端口和用户名。也可从 **Session commands** 选择 **Open SSH in terminal**，再输入 `ssh user@host` 或 `ssh -p 10022 user@host`。首次连接时，先核对 SHA-256 主机密钥指纹再接受。已知主机密钥保存在会话配置旁的 `ssh-hosts.json`。保存的会话可复用地址与用户名，每次连接时输入密码。
4. 在启动页选择 **Try the memory demo**，即可用内存回环试用终端。

| 快捷键 | 操作 |
| --- | --- |
| Ctrl+Tab / Ctrl+W | 切换会话 / 关闭当前标签 |
| Ctrl+F | 搜索终端历史中的文本或十六进制字节 |
| Ctrl+Shift+C / Ctrl+Shift+V | 复制 / 粘贴 |
| Shift+Page Up / Shift+Page Down | 滚动终端历史 |

## 终端功能

SSH 连接成功后，点击标题栏的文件夹图标，或从 **Session commands** 中选择 **Remote files (SFTP)**。左右两栏分别浏览本机和服务器目录，选中文件后点击 **Upload** 或 **Download**，即可传到另一栏的当前目录。远程栏还支持新建文件夹、重命名，以及删除文件或空文件夹。SSH 断开时文件窗口会关闭，整个流程只需输入一次登录密码。

- **串口与 VT 终端**支持 UTF-8、GB18030、VT 光标控制、颜色和备用屏。会话菜单提供在线波特率调整、DTR/RTS 控制、DSR 查看和 250 ms Break。
- **Hex 视图**可查看最近缓冲的原始字节，上限为 96 KiB。通过 **Send hex bytes in terminal** 可发送 `00 FF 1A 0D` 等字节序列。
- **自动化**包括快捷命令、行高亮、限速粘贴、原始或 UTF-8 接收日志，以及支持 `send`、`hex`、`wait` 和 `expect` 的脚本。
- **串口文件传输**支持 XMODEM CRC、XMODEM-1K CRC、XMODEM-Checksum 和单文件 YMODEM。先在对端准备对应协议，再选择 **Send file** 或 **Receive file**。
- **Saved sessions** 支持导入和导出 JSON。导入项会替换同名的现有配置。

### 会话操作

点击标题栏的滑杆图标打开 **Session commands**。输入文字可按命令或分组筛选，用方向键选择结果，按 Enter 执行，按 Esc 关闭。

- 右键标签页，选择 **Session settings** 可编辑已断开的会话。**Disconnect** 会停止连接和重试。自动重连按 1、2、4、8、15、30 秒退避，稳定在线 10 秒后重置。
- **Lock session** 阻止发送和发起新传输，仍可搜索和复制。正在运行的传输可从进度栏取消。
- 快捷命令使用 `名称 | 命令`。行高亮按顺序应用首个匹配的 `#RRGGBB | 正则` 规则，使用 .NET 非回溯正则引擎。
- 会话设置支持每行粘贴延迟和等待固定回显，每次最长等待五秒。文本接收日志按会话编码解码，再以 UTF-8 追加写入，并保留控制序列。原始日志直接追加收到的字节。断开连接会关闭日志。
- 脚本每行一条指令。`send` 加上配置的换行，`hex` 发送字节，`wait` 接受毫秒，`expect` 从上次发送或匹配的位置查找固定字符串，最多等待五秒。以 `#` 开头的行是注释。

```text
send help
expect ready
wait 100
hex 00 FF 0D
```

保存配置时会合并其他 Lumen 实例已写入的改动。如果配置读取失败，先备份并修复错误提示中指定的文件，再选择 **Saved sessions → Reload saved sessions**。

SSH 主机密钥变化时会阻止连接。核实服务器确实更换了密钥后，可使用会话菜单的 **Forget saved SSH host key** 再重连。调整窗口大小会同步远程 PTY 的行列数。

接收文件先写到目的目录中的临时文件，传输成功后才移动到目标路径。覆盖已有文件前会询问。XMODEM 默认保留最后一块的完整内容，仅在尾部 `0x1A` 确认为填充时才启用去除选项。

## 构建与测试

在 Windows x64 上安装 .NET 10 SDK 和 PowerShell 7.2 或更新版本，然后从仓库根目录运行以下命令。

```powershell
dotnet build Lumen.slnx -c Release
dotnet run --project src/Lumen/Lumen.csproj -c Release
dotnet run --project tests/Lumen.Tests/Lumen.Tests.csproj -c Release
```

运行 `./build.ps1` 可构建、执行测试，并在 `artifacts/release` 生成两个 ZIP、`SHA256SUMS.txt` 和 `packages.json`。依赖与运行时包已缓存时可使用 `-Offline`。加上 `-Installer` 可使用 Inno Setup 6.3 或更新版本构建当前用户安装版。如果 `ISCC.exe` 位于自定义路径，可通过 `-InnoCompiler` 指定。运行 `./scripts/verify.ps1` 可对发布包执行界面冒烟测试和性能验证，也可传入 `-BaselineZip` 与旧版比较。

## 代码结构

| 路径 | 职责 |
| --- | --- |
| `src/Lumen` | WPF 应用。标签、菜单、配置、搜索和刷新逻辑在 `MainWindow.*.cs` 中，`TerminalView.cs` 绘制终端，`Theme/` 集中管理样式和矢量图形。 |
| `src/Lumen.Core` | 连接接口、会话生命周期、终端模拟、配置存储与 XMODEM/YMODEM。可从 `Session.cs`、`Terminal.cs` 和 `GhosttyTerminal.cs` 开始阅读。 |
| `src/Lumen.Serial` | Windows COM 端口枚举、配置与异步读写。 |
| `src/Lumen.Ssh` | 基于 SSH.NET 的 SSH 连接、远程 PTY 尺寸同步和主机密钥验证。 |
| `tests/Lumen.Tests` | 命令行回归测试，覆盖终端、连接、配置和文件传输。 |
| `tests/Lumen.Bench` | 发布包验证脚本使用的性能测试程序。 |

libghostty-vt 的版本与许可证位于 `third-party/ghostty-vt`。串口和 SSH 均实现 `IConnection`。`Session` 管理连接生命周期，并将接收字节交给终端或正在运行的文件传输。WPF 终端视图通过行快照绘制，刷新时复用内容未变的行。

提交缺陷报告或拉取请求时，请附上复现步骤和相关测试结果。

## 许可证

Lumen 采用 [MIT 许可证](LICENSE)。发布包的 `notices/` 目录包含依赖项的许可证说明。
