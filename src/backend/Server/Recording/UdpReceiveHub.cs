using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Serilog;

namespace RtspRecServer.Server.Recording;

internal sealed class UdpDatagram : IDisposable
{
    private readonly byte[] _buffer;
    private int _references = 1;

    public UdpDatagram(ReadOnlySpan<byte> payload, long receivedTimestamp, IPAddress? sourceAddress = null, int sourcePort = 0)
    {
        _buffer = ArrayPool<byte>.Shared.Rent(payload.Length);
        payload.CopyTo(_buffer);
        Length = payload.Length;
        ReceivedTimestamp = receivedTimestamp;
        SourceAddress = sourceAddress;
        SourcePort = sourcePort;
    }

    public int Length { get; }
    public int BufferCapacity => _buffer.Length;
    public long ReceivedTimestamp { get; }
    public IPAddress? SourceAddress { get; }
    public int SourcePort { get; }
    public ReadOnlyMemory<byte> Payload => _buffer.AsMemory(0, Length);

    // 接收循环、订阅队列和重排窗口各持有独立的引用。
    public void Retain() => Interlocked.Increment(ref _references);

    public void Dispose()
    {
        if (Interlocked.Decrement(ref _references) == 0)
        {
            ArrayPool<byte>.Shared.Return(_buffer);
        }
    }
}

internal readonly record struct UdpReceiverKey(IPAddress BindAddress, IPAddress? MulticastInterface, int Port)
{
    public static UdpReceiverKey ForSubscription(IPAddress? group, IPAddress? localAddress, int port) => group is null
        ? new UdpReceiverKey(localAddress ?? IPAddress.Any, null, port)
        : new UdpReceiverKey(OperatingSystem.IsLinux() ? group : IPAddress.Any, localAddress, port);
}

internal sealed class UdpSubscription : IAsyncDisposable
{
    internal const int DefaultMaxBytes = 32 * 1024 * 1024;
    private readonly object _signal = new();
    private volatile bool _waiting;
    internal int MaxBufferedBytes { get; }
    internal int BufferedBytes => Volatile.Read(ref _bufferedBytes);
    internal double OldestAgeMs => _channel.Reader.TryPeek(out var packet)
        ? Stopwatch.GetElapsedTime(packet.ReceivedTimestamp).TotalMilliseconds : 0;
    private readonly Channel<UdpDatagram> _channel;
    private readonly Action<UdpSubscription> _onDispose;
    private readonly Action<UdpSubscription> _onDrop;
    private int _bufferedBytes;
    private int _stopped;

