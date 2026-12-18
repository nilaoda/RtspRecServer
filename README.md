# RTSP 录制服务 (RtspRecServer)

一个基于 .NET 10 和 React 构建的高效 RTSP 回放流录制工具，提供现代化的 Web 管理界面。

> **⚠️ 免责声明**
>
> 本项目仅供学习和测试使用。开发者不对使用本软件产生的任何后果负责。请务必遵守当地法律法规，不得将本软件用于任何非法用途。

> **🤖 AI 生成声明**
>
> 本项目的所有代码（包括后端逻辑、前端界面及文档）均由 AI 辅助生成。代码质量可能参差不齐，仅供参考和实验，请勿对代码规范性抱有过高期待。

## ✨ 主要功能

- **RTSP 录制**：支持定时录制和手动录制。
- **录制失败自动重试**：在「设置」中填写额外重试次数（默认 0，最多 5 次）。临时网络故障导致任务失败后，依次等待 10、30、60、120、300 秒再试，可在任务列表取消。每次另建任务和录像文件，保留原录像及日志。直播只录剩余时段，断流期间会有缺口；回放从原节目窗口重新下载。
- **直播录制**：支持 udpxy HTTP 单播、直接 RTP/UDP 组播直播源，按预约时间启动，录制中可修改结束时间。
- **HLS 录制**：支持简单 HLS 直播和时移回放（自动拼 `starttime`/`endtime`，主播放列表选择码率最高的变体，按媒体序列流式下载单视频单音频 MPEG-TS 分片后原样拼接）；暂不支持加密、BYTERANGE、EXT-X-MAP/fMP4 和多音轨切换。
- **TS 实时检测**：录制中分析同步、连续计数、分片 CC 重置、PAT/PMT、PCR/PTS/DTS 和音视频 PID；音画漂移会结合各轨道时间戳步进佐证，任务表实时显示检测状态与编解码器，并默认写入同名 `.log` 日志。
- **频道检测**：内存流式采样约 5 秒，显示可访问性、全部音视频轨道编码、实时码率和 TS 检测结果；支持单条和批量检测，不写临时文件。
- **日志查看**：浏览器内查看每日运行日志和任务录制日志，支持自动刷新和下载。
- **M3U 导入**：支持拖入 `.m3u` / `.m3u8` 播放列表，本地解析后选择频道批量导入。
- **Web 管理界面**：响应式布局，桌面和手机均可使用；默认跟随系统主题，可切换浅色/深色模式，可添加到主屏幕。
- **多实例标识**：可自定义站点名称（默认 `RTSP Hub`），用于区分同一局域网内的直播、录播等多个部署；侧边栏、手机顶部栏和浏览器标题同步显示。
- **协议支持**：回放录制支持 MP2T/TCP 和 MP2T/RTP/TCP；直播源支持 udpxy HTTP、`rtp://` RTP（支持 `?fec=端口号` 的 Reed-Solomon FEC 纠错）、`udp://` 裸 MPEG-TS 和简单 HLS（单视频单音频 TS 分片）；RTP 支持短窗口乱序恢复和去重，同网卡、同端口频道共享 UDP 接收。
- **频道播放**：从频道列表复制播放链接、下载 M3U 或调用外部播放器。支持将 RTP、UDP、HTTP(S) MPEG-TS 和 IPTV RTSP 实时转发为 HTTP MPEG-TS，同频道的播放器共享上游连接。
- **EPG 电子节目表**：支持配置 XMLTV 节目表源和自动刷新间隔（默认每日一次）；按分类/频道浏览，支持节目搜索和当前节目进度。已播节目可选择 HLS、RTSP 等频道尝试回看录制，明确的 RTP、UDP 和 udpxy 直播源不在回看列表中；录制失败时可在任务列表查看原因。未来节目可一键预约，从节目表创建任务时默认前后各留 20 分钟冗余，可手动调整。
- **自动录制**：按 EPG 节目标题/副标题关键词自动创建任务；一个 EPG 频道可绑定多个录制源（例如 4K 和高清同时录），支持前后余量、节目表变化自动跟随；手动修改任务时间后不再跟随，可随时恢复。
- **更新检测**：每 12 小时通过 GitHub Releases 的 302 跳转检查新版本，侧边栏版本号旁显示更新徽标；检测失败静默忽略，不影响录制。
- **低资源占用**：采用 NativeAOT 技术编译，启动快，占用低。

## 🛠️ 技术栈

- **后端**：.NET 10 (Minimal API)、System.Text.Json (Source Generator)
- **前端**：React 19、TypeScript、Vite、Tailwind CSS、Shadcn/ui
- **通信**：WebSocket (实时状态推送)
- **编译**：NativeAOT (提前编译为原生机器码)

## 📁 项目结构

```
.
├── src
│   ├── backend
│   │   ├── Server        后端服务入口与 API
│   │   ├── Shared        共享模型与工具
│   │   └── Tests         后端测试
│   └── frontend          前端管理界面
├── docs                  设计与开发文档
├── publish               发布输出目录
└── README.md
```

