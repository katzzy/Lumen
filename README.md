# Lumen 2.2.8

原生 Windows x64 串口与 SSH 终端，基于 C#、.NET 10 和 WPF。每个标签页有独立的连接、终端、历史和配置。

## 安装与运行

解压 ZIP 后运行 `Lumen.exe`。轻量包需要 **.NET 10 Desktop Runtime x64**。便携包自带运行时，配置保存在解压目录下的 `data/sessions.json`，因此应解压到有写权限的目录。轻量包将配置保存在 `%LOCALAPPDATA%/Lumen2/sessions.json`。Windows 10 的正式运行时支持依版本和生命周期而定，具体见 [Microsoft 的 Windows .NET 支持矩阵](https://learn.microsoft.com/dotnet/core/install/windows#supported-versions)。

## 连接与终端

点击标题栏的 **+** 或按 Ctrl+T，新建串口或 SSH 会话。左上角的 Lumen 图标可返回 Start。勾选 **Save for later** 可保存当前配置，之后可通过 Start 页的 **Saved sessions** 或会话菜单里的 **Saved sessions** 打开。标题栏只显示已打开的会话，金色下划线标出当前会话。用 Ctrl+Tab 切换，用 **×** 或 Ctrl+W 关闭。

新建串口会话时可在连接前设置 COM 口、波特率、数据位、校验、停止位、流控、DTR/RTS、自动重连、编码和发送换行。已开的会话可通过 **Session settings** 修改配置。

1. 右键会话标签可连接、断开、保存或打开 **Session settings**。串口设置支持 COM 口、波特率、数据位、奇偶校验、停止位、流控、DTR/RTS、编码和发送换行。右上角的 **…** 会话菜单提供在线波特率、DSR、DTR/RTS 和 250 ms Break。
2. 在空页面或 **…** 菜单中可打开内存演示。**Disconnect** 停止连接及其重试。开启自动重连后，连接失败会按 1、2、4、8、15、30 秒退避，稳定在线 10 秒后重置。
3. 单击终端直接输入。终端按 VT 语义处理入站 CR 和 LF，Enter 按会话配置发送。支持 UTF-8、GB18030、常用 VT 光标控制、颜色、滚动区域和备用屏幕。使用 **… → Show hex view** 查看最近约 96 KiB 原始接收数据。发送任意字节时选择 **… → Send hex bytes in terminal**，输入 `00 FF 1A 0D` 后按 Enter 发送或 Esc 退出。
4. 按 Ctrl+F 或选择 **… → Find in terminal**，在终端右上角搜索历史。文本搜索忽略大小写，Hex 视图接受十六进制字节序列。鼠标拖动或 Shift+方向键选取。Ctrl+Shift+C 复制，Ctrl+Shift+V 或 Shift+Insert 粘贴。使用 Shift+Page Up/Down 浏览。Ctrl+T 新建标签，Ctrl+Tab 切换标签。
5. **Saved sessions** 也可保存当前配置并从 JSON 导入、导出。导入时同名配置由导入项替换。

保存配置时会合并其他 Lumen 实例已经写入的更改。若配置读取失败，先按错误提示中的路径备份并修复文件，再选择 **Saved sessions → Reload saved sessions** 恢复保存。

## SSH

点击 **+** 选择 **SSH**，填写主机、端口和用户名。也可以从 **… → Open SSH in terminal** 打开 `lumen>` 提示符并输入 `ssh user@host`，非默认端口使用 `ssh -p 10022 user@host`。输入密码后按 Enter，密码不回显。首次遇到主机密钥时，核对 SHA-256 指纹后输入 `yes`，或输入 `no` 取消。Esc 和 Ctrl+C 可退出本地提示。

主机密钥按主机及端口保存在配置目录下的 `ssh-hosts.json`。密钥变化会阻止连接。核实服务器确实更换密钥后，可以从 **…** 菜单清除该 SSH 会话的记录。配置文件保存 SSH 地址和用户，重新连接时再次输入密码。连接后，键盘直接发往远程命令行，调整窗口会同步远程 PTY 行列数。

## 运维

- **… → Lock session** 阻止发送和新文件传输。可继续查看、搜索和复制。进行中的文件传输可从进度栏取消。
- **… → Edit quick commands** 使用 `名称 | 命令` 配置快捷发送。**Edit highlight rules** 使用 `#RRGGBB | 正则` 设置整行着色，按规则顺序采用首个匹配。表达式使用 .NET 非回溯正则子集。
- **Settings** 中可配置每行粘贴延迟及等待的固定回显文本。每行最长等待 5 秒。脚本和粘贴期间串行化快捷命令和键盘发送。
- 日志以追加方式写入。文本日志将收到的字节按会话编码解码并保存为 UTF-8，保留控制序列。原始日志保存收到的每个字节。断开会关闭日志，重新建立连接后可再次选择日志文件。
- **… → Run script / Expect** 每行一条指令。`send` 加上配置的换行，`hex` 发送原始字节，`wait` 接受毫秒，`expect` 从上次发送或匹配的位置查找固定字符串，最长等待 5 秒。以 `#` 开头的行是注释。

```text
send help
expect ready
wait 100
hex 00 FF 0D
```

## 文件传输

在串口会话中先让对端准备好对应协议，然后从 **…** 选择 **Send file** 或 **Receive file**。支持 XMODEM CRC、XMODEM-1K CRC、XMODEM-Checksum 和单文件 YMODEM。进度栏显示收发字节和重试次数，可随时取消。传输独占会话写入。

接收在目的目录创建唯一的临时文件。完成协议后才提交到选择的文件名，提交时如果发现目标已存在会询问是否替换。取消、协议异常或拒绝覆盖会保留原文件。YMODEM 要求报头包含有效长度并验证接收长度。XMODEM 默认保留接收块的全部字节。可以在接收弹窗选择从最后一块删除尾部 `0x1A`，合法数据以该字节结尾时应保持默认。

## 构建与验证

在 Windows x64 上使用 .NET 10 SDK 和 PowerShell 7.2 或更新版运行 `./build.ps1`。脚本构建 Release、执行测试并在 `artifacts/release` 生成两个 ZIP、SHA-256 和体积清单。WPF 禁用裁剪。离线且已缓存运行时包时可使用 `-Offline`。运行 `./scripts/verify.ps1` 对发布包执行冒烟和性能验证。可通过 `-BaselineZip` 传入旧版发布 ZIP。
