<div align="center">

<img src="docs/icon.png" width="110" alt="LinkMouse">

# LinkMouse

**一套键盘鼠标，控制多台 Windows 电脑。**
鼠标从屏幕边缘继续往外推，就滑到另一台机器上——像两台电脑接在同一块屏幕上。

[![Release](https://img.shields.io/github/v/release/zhouyingchengyyds/LinkMouse?color=2f6fdd&label=release)](https://github.com/zhouyingchengyyds/LinkMouse/releases)
[![.NET](https://img.shields.io/badge/.NET-8.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D4?logo=windows&logoColor=white)](#)
[![License](https://img.shields.io/github/license/zhouyingchengyyds/LinkMouse?color=green)](LICENSE)
[![Build](https://github.com/zhouyingchengyyds/LinkMouse/actions/workflows/build.yml/badge.svg)](https://github.com/zhouyingchengyyds/LinkMouse/actions/workflows/build.yml)

[English](README.md) · [使用说明](docs/user-guide.zh-CN.md) · [设计方案](docs/design.zh-CN.md) · [English docs](docs/user-guide.md)

<img src="docs/ui-ip-host.png" width="640" alt="LinkMouse 主界面">

</div>

---

## 这是什么

LinkMouse 是一个**软件 KVM**：不传屏幕画面，只传键鼠事件。

- 鼠标移到屏幕边缘继续推 → 指针出现在另一台电脑上，点击、滚轮、键盘全部作用在那台机器
- 推回来 → 控制权自动还给本机
- 局域网直连（WiFi / 网线），也能走**蓝牙**，不需要路由器、不需要账号、不需要外网
- 单文件免安装 exe，**不需要装 .NET 运行时**，拷过去双击就能用

它和远程桌面不是一类东西。RDP / VNC / ToDesk 传的是画面，会有编码延迟、色彩损失、本机屏幕变黑；LinkMouse 每秒只传几百字节的输入事件，实测延迟 5–15ms，两台机器的屏幕都保持原生画质。

---

## 功能

| | |
|---|---|
| **无缝边缘穿越** | 四向判定，20px 推进阈值 + 迟滞防抖；从边缘哪个高度出去就从哪个高度进来 |
| **键盘完整跟随** | 转发 scanCode + 扩展位，中文输入法、Ctrl/Alt/Win 组合键、长按重复、Caps/Num 状态全部正常 |
| **多设备** | 一台主控端连多台被控端，每台单独设置方向（右 / 左 / 上 / 下），同边多台按屏幕尺寸自动分段 |
| **多显示器 / 混合 DPI** | 每台机器的屏幕取并集；全链路物理像素，125% / 150% 缩放不错位 |
| **剪贴板同步** | 文字双向同步；**复制文件也能同步**——在 A 上 Ctrl+C，到 B 上 Ctrl+V 直接粘出文件 |
| **配对与加密** | ECDH (P-256) + 6 位配对码，之后 AES-256-GCM 全链路加密，每帧 nonce 递增防重放 |
| **断线保护** | 心跳 3 次丢失 / 对方退出 / 拔网线 → 1 秒内自动收回控制权并松开按住的键，绝不会把你锁在远端 |
| **自动重连** | 连过的设备留在列表里，断线自动重连；配对过免配对码；对方换 IP 也能按机器标识找回 |
| **蓝牙直连** | 没有局域网也能用：复用了整条加密通道，只把 TCP 换成蓝牙 RFCOMM（[评估文档](docs/bluetooth-evaluation.zh-CN.md)） |
| **管理员窗口** | 清单 `highestAvailable`，管理员账户下自动提权，可以操作应用商店、任务管理器这类 UIPI 保护的窗口 |
| **开机自启** | 走任务计划程序，登录后**静默**以最高权限启动到托盘，不弹 UAC、电池供电也不被掐 |
| **内置自检** | `--selftest` 跑 19 项环境与协议检查，从钩子安装到加密通道往返、并发发送、断线重连 |
| **中英双语界面** | 中文系统显示中文，其他系统显示英文；点窗口右上角的 **English / 中文** 链接即可切换，也可用 `--lang zh\|en` 或环境变量 `LINKMOUSE_LANG` 强制指定 |
| **干净卸载** | 不装服务、不装驱动、不写注册表启动项；托盘一键卸载，清掉配置和任务计划 |

---

## 快速开始

### 1. 免安装使用

1. 到 [Releases](https://github.com/zhouyingchengyyds/LinkMouse/releases) 下载 `LinkMouse.exe`，两台电脑各放一份
2. 双击运行，UAC 弹窗点「**是**」（需要管理员权限才能操作管理员窗口）
3. 首次运行允许防火墙访问**专用网络**
4. 被控的那台选「被控端 · 接收」→ 点「开始监听」，记下显示的 **IP** 和 **6 位配对码**
5. 插着键鼠的那台选「主控端 · 操作」→ 填 IP（或点「扫描」）→「连接」→ 输入配对码
6. 把鼠标推过屏幕边缘，开始用

配对只需一次。界面语言跟随系统（中文系统显示中文，其他系统显示英文），点窗口右上角的 **English** / **中文** 链接即可切换（会自动保存并重启生效），也可用 `LinkMouse.exe --lang zh` / `--lang en` 或环境变量 `LINKMOUSE_LANG` 覆盖。详细的图文步骤、蓝牙连接、排错表见 **[使用说明](docs/user-guide.zh-CN.md)**（[English](docs/user-guide.md)）。

### 2. 从源码构建

需要 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)：

```bat
build.cmd
```

或直接：

```bash
dotnet publish src/LinkMouse.App/LinkMouse.App.csproj -c Release -r win-x64 \
  --self-contained true \
  -p:PublishSingleFile=true \
  -p:EnableCompressionInSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  -o dist
```

产物是 `dist/LinkMouse.exe`，约 70MB 自包含单文件。

---

## 工作原理

核心只有三件事：**抓得住、传得快、注入得进去**。

```mermaid
flowchart LR
  subgraph A["主机 A · 插着物理键鼠"]
    direction TB
    HK["WH_MOUSE_LL / WH_KEYBOARD_LL<br/>低级钩子（独立线程 + 消息泵）"]
    Q["环形队列<br/>回调里只入队，不做 IO"]
    V["虚拟指针 + 边缘判定<br/>20px 阈值 / 8px 死区 / 150ms 冷却"]
    ENC["帧编码 + AES-256-GCM"]
    HK --> Q --> V --> ENC
  end

  subgraph B["主机 B · 被控"]
    direction TB
    DEC["解密 + 帧解析"]
    INJ["SendInput<br/>绝对坐标 + KEYEVENTF_SCANCODE"]
    DEC --> INJ
  end

  ENC ==>|"TCP :47823（NoDelay）<br/>或 蓝牙 RFCOMM"| DEC
```

**几个决定成败的细节**（这些坑踩过才写得出来）：

- **钩子回调里绝不做任何 IO**。低级钩子必须在装钩子的那个线程上有消息循环，回调超过 1ms Windows 会**静默卸载**钩子——键鼠突然失灵，没有任何报错。所以回调只做「判断注入标记 → 入队 → return」，另有看门狗定期自检重装。
- **自己注入的事件打魔数标记**（`dwExtraInfo = 0x4C4D4F55`），回调里识别后放行，否则会自激成死循环。
- **越界判定用虚拟指针，不是系统光标**。LOCAL 时虚拟指针跟随真实光标；REMOTE 时继续在目标屏坐标系里累加。
- **落点按比例换算**：`t = (y - edgeTop) / edgeHeight`，从边缘哪个高度出去就从哪个高度进来，两块屏分辨率不同也自然成立。
- **绝对坐标注入**不受「提高指针精确度」加速曲线影响，不会漂移。
- **指针事件走「最新值覆盖」**，网络抖动时丢的是中间帧而不是越积越多的队列；按键事件走独立可靠队列。

完整设计（坐标与 DPI、故障安全、风险对策、里程碑）见 **[docs/design.zh-CN.md](docs/design.zh-CN.md)**（[English](docs/design.md)）。

---

## 协议与安全

帧格式 `[4B 长度][1B 类型][payload]`，小端。TCP 默认 47823，UDP 发现 47824。

| 类型 | 名称 | 说明 |
|---|---|---|
| `0x01` | Hello | 版本、机器名、角色、屏幕矩形、DPI |
| `0x02/0x03` | AuthChallenge / Response | ECDH 公钥 + PIN 证明 |
| `0x04` | AuthResult | 成功 + 会话密钥确认 |
| `0x10` | PointerAbs | 目标屏物理像素坐标 |
| `0x11` | PointerRel | 相对位移（降级模式） |
| `0x12/0x13` | Button / Wheel | 按键、滚轮（含横向） |
| `0x14` | Key | scanCode + 扩展位 + 按下/抬起 |
| `0x1F` | Batch | 高频时的批量帧 |
| `0x20` | Clipboard | UTF-8 文本 / 文件清单 |
| `0x30/0x31` | Heartbeat / Stats | 1s 心跳、延迟统计 |
| `0x40` | ReturnRequest | 反向越界，请求交还控制权 |

**安全模型**：

1. 首次配对：Host 显示 6 位 PIN，Client 输入后双方 ECDH（P-256），`HKDF(shared, salt=PIN, info=transcript)` 派生会话密钥
2. 之后凭据用 **DPAPI** 加密存本机，重连免 PIN
3. 传输 **AES-256-GCM**，每帧 nonce 递增，防重放与篡改
4. 只监听局域网，不连外网，无遥测、无账号、无云端

> **关于杀毒软件**：全局键鼠钩子 + `SendInput` 是键盘记录器的典型技术特征，误报是正常的。代码全部开源可审计：**不记录、不落盘、不外传**任何按键内容，日志只写连接状态和错误原因。加信任即可。

---

## 已知限制

这些是 Windows 的安全边界，不是 bug，也不会去绕：

| 限制 | 原因 |
|---|---|
| UAC 弹窗、锁屏界面、Ctrl+Alt+Del 控制不了 | 安全桌面不接受普通进程注入，需要 SYSTEM 服务。遇到时按热键 `Ctrl + Alt + Space` 收回本机 |
| 以 SYSTEM 身份运行的服务窗口收不到输入 | 完整性级别高于管理员，Windows 设计如此 |
| 部分游戏 / 反作弊 / 全屏独占程序无响应 | 它们走 Raw Input 或屏蔽合成输入，不做绕过 |
| 控制对方时，本机光标停在屏幕中央 | 本机光标被「钉」在锚点上用于计算位移，不影响使用 |
| 剪贴板只同步文字和文件 | 图片 / 富文本尚未支持 |
| 蓝牙下不能传文件、指针略有拖滞 | 蓝牙 100–200 KB/s 带宽决定，剪贴板文字照常 |
| 只支持 Windows | macOS / Linux 在路线图里，代码已留抽象层 |

---

## 自检

出问题时先跑一次内置自检，比猜快：

```
LinkMouse.exe --selftest
```

同目录生成 `selftest.log`，19 项覆盖：进程位数、`INPUT` 结构布局、屏幕枚举、协议编解码、布局分段、配对握手、加密通道往返、错误配对码是否被拒、**多线程并发发送加密帧**、排队发送、蓝牙适配器可用性、被控端会话、断线重连、心跳超时回收、不计睡眠的时钟、钩子装卸、当前权限。全 PASS 说明环境没问题。

---

## 路线图

- [x] v0.2 — 边缘穿越、加密配对、剪贴板同步、多设备、多显示器
- [x] v0.2.5 — 修并发 nonce 竞态（断连根因）、心跳改用不计睡眠时钟、自动重连
- [x] v0.2.6 — UIPI 权限修复、自启改任务计划程序
- [x] v0.2.7 — 修蓝牙模式下启动崩溃（`ArgumentOutOfRangeException`）
- [ ] 剪贴板图片 / 富文本
- [ ] 可视化布局编辑器（拖拽排屏）
- [ ] 跨互联网（中继服务器）
- [ ] macOS / Linux 支持

---

## 文档

| 文档 | 内容 |
|---|---|
| [使用说明](docs/user-guide.zh-CN.md) · [English](docs/user-guide.md) | 图文步骤、蓝牙连接、快捷键、限制、完整排错表 |
| [设计方案](docs/design.zh-CN.md) · [English](docs/design.md) | 技术选型、架构、坐标与 DPI、故障安全、协议草案、风险对策 |
| [蓝牙接入评估](docs/bluetooth-evaluation.zh-CN.md) · [English](docs/bluetooth-evaluation.md) | 蓝牙 PAN / RFCOMM / BLE 三条路的代价对比与改造路径 |

---

## 目录结构

```
LinkMouse/
├── src/
│   ├── LinkMouse.App/     WinForms 主程序（Host + Client 双角色、托盘、配置、自检）
│   ├── LinkMouse.Core/    协议、帧编解码、ECDH/AES-GCM、输入模型
│   └── LinkMouse.Win32/   钩子、注入、屏幕/DPI、蓝牙
├── docs/                  截图与文档
├── build.cmd              单文件发布脚本
└── dist/                  构建产物（不入库）
```

约 9,200 行 C#，无第三方 NuGet 依赖。

---

## License

[MIT](LICENSE) © 2026 zhouyingchengyyds

如果它帮你省下了一套 KVM 切换器，欢迎点个 ⭐。