## 📸 界面截图

![img](./imgs/1.png)

![img](./imgs/2.png)

## 🚀 快速开始

### 运行环境

本软件为绿色版，解压即用。但在使用“查看信息”功能时，需要系统已安装以下工具：

- **MediaInfo**：用于读取录制文件的媒体信息（分辨率、码率等）。请确保 `mediainfo` 命令在系统环境变量中，或者与程序在同一目录下。

### 启动方式

1. 从 [GitHub Releases](https://github.com/nilaoda/RtspRecServer/releases/latest) 下载并解压程序包。
2. 默认监听所有 IPv4 网卡，且不启用认证。如果只在本机使用，请先在程序同目录创建 `recsettings.json`，内容为 `{"host":["127.0.0.1"]}`。已有配置只需修改 `host`，不要覆盖其他设置。
3. 双击运行主程序（`Server` 或 `Server.exe`）。
4. 在浏览器中访问管理页面（默认为 `http://localhost:8080`，端口可在设置页或 `recsettings.json` 中修改）。

如需从其他设备访问，请先在本机设置页启用认证并设置独立的强密码，再按需开放监听地址并重启。不要将明文 HTTP 管理端口直接暴露到互联网，远程访问应使用 HTTPS 反向代理或 VPN。

## ⚙️ 简单配置

程序运行目录下有两个主要的配置文件。通过设置页修改时，端口和监听地址需要重启服务，其余配置保存后立即生效；直接编辑文件后建议重启服务以完整加载。

### 1. 基础设置 (`recsettings.json`)

```json
{
    "siteName": "RTSP Hub",    // 站点名称，用于区分多个部署
    "timeZone": "Asia/Shanghai", // 业务时区，用于文件名和定时规则
    "huaweiTimeOffsetHours": 8, // 华为平台回放参数的 UTC 偏移小时
    "zteTimeOffsetHours": 0,   // 中兴平台回放参数的 UTC 偏移小时
    "port": 8080,              // Web 界面端口
    "host": ["0.0.0.0"],       // 监听地址，多个用逗号分隔（JSON 中为数组）
    "recordPath": "./records", // 录像保存路径
    "maxRecordingTasks": 5,    // 最大并发收流数，默认 5，同源直播共用一条连接
    "maxRecordingWriters": 0,  // 最大同时写盘任务数，0 自动取 2 和收流上限中的较大值
    "maxAutoRetries": 0,       // 临时网络故障后的额外录制次数，0 关闭，最多 5 次
    "hlsPlaybackConcurrency": 2, // 每个 HLS 回放任务的分片并发数，范围 1-8
    "recordingTransport": "MP2T/TCP", // RTSP 录制封装方式
    "preferRtspLiveRecording": false, // 优先直接录制 RTSP 直播
    "allowRtspPlaybackExtension": false, // 允许延长录制中的 RTSP 回放
    "writeRecordingLog": true, // 是否在录像旁写入同名 .log
    "taskErrorLogMaxEntries": 10000, // 实时错误日志内存上限（条）
    "epg": {
        "url": "https://epg.zsdc.eu.org/t.xml",
        "updateTime": "08:00",
        "refreshIntervalHours": 24, // 自动刷新间隔，1–24 小时，默认每天在 updateTime 刷新
        "cacheDurationHours": 24
    }
}
```

`siteName` 会显示在侧边栏、手机顶部栏和浏览器标题中；同一局域网部署多个实例时，可分别设置为「直播服务」「录制中心」等。留空时回退为 `RTSP Hub`。

`timeZone` 使用 IANA 名称（如 `Asia/Shanghai`），用于文件名和定时规则窗口；请与使用地区/浏览器时区保持一致。

`huaweiTimeOffsetHours` 和 `zteTimeOffsetHours` 用于 HLS/RTSP 回放 URL 的时间参数，单位为小时，默认分别为 `+8` 和 `0`（UTC）。路径含 `/PLTV/` 或 `/TVOD/` 的源按华为处理，其余 HLS/RTSP 源按中兴处理。该偏移不影响直播任务、任务调度或录像文件名。

`hlsPlaybackConcurrency` 控制每个 HLS 回放任务同时下载的分片数，默认 2，设为 1 使用顺序下载；直播不受影响。多个回放任务的连接数会累加，实际速度取决于服务端限制。预取分片使用内存缓冲，按序写入最终录像。每个分片按需分配内存，预取阈值根据可用内存和并发配置自动调整，最高 64 MiB。

认证相关字段（`useAuth`、`username`、`password`）建议在设置页修改；密码不会回显。`epg` 用于配置 XMLTV 地址、刷新基准时间、自动刷新间隔和频道缓存时长。间隔不是 24 的约数时，仍按固定周期刷新，各天的刷新时刻会不同。

监听地址支持 IPv6：`::` 监听所有 IPv6 网卡（双栈系统上同时覆盖 IPv4，此时无需再配 `0.0.0.0`，两者同时配置会自动合并为单一 `::` 绑定）、`::1` 仅本机回环、也可填写具体 IPv6 地址或同时配置 IPv4 与 IPv6 地址（如 `"host": ["192.168.1.10", "::1"]`）。方括号写法 `[::1]` 会自动规范化，设置页修改后需重启服务生效。

### 2. 频道列表 (`channels.json`)

在这里添加 RTSP 回放地址或直播地址。直播地址可以是 udpxy 的 `http://.../rtp/组播地址:端口`、`http://.../udp/组播地址:端口`，也可以直接使用 `rtp://239.1.1.1:8000` 或 `udp://@239.1.1.1:8000`。非 udpxy 的 HTTP(S) 地址按简单 HLS 处理；填写 HLS 主播放列表/媒体播放列表地址后，程序会按任务起止时间自动拼接 `starttime`/`endtime` 进行时移回放，也可以直接使用带时间参数的地址。多网卡环境可在直接组播地址后追加 `?localaddr=本机地址` 指定接收网卡；`rtp://` 组播地址可追加 `fec=端口号` 开启同组播地址独立 FEC 端口的 RTP FEC 纠错（无效或不可用时忽略并继续普通录制），HTTP 代理地址中的 `fec` 参数会原样转交上游代理处理。

```json
[
  {
    "id": 0,
    "name": "CCTV-1",
    "url": "rtsp://example.com/stream1"
  },
  {
    "id": 1,
    "name": "CCTV-2 直播",
    "url": "http://udpxy.example.com:5140/rtp/239.1.1.1:8000"
  }
]
```

RTSP 默认使用回放录制。「优先直接录制 RTSP 直播」和「允许延长录制中的 RTSP 回放」均默认关闭；新建华为 RTSP 任务时可单独覆盖，不改变全局设置。开启优先直录后，直播不追加回放参数；明确指定过去的开始时间、回看或地址自带回放参数时仍使用回放，预约直录排队错过开始时间也会转为回放补录。关闭回放延长时，自动生成的华为 `playseek` 使用实际结束时间，录制中只能缩短；即使开启延长，已有固定结束时间的 URL 也只能缩短。

待录制任务可以调整起止时间或只改名称；只改名称不会更改回放窗口或停止跟随节目表。直播任务录制中可修改结束时间。已完成任务可复制录制参数；原频道无法核验时，需要重新选择频道。未填写任务名称时，回放任务默认以 `Playback_` 开头，直播任务默认以 `Live_` 开头；直播文件名只带实际开始时间，回放文件名同时带开始和结束时间。直接 RTP/UDP 地址会按 URL 协议接收组播流。

同一 RTP、UDP 或 udpxy HTTP 源的重叠直播任务会共用一路收流，各自写独立录像并检查 TS。并发收流数设为 1 时，只要仍有写盘名额，后来开始的同源任务就能加入。RTSP 直播和回放任务各占一路收流。

开启访问认证后，频道、任务录像和录制文件的播放链接、M3U 列表及外部播放器地址会自动携带仅用于对应内容的签名。持有链接即可播放，无需设置请求头。签名长期有效，重启服务后仍可使用。修改用户名或密码后需重新复制链接或导出列表。首次签发时服务会在 `recsettings.json` 中保存随机密钥 `playbackSigningKey`，请妥善保管配置文件和带签名的链接。

频道右侧的播放菜单使用 `/api/channels/{id}/play.ts` 转发当前保存的地址。HTTP(S) 输入须是连续 MPEG-TS 流。RTSP 播放使用频道原始地址及设置里的 MP2T/TCP 或 MP2T/RTP/TCP 封装，要求该地址可直接发起播放。播放在内存中转发，最后一个播放器退出后释放上游。

## 📄 许可证

本项目采用 GNU General Public License v3.0，详见 [LICENSE](./LICENSE)。

部分 TS 检测能力适配自同作者的 [TSCutter.GUI](https://github.com/nilaoda/TSCutter.GUI)。

组播绑定和 RTP 顺序收流的设计参考了 [msd_lite](https://github.com/rozhuk-im/msd_lite) 和 [rtp2httpd](https://github.com/stackia/rtp2httpd)。Linux 按组播地址绑定和批量读取的设计参考了 [TVHeadend](https://github.com/tvheadend/tvheadend)。本项目使用 C# 独立实现。

RTP FEC 纠错（`rtp://...?fec=端口号`）参考了 [rtp2httpd](https://github.com/stackia/rtp2httpd) 的 `rtp_fec.c` 和 `rs_fec.c` 实现，包括其从抓包逆向得到的 `k=100, m=5` 生成矩阵；本项目使用 C# 重写，并结合预展开查表、Span 及 x86 AVX2/SSSE3、ARM64 AdvSimd 向量指令优化恢复路径。