    internal UdpSubscription(
        IPAddress? groupAddress, int capacity, Action<UdpSubscription> onDispose, Action<UdpSubscription> onDrop,
        int maxBufferedBytes = DefaultMaxBytes)
    {
        MaxBufferedBytes = maxBufferedBytes;
        GroupAddress = groupAddress;
        _onDispose = onDispose;
        _onDrop = onDrop;
        _channel = Channel.CreateBounded<UdpDatagram>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        }, Drop);
    }

    public IPAddress? GroupAddress { get; }
    public UdpReceptionStats? Reception { get; init; }
    internal long DroppedCount;
    internal long NextDropLogTimestamp;

    // 返回 true 时由队列接管引用，包括因达到容量限制而主动丢弃的数据报。
    internal bool TryWrite(UdpDatagram datagram)
    {
        if (Interlocked.Add(ref _bufferedBytes, datagram.BufferCapacity) > MaxBufferedBytes)
        {
            Drop(datagram);
            return true;
        }

        if (_channel.Writer.TryWrite(datagram))
        {
            WakeReader();
            return true;
        }

        ReleaseBufferedBytes(datagram);
        return false;
    }

    public bool HasPacketThrough(long timestamp) =>
        _channel.Reader.TryPeek(out var packet) && packet.ReceivedTimestamp <= timestamp;

    public bool TryRead([NotNullWhen(true)] out UdpDatagram? datagram)
    {
        if (!_channel.Reader.TryRead(out datagram))
        {
            return false;
        }

        ReleaseBufferedBytes(datagram);
        return true;
    }

    public async ValueTask<UdpDatagram> ReadAsync(CancellationToken cancellationToken)
    {
        var datagram = await _channel.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        ReleaseBufferedBytes(datagram);
        return datagram;
    }

    private void Drop(UdpDatagram datagram)
    {
        ReleaseBufferedBytes(datagram);
        datagram.Dispose();
        _onDrop(this);
    }

    private void ReleaseBufferedBytes(UdpDatagram datagram) =>
        Interlocked.Add(ref _bufferedBytes, -datagram.BufferCapacity);

    // 专用消费线程直接由收包线程唤醒。先标记再检查队列，避免在空读和等待之间漏掉写入。
    internal bool WaitForData(TimeSpan timeout)
    {
        lock (_signal)
        {
            _waiting = true;
            try
            {
                if (HasData()) return true;
                var milliseconds = Math.Max(1, (int)Math.Ceiling(timeout.TotalMilliseconds));
                // 写入先于 Pulse，超时拿回锁时可能已有包入队或接收端已关闭。
                return Monitor.Wait(_signal, milliseconds) || HasData();
            }
            finally
            {
                _waiting = false;
            }
        }
    }

    private bool HasData()
    {
        if (_channel.Reader.TryPeek(out _)) return true;
        if (_channel.Reader.Completion.IsCompleted)
            throw new ChannelClosedException(_channel.Reader.Completion.Exception?.InnerException);
        return false;
    }

    private void WakeReader()
    {
        if (!_waiting) return;
        lock (_signal) Monitor.Pulse(_signal);
    }

    internal void Complete(Exception? error = null)
    {
        _channel.Writer.TryComplete(error);
        WakeReader();
    }

    internal void StopReceiving()
    {
        // 先封住写端，再从共享 socket 解除订阅。读端可以继续排空已接收的数据。
        Complete();
        if (Interlocked.Exchange(ref _stopped, 1) == 0)
        {
            _onDispose(this);
        }
    }

    public ValueTask DisposeAsync()
    {
        StopReceiving();
        while (TryRead(out var datagram))
        {
            datagram.Dispose();
        }

        return ValueTask.CompletedTask;
    }
}

internal sealed class UdpEndpointReceiver : IDisposable
{
    private const int ReceiveBufferBytes = 16 * 1024 * 1024;
    private static bool UseSynchronousReceive => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
    private const int LinuxIpMulticastAll = 49;
    private const int BsdSoReusePort = 0x0200;
    private static readonly TimeSpan MembershipRefreshInterval = TimeSpan.FromSeconds(60);
    private readonly object _sync = new();
    private readonly Socket _socket;
    private readonly bool _boundToGroup;
    private bool _kernelStatsEnabled;
    private readonly IPAddress _boundAddress;
    private readonly IPAddress? _multicastInterface;
    private readonly int _port;
    private readonly bool _logMembership;
    private readonly Func<int, UdpSubscription[]> _getWildcardSubscribers;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly List<UdpSubscription> _subscriptions = [];
    private readonly Dictionary<IPAddress, int> _groupRefs = [];
    private readonly Timer _membershipRefresh;
    private UdpSubscription[] _snapshot = [];
    private bool _disposed;

    public UdpEndpointReceiver(UdpReceiverKey key, Func<int, UdpSubscription[]> getWildcardSubscribers,
        bool logMembership = true)
    {
        _multicastInterface = key.MulticastInterface;
        _port = key.Port;
        _logMembership = logMembership;
        _getWildcardSubscribers = getWildcardSubscribers;
        _boundAddress = key.BindAddress;
        _boundToGroup = OperatingSystem.IsLinux() && IsMulticast(key.BindAddress);
        _socket = CreateSocket(key.BindAddress, key.Port, _boundToGroup, out _kernelStatsEnabled);
        _membershipRefresh = new Timer(RefreshMemberships, null, MembershipRefreshInterval, MembershipRefreshInterval);
        // Linux 组播批量接收、Windows 和 macOS 同步接收均按 socket 独占一个线程，
        // 避免收包与写盘、TS 检测竞争线程池，导致内核队列溢出。
        var useBatch = _boundToGroup && LinuxUdpBatchReceiver.IsSupported;
        var options = useBatch || UseSynchronousReceive
            ? TaskCreationOptions.LongRunning
            : TaskCreationOptions.None;
        _ = Task.Factory.StartNew(() => ReceiveLoopAsync(useBatch), CancellationToken.None,
            options, TaskScheduler.Default).Unwrap();
    }

