# UDP 组播接收缓冲区配置

适用于在 Linux 或 OpenWrt 上直接录制 `rtp://`、`udp://` 组播的用户。使用 udpxy 等 HTTP 代理时，应在实际接收组播的代理端排查。

## 什么时候需要调整？

如果 TS 检测中的「内核丢包」持续增加，或日志出现 `UDP Socket 接收缓冲小于请求值`，请先检查系统上限。程序只在创建 Socket 时检查缓冲区大小，因此后续丢包时不会重复打印这条警告。

RtspRecServer 为每个共享 UDP 接收 Socket 申请 **16 MiB** 缓冲区。若系统只允许 208 KiB（`212992` 字节），高码率直播遇到流量突发或收包线程短暂停顿时，接收队列就容易溢出。

## 调整系统上限

在接收组播的主机上查询当前值。Docker 使用 host 网络时，在宿主机上执行。

```sh
sysctl net.core.rmem_max
```

**仅当当前值小于 `16777216` 时**，记下原值，以 root 身份临时调高上限：

```sh
sysctl -w net.core.rmem_max=16777216
```

程序会主动申请缓冲区，无需修改 `net.core.rmem_default`。新上限不会自动扩大已创建的 Socket。等共用该收流的任务全部结束后，再启动同一频道的录制即可验证。

## 验证并持久化

1. 查看新录制的日志，确认接收缓冲过小的警告已消失。在相近码率和录制时长下，比较「内核丢包」的增量。
2. 如果系统提供 `ss`，可在录制进程所在的网络命名空间运行 `ss -uanm`，按组播地址和端口查找对应的 Socket。Linux 按双倍记账，申请 16 MiB 成功时通常显示 `rb33554432`，`d` 表示累计丢包数。
3. 确认有效后，在支持 `sysctl.d` 的 Linux 上编辑 `/etc/sysctl.d/90-rtsprecserver.conf`，OpenWrt 上编辑 `/etc/sysctl.conf`。添加或更新以下一行，下次开机后再查询一次确认生效。

```ini
net.core.rmem_max=16777216
```

## 还需要调整网卡吗？

「内核丢包」统计的是媒体端口的 Socket 丢包。网卡 RX Ring 溢出发生在更早的环节。可用以下命令查看实际接收组播的物理网卡（将 `eth0` 换成实际接口名）：

```sh
ethtool -g eth0
ethtool -S eth0 | grep -Ei 'miss|no_buffer|fifo|drop'
```

如果录制期间 `rx_missed_errors` 等硬件丢包计数持续增长，且 RX 最大值支持 2048，可在**录制结束后**尝试 `ethtool -G eth0 rx 2048`。部分驱动调整时会短暂中断网络。
