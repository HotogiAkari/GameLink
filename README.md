# GameLink

GameLink 是一个 Windows x64 图形联机工具。使用同一个联机组的设备可以通过 EasyTier 直连，并通过虚拟 IPv4 地址加入游戏。公共发现节点协助设备找到彼此，游戏数据通过直连传输。

## 使用方法

1. 双方运行同一版 GameLink，使用邀请码进入同一个组，并选择不同的本机编号。
2. 运行游戏服务器的一端设为主机并添加游戏实际监听的 TCP 或 UDP 端口。另一端设为客机。两边都点击「连接」。
3. 直连并通过互测后，客机可在「主机端口」复制连接地址。主机修改端口后会自动推送最新列表。
4. 点击窗口右上角的关闭按钮可收起到系统托盘。双击托盘图标可以恢复窗口。

如果停在「已发现，未直连」，可从「诊断」查看 NAT 类型和对端路径。普通家宽一端有条件时可以尝试使用可达的 EasyTier 入口。组内域名解析失败时，复制按钮会提供 IP 和端口。

## 从源码构建

在 Windows x64 上安装 .NET SDK 9 或更新版本，然后在仓库根目录运行：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\work\gamelink-gui\Build-Web.ps1
```

构建脚本从 NuGet 下载并校验 Microsoft WebView2 SDK。EXE 输出到 `outputs`。首次运行时，程序优先读取 EXE 同目录的 `resources` 中的 EasyTier 和 WebView2 运行时，缺少组件时会从官方地址下载。

联机组、密钥和公共节点配置保存在 EXE 同目录，其内容只用于本机运行。