    public UdpSubscription[] GetSubscribers() => Volatile.Read(ref _snapshot);

    public UdpSubscription Subscribe(IPAddress? groupAddress, int capacity, Action<UdpSubscription> onDispose,
        UdpReceptionStats? reception, int maxBufferedBytes)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(UdpEndpointReceiver));
            }

            if (groupAddress is not null)
            {
                if (!_groupRefs.TryGetValue(groupAddress, out var count))
                {
                    JoinGroup(groupAddress);
                }

                _groupRefs[groupAddress] = count + 1;
            }

            if (!_kernelStatsEnabled) reception?.DisableKernelStats();
            var subscription = new UdpSubscription(groupAddress, capacity, onDispose, ReportDrop, maxBufferedBytes) { Reception = reception };
            _subscriptions.Add(subscription);
            Volatile.Write(ref _snapshot, _subscriptions.ToArray());
            return subscription;
        }
    }

    internal bool Remove(UdpSubscription subscription)
    {
        bool empty;
        lock (_sync)
        {
            if (!_subscriptions.Remove(subscription))
            {
                return false;
            }

            if (subscription.GroupAddress is not null &&
                _groupRefs.TryGetValue(subscription.GroupAddress, out var count))
            {
                if (count <= 1)
                {
                    _groupRefs.Remove(subscription.GroupAddress);
                    DropGroup(subscription.GroupAddress);
                }
                else
                {
                    _groupRefs[subscription.GroupAddress] = count - 1;
                }
            }

            empty = _subscriptions.Count == 0;
            Volatile.Write(ref _snapshot, _subscriptions.ToArray());
        }

        return empty;
    }

    internal bool IsEmpty
    {
        get
        {
            lock (_sync)
            {
                return _subscriptions.Count == 0;
            }
        }
    }

    public void Dispose()
    {
        UdpSubscription[] subscriptions;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            subscriptions = _subscriptions.ToArray();
            _subscriptions.Clear();
            Volatile.Write(ref _snapshot, []);
        }

        _membershipRefresh.Dispose();
        _cancellation.Cancel();
        _socket.Close();
        foreach (var subscription in subscriptions)
        {
            subscription.Complete();
        }

        _cancellation.Dispose();
    }

    private async Task ReceiveLoopAsync(bool useBatch)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        EndPoint remoteEndPoint = new IPEndPoint(IPAddress.Any, 0);
        var consecutiveErrors = 0;
        var reportedMissingDestination = false;
        try
        {
            var token = _cancellation.Token;
            if (useBatch)
            {
                // 必须在首次异步等待前运行。仅在批量读取不可用时回退到托管逐包接收。
                ReceiveBatches(token);
            }

            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (_boundToGroup)
                    {
                        var packet = await _socket.ReceiveFromAsync(
                            buffer.AsMemory(), SocketFlags.None, remoteEndPoint, token).ConfigureAwait(false);
                        consecutiveErrors = 0;
                        if (packet.ReceivedBytes > 0 && packet.RemoteEndPoint is IPEndPoint source)
                        {
                            Publish(buffer.AsSpan(0, packet.ReceivedBytes), GetSubscribers(), null,
                                source.Address, source.Port, Stopwatch.GetTimestamp());
                        }

                        continue;
                    }

                    // 同步读取保留目标地址信息，同端口多组播仍按组分发。
                    // 此路径不能 await，否则后续收包将回到线程池。
                    var received = UseSynchronousReceive
                        ? ReceiveMessage(buffer, ref remoteEndPoint)
                        : await _socket.ReceiveMessageFromAsync(
                            buffer.AsMemory(), SocketFlags.None, remoteEndPoint, token).ConfigureAwait(false);
                    consecutiveErrors = 0;
                    if (received.ReceivedBytes <= 0 || (received.SocketFlags & SocketFlags.Truncated) != 0)
                    {
                        continue;
                    }

                    var destination = received.PacketInformation.Address;
                    var targets = GetSubscribers();
                    if ((destination is null || destination.Equals(IPAddress.Any)) &&
                        Array.Exists(targets, static target => target.GroupAddress is not null))
                    {
                        if (!reportedMissingDestination)
                        {
                            reportedMissingDestination = true;
                            Log.Warning("UDP 数据报缺少目标地址，无法按组播组分发，端口 {Port}", _port);
                        }
                        continue;
                    }

                    if (_multicastInterface is not null && destination is not null && !IsMulticast(destination))
                    {
                        // 通配地址同端口的 socket 可能被内核选中接收单播，交回该端口的单播订阅。
                        targets = _getWildcardSubscribers(_port);
                    }

                    var remote = received.RemoteEndPoint as IPEndPoint;
                    Publish(buffer.AsSpan(0, received.ReceivedBytes), targets, destination,
                        remote?.Address, remote?.Port ?? 0, Stopwatch.GetTimestamp());
                }
                catch (SocketException ex) when (UseSynchronousReceive && ex.SocketErrorCode == SocketError.TimedOut)
                {
                    // 空闲时定期检查取消，直播断流仍由订阅端的超时逻辑判断。
                    continue;
                }
                catch (SocketException ex) when (!token.IsCancellationRequested)
                {
                    // Windows 上 ICMP 不可达等瞬时错误不应终结整个端口的所有录制
                    consecutiveErrors++;
                    if (consecutiveErrors == 1 || consecutiveErrors % 100 == 0)
                    {
                        Log.Warning(ex, "UDP 接收暂时失败，继续重试（第 {Count} 次）：端口 {Port}", consecutiveErrors, _port);
                    }

                    var delay = Math.Min(100 * consecutiveErrors, 1000);
                    if (UseSynchronousReceive)
                    {
                        if (token.WaitHandle.WaitOne(delay)) return;
                    }
                    else
                    {
                        await Task.Delay(delay, token).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException) when (_cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Error(ex, "UDP 接收循环异常，端口: {Port}", _port);
            UdpSubscription[] subscriptions;
            lock (_sync)
            {
                subscriptions = _subscriptions.ToArray();
            }

            foreach (var subscription in subscriptions)
            {
                subscription.Complete(ex);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private SocketReceiveMessageFromResult ReceiveMessage(byte[] buffer, ref EndPoint remoteEndPoint)
    {
        var flags = SocketFlags.None;
        var length = _socket.ReceiveMessageFrom(buffer, ref flags, ref remoteEndPoint, out var packetInfo);
        return new SocketReceiveMessageFromResult
        {
            ReceivedBytes = length,
            SocketFlags = flags,
            RemoteEndPoint = remoteEndPoint,
            PacketInformation = packetInfo
        };
    }

    private void ReceiveBatches(CancellationToken token)
    {
        using var batch = new LinuxUdpBatchReceiver(_socket.SafeHandle, _port);
        uint previousDrops = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                // 可读时立即唤醒，超时只用于空闲时检查取消。
                if (!_socket.Poll(100_000, SelectMode.SelectRead)) continue;

                int count;
                do
                {
                    count = batch.Read();
                    if (count < 0)
                    {
                        // 回退到托管接收后，无法再读取 SO_RXQ_OVFL。
                        lock (_sync)
                        {
                            _kernelStatsEnabled = false;
                            foreach (var target in _subscriptions) target.Reception?.DisableKernelStats();
                        }
                        return;
                    }

                    var targets = GetSubscribers();
                    if (batch.KernelDrops != previousDrops)
                    {
                        var dropped = unchecked(batch.KernelDrops - previousDrops);
                        previousDrops = batch.KernelDrops;
                        foreach (var target in targets) target.Reception?.AddKernelDrops(dropped);
                    }
                    var receivedTimestamp = Stopwatch.GetTimestamp();
                    for (var i = 0; i < count; i++)
                    {
                        if (batch.TryGetPacket(i, out var payload, out var address, out var port))
                        {
                            Publish(payload, targets, null, address, port, receivedTimestamp);
                        }
                    }
                }
                while (count == LinuxUdpBatchReceiver.BatchSize && !token.IsCancellationRequested);
            }
        }
        finally
        {
            if (batch.KernelDrops > 0)
            {
                Log.Warning("Linux UDP 内核接收队列丢包: {Group}:{Port}，累计 {Dropped} 个数据报",
                    _boundAddress, _port, batch.KernelDrops);
            }
        }
    }

    private void Publish(ReadOnlySpan<byte> payload, UdpSubscription[] targets, IPAddress? destination,
        IPAddress? source, int sourcePort, long receivedTimestamp)
    {
        UdpDatagram? datagram = null;
        try
        {
            foreach (var target in targets)
            {
                if (!_boundToGroup && !ShouldDeliver(target.GroupAddress, destination))
                {
                    continue;
                }

                datagram ??= new UdpDatagram(payload, receivedTimestamp, source, sourcePort);
                datagram.Retain();
                if (!target.TryWrite(datagram))
                {
                    datagram.Dispose();
                }
            }
        }
        finally
        {
            datagram?.Dispose();
        }
    }

    private void ReportDrop(UdpSubscription target)
    {
        var dropped = Interlocked.Increment(ref target.DroppedCount);
        var now = Stopwatch.GetTimestamp();
        var nextLog = Volatile.Read(ref target.NextDropLogTimestamp);
        if (now >= nextLog &&
            Interlocked.CompareExchange(ref target.NextDropLogTimestamp, now + 30 * Stopwatch.Frequency, nextLog) == nextLog)
        {
            Log.Warning(
                "UDP 接收队列积压，累计丢弃 {Count} 个数据报：端口 {Port}，组播组 {Group}，" +
                "缓冲 {Bytes}/{Limit} 字节，队首等待 {Age:F0} ms，线程池待处理 {Pending}",
                dropped,
                _port,
                target.GroupAddress?.ToString() ?? "单播",
                target.BufferedBytes, target.MaxBufferedBytes, target.OldestAgeMs, ThreadPool.PendingWorkItemCount);
        }
    }

    private static Socket CreateSocket(IPAddress bindAddress, int port, bool boundToGroup, out bool kernelStatsEnabled)
    {
        kernelStatsEnabled = false;
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            if (bindAddress.Equals(IPAddress.Any) || boundToGroup)
            {
                try
                {
                    if (OperatingSystem.IsLinux())
                    {
                        // 只收当前 socket 加入的组播，避免其他组的流量填满接收队列。
                        socket.SetRawSocketOption((int)SocketOptionLevel.IP, LinuxIpMulticastAll, BitConverter.GetBytes(0));
                    }
                    else if (OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD())
                    {
                        // macOS/BSD 的通配地址同端口绑定还需要 SO_REUSEPORT。
                        socket.SetRawSocketOption((int)SocketOptionLevel.Socket, BsdSoReusePort, BitConverter.GetBytes(1));
                    }
                }
                catch (SocketException ex)
                {
                    Log.Debug(ex, "设置 UDP 组播 socket 选项失败，端口 {Port}", port);
                }
            }
            if (!boundToGroup)
            {
                try
                {
                    socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
                }
                catch (SocketException ex)
                {
                    throw new InvalidOperationException("无法启用 UDP 目标地址信息，不能按组播组分发数据", ex);
                }
            }

            try
            {
                socket.ReceiveBufferSize = ReceiveBufferBytes;
                if (boundToGroup && LinuxUdpBatchReceiver.IsSupported)
                {
                    kernelStatsEnabled = LinuxUdpBatchReceiver.Configure(socket, ReceiveBufferBytes);
                }
                var reportedBuffer = socket.ReceiveBufferSize;
                // Linux SO_RCVBUF 汇报的值包含内核记账空间，是实际设置值的两倍。
                var appliedBuffer = OperatingSystem.IsLinux() ? reportedBuffer / 2 : reportedBuffer;
                if (appliedBuffer < ReceiveBufferBytes)
                {
                    Log.Warning("UDP Socket 接收缓冲小于请求值: 端口 {Port}，请求 {Requested} 字节，SO_RCVBUF 返回 {Actual} 字节",
                        port, ReceiveBufferBytes, reportedBuffer);
                }
            }
            catch (SocketException ex)
            {
                Log.Warning(ex, "设置共享 UDP 接收缓冲区失败，将使用系统默认值");
            }

            if (UseSynchronousReceive)
            {
                // 限制同步读取的等待时间，避免空闲端口停录时一直等待新数据。
                socket.ReceiveTimeout = 200;
            }

            if (OperatingSystem.IsWindows())
            {
                try
                {
                    // SIO_UDP_CONNRESET：禁用 ICMP 不可达触发的 ConnectionReset，避免接收循环被瞬时网络错误打断
                    socket.IOControl(unchecked((int)0x9800000C), [0, 0, 0, 0], null);
                }
                catch (SocketException)
                {
                }
            }

            socket.Bind(new IPEndPoint(bindAddress, port));
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private void JoinGroup(IPAddress group)
    {
        var option = _multicastInterface is null
            ? new MulticastOption(group)
            : new MulticastOption(group, _multicastInterface);
        _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, option);
        if (_logMembership)
        {
            Log.Information("UDP 共享接收加入组播组 {Group}:{Port}", group, _port);
        }
    }

    private void RefreshMemberships(object? state)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            foreach (var group in _groupRefs.Keys)
            {
                try
                {
                    var option = _multicastInterface is null
                        ? new MulticastOption(group)
                        : new MulticastOption(group, _multicastInterface);
                    _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, option);
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "刷新组播成员失败: {Group}:{Port}", group, _port);
                }
            }
        }
    }

    private void DropGroup(IPAddress group)
    {
        try
        {
            var option = _multicastInterface is null
                ? new MulticastOption(group)
                : new MulticastOption(group, _multicastInterface);
            _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.DropMembership, option);
        }
        catch (Exception ex)
        {
            if (_logMembership)
            {
                Log.Warning(ex, "退出 UDP 组播组失败: {Group}:{Port}", group, _port);
            }
        }
    }

    internal static bool ShouldDeliver(IPAddress? subscriptionGroup, IPAddress? destination)
    {
        if (subscriptionGroup is not null)
        {
            return subscriptionGroup.Equals(destination);
        }

        return destination is null || !IsMulticast(destination);
    }

    internal static bool IsMulticast(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[4];
        return address.TryWriteBytes(bytes, out var count) && count == 4 && bytes[0] is >= 224 and <= 239;
    }
}

internal sealed class UdpReceiveHub
{
    // 40 Mbps、每个 RTP 数据报携带 7 个 TS 包时，可吸收约 4 秒的短时积压。
    private const int DefaultQueueCapacity = 16384;
    private readonly object _sync = new();
    private readonly Dictionary<UdpReceiverKey, UdpEndpointReceiver> _receivers = [];
    private readonly bool _logMembership;

    public UdpReceiveHub(bool logMembership = true)
    {
        _logMembership = logMembership;
    }

    public UdpSubscription Subscribe(
        IPAddress? groupAddress,
        IPAddress? localAddress,
        int port,
        int capacity = DefaultQueueCapacity,
        UdpReceptionStats? reception = null,
        int maxBufferedBytes = UdpSubscription.DefaultMaxBytes)
    {
        var key = UdpReceiverKey.ForSubscription(groupAddress, localAddress, port);
        lock (_sync)
        {
            if (!_receivers.TryGetValue(key, out var receiver))
            {
                receiver = new UdpEndpointReceiver(key, GetWildcardSubscribers, _logMembership);
                _receivers[key] = receiver;
            }
            try
            {
                return receiver.Subscribe(
                    groupAddress,
                    capacity,
                    subscription => RemoveSubscription(key, receiver, subscription),
                    reception, maxBufferedBytes);
            }
            catch
            {
                if (receiver.IsEmpty)
                {
                    _receivers.Remove(key);
                    receiver.Dispose();
                }

                throw;
            }
        }
    }

    private UdpSubscription[] GetWildcardSubscribers(int port)
    {
        lock (_sync)
        {
            return _receivers.TryGetValue(new UdpReceiverKey(IPAddress.Any, null, port), out var receiver)
                ? receiver.GetSubscribers()
                : [];
        }
    }

    private void RemoveSubscription(
        UdpReceiverKey key,
        UdpEndpointReceiver receiver,
        UdpSubscription subscription)
    {
        lock (_sync)
        {
            // 与订阅串行处理，避免关闭已经被新任务复用的 socket。
            if (receiver.Remove(subscription))
            {
                _receivers.Remove(key);
                receiver.Dispose();
            }
        }

        var dropped = Volatile.Read(ref subscription.DroppedCount);
        if (dropped > 0)
        {
            Log.Warning("UDP 订阅结束，应用接收队列累计丢弃 {Count} 个数据报：端口 {Port}，组播组 {Group}",
                dropped, key.Port, subscription.GroupAddress?.ToString() ?? "单播");
        }
    }
}
