using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.Channels;
using RtspRecServer.Server.Recording;
using RtspRecServer.Server.Recording.TsAnalysis;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services;

internal sealed class MulticastScanService : IDisposable
{
    private const double ScanWarmupSeconds = 1.0;
    private const int SubscriptionCapacity = 4096;
    private readonly ConfigurationService _configuration;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<MulticastScanService> _logger;
    private readonly UdpReceiveHub _receiverHub = new(logMembership: false);
    private readonly object _sync = new();
    private ScanRun? _run;

    public MulticastScanService(
        ConfigurationService configuration,
        IHostApplicationLifetime lifetime,
        ILogger<MulticastScanService> logger)
    {
        _configuration = configuration;
        _lifetime = lifetime;
        _logger = logger;
    }

    public List<MulticastScanInterface> GetInterfaces()
    {
        var result = new List<MulticastScanInterface>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (networkInterface.OperationalStatus is not (OperationalStatus.Up or OperationalStatus.Unknown))
                {
                    continue;
                }

                foreach (var unicast in networkInterface.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    var address = unicast.Address.ToString();
                    if (!seen.Add(address))
                    {
                        continue;
                    }

                    result.Add(new MulticastScanInterface
                    {
                        Name = networkInterface.Name,
                        Address = address,
                        Description = networkInterface.Description
                    });
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "枚举本机网卡失败");
        }

        return result
            .OrderBy(item => item.Address, StringComparer.Ordinal)
            .ToList();
    }

    public MulticastScanSnapshot Start(MulticastScanRequest request)
    {
        if (!MulticastScanTargetParser.TryParse(request, out var targets, out var error))
        {
            throw new InvalidOperationException(error);
        }

        if (!MulticastScanTargetParser.TryParseLocalAddress(request.LocalAddress, out var localAddress, out error))
        {
            throw new InvalidOperationException(error);
        }

        if (localAddress is not null &&
            !GetInterfaces().Any(item => item.Address == localAddress.ToString()))
        {
            throw new InvalidOperationException("本机不存在该网卡地址");
        }

        lock (_sync)
        {
            if (_run is { Active: true })
            {
                throw new InvalidOperationException("已有组播扫描正在进行");
            }

            var run = new ScanRun(Guid.NewGuid(), request, targets, localAddress, _lifetime.ApplicationStopping);
            _run = run;
            _ = Task.Run(() => RunAsync(run));
            return Snapshot(run);
        }
    }

    public MulticastScanSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            return _run is null ? new MulticastScanSnapshot() : Snapshot(_run);
        }
    }

    public bool Stop()
    {
        lock (_sync)
        {
            if (_run is not { Active: true } run)
            {
                return false;
            }

            run.Stopping = true;
            run.Cancellation.Cancel();
            return true;
        }
    }

    public MulticastScanResult? FindResult(Guid scanId, string resultId)
    {
        lock (_sync)
        {
            if (_run is null || _run.Id != scanId)
            {
                return null;
            }

            return _run.Results.FirstOrDefault(result => result.Id == resultId);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_run is { Active: true } run)
            {
                run.Stopping = true;
                run.Cancellation.Cancel();
            }
        }
    }

    private async Task RunAsync(ScanRun run)
    {
        try
        {
            var existingChannels = BuildExistingChannelMap();
            var pending = new List<MulticastScanTarget>();
            lock (_sync)
            {
                foreach (var target in run.Targets)
                {
                    if (run.Request.SkipExisting && existingChannels.ContainsKey(target.Id))
                    {
                        run.SkippedExisting++;
                        run.CompletedTargets++;
                    }
                    else
                    {
                        pending.Add(target);
                    }
                }
            }

            await Parallel.ForEachAsync(pending, new ParallelOptions
            {
                CancellationToken = run.Cancellation.Token,
                MaxDegreeOfParallelism = Math.Clamp(run.Request.Concurrency, 1, 16)
            }, async (target, token) =>
            {
                lock (_sync)
                {
                    run.ActiveTargets++;
                }

                try
                {
                    var result = await ScanTargetAsync(target, run.Request.DurationSeconds, run.LocalAddress, token);
                    lock (_sync)
                    {
                        if (result is not null && !token.IsCancellationRequested)
                        {
                            if (existingChannels.TryGetValue(target.Id, out var channel))
                            {
                                result = result with
                                {
                                    ExistingChannelId = channel.Id,
                                    ExistingChannelName = channel.Name
                                };
                            }

                            run.Results.Add(result);
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "组播扫描目标失败: {Group}:{Port}", target.GroupAddress, target.Port);
                }
                finally
                {
                    lock (_sync)
                    {
                        run.ActiveTargets--;
                        if (!token.IsCancellationRequested)
                        {
                            run.CompletedTargets++;
                        }
                    }
                }
            });
        }
        catch (OperationCanceledException) when (run.Cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                run.ErrorMessage = ex.Message;
            }
            _logger.LogWarning(ex, "组播扫描失败");
        }
        finally
        {
            lock (_sync)
            {
                run.Status = run.Cancellation.IsCancellationRequested
                    ? "stopped"
                    : run.ErrorMessage is null ? "completed" : "failed";
                run.Stopping = false;
                run.FinishedAt = DateTimeOffset.UtcNow;
                run.Cancellation.Dispose();
            }
        }
    }

    private async Task<MulticastScanResult?> ScanTargetAsync(
        MulticastScanTarget target,
        int durationSeconds,
        IPAddress? localAddress,
        CancellationToken token)
    {
        var startedAt = Stopwatch.GetTimestamp();
        using var session = new TsLiveAnalysisSession(
            $"{target.GroupAddress}:{target.Port}",
            continuityWarmupSeconds: ScanWarmupSeconds,
            resolveVideoResolution: true,
            includeServiceMetadata: true);
        bool? isRtp = null;
        var receivedData = false;

        try
        {
            await using var subscription = _receiverHub.Subscribe(
                target.GroupAddress,
                localAddress,
                target.Port,
                capacity: SubscriptionCapacity);
            using var sampleCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            sampleCancellation.CancelAfter(TimeSpan.FromSeconds(durationSeconds));

            while (true)
            {
                UdpDatagram datagram;
                try
                {
                    datagram = await subscription.ReadAsync(sampleCancellation.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ChannelClosedException)
                {
                    break;
                }

                using (datagram)
                {
                    var payload = datagram.Payload.Span;
                    if (isRtp is null)
                    {
                        if (payload.Length > 0 && payload[0] == 0x47 && MpegTsValidator.LooksLikeMpegTs(payload))
                        {
                            isRtp = false;
                        }
                        else if (RtpPayloadParser.TryGetRtpPayloadSegment(payload, out var offset, out var length) &&
                                 MpegTsValidator.LooksLikeMpegTs(payload.Slice(offset, length)))
                        {
                            isRtp = true;
                        }
                        else
                        {
                            continue;
                        }
                    }

                    if (isRtp == true)
                    {
                        if (!RtpPayloadParser.TryGetRtpPayloadSegment(payload, out var offset, out var length))
                        {
                            continue;
                        }

                        session.Append(payload.Slice(offset, length));
                    }
                    else
                    {
                        session.Append(payload);
                    }

                    receivedData = true;
                }
            }

            if (token.IsCancellationRequested || !receivedData)
            {
                return null;
            }

            var summary = session.Complete();
            if (summary is null || summary.PacketCount == 0)
            {
                return null;
            }

            var services = session.Services.Values.ToArray();
            var programs = session.Programs.Keys.ToArray();
            var service = services.FirstOrDefault(item => !string.IsNullOrWhiteSpace(item.ServiceName))
                ?? services.FirstOrDefault(item => !string.IsNullOrWhiteSpace(item.ProviderName));
            var programNumber = programs.Length > 0
                ? programs[0]
                : services.Length > 0 ? services[0].ServiceId : (int?)null;
            var rtp = isRtp == true;

            return new MulticastScanResult
            {
                Id = target.Id,
                GroupAddress = target.GroupAddress.ToString(),
                Port = target.Port,
                Protocol = rtp ? "rtp" : "udp",
                Url = MulticastScanTargetParser.BuildUrl(target.GroupAddress, target.Port, rtp, localAddress),
                ServiceName = string.IsNullOrWhiteSpace(service?.ServiceName) ? null : service.ServiceName,
                ProviderName = string.IsNullOrWhiteSpace(service?.ProviderName) ? null : service.ProviderName,
                ProgramNumber = programNumber,
                Resolution = session.Resolution,
                BitrateKbps = summary.BitrateKbps > 0 ? summary.BitrateKbps : null,
                VideoBitrateKbps = summary.VideoBitrateKbps is > 0 ? summary.VideoBitrateKbps : null,
                AudioBitrateKbps = summary.AudioBitrateKbps is > 0 ? summary.AudioBitrateKbps : null,
                VideoTracks = summary.VideoTracks,
                AudioTracks = summary.AudioTracks,
                TsVerdict = summary.Verdict,
                ErrorCount = summary.ErrorCount,
                WarningCount = summary.WarningCount,
                PacketCount = summary.PacketCount,
                ElapsedSeconds = Math.Round(Stopwatch.GetElapsedTime(startedAt).TotalSeconds, 1),
                FoundAt = DateTimeOffset.UtcNow
            };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is SocketException or InvalidOperationException or ObjectDisposedException)
        {
            _logger.LogDebug(ex, "组播扫描无法接收: {Group}:{Port}", target.GroupAddress, target.Port);
            return null;
        }
    }

    private Dictionary<string, ChannelConfig> BuildExistingChannelMap()
    {
        var result = new Dictionary<string, ChannelConfig>(StringComparer.Ordinal);
        foreach (var channel in _configuration.GetChannels())
        {
            if (!DirectUdpSourceParser.TryParse(channel.Url, out var source, out _) || source is null)
            {
                continue;
            }

            result.TryAdd($"{source.GroupAddress}-{source.Port}", channel);
        }

        return result;
    }

    private static MulticastScanSnapshot Snapshot(ScanRun run)
    {
        var results = run.Results
            .OrderBy(result => IPAddress.TryParse(result.GroupAddress, out var address) ? ToUInt32(address) : uint.MaxValue)
            .ThenBy(result => result.Port)
            .ToList();
        var elapsed = run.FinishedAt is { } finished
            ? (finished - run.StartedAt).TotalSeconds
            : run.Clock.Elapsed.TotalSeconds;
        return new MulticastScanSnapshot
        {
            Status = run.Status,
            ScanId = run.Id,
            Request = run.Request,
            TotalTargets = run.Targets.Count,
            CompletedTargets = run.CompletedTargets,
            ActiveTargets = run.ActiveTargets,
            SkippedExisting = run.SkippedExisting,
            FoundCount = results.Count,
            Stopping = run.Stopping,
            StartedAt = run.StartedAt,
            FinishedAt = run.FinishedAt,
            ElapsedSeconds = Math.Round(Math.Max(0, elapsed), 1),
            ErrorMessage = run.ErrorMessage,
            Results = results
        };
    }

    private static uint ToUInt32(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
    }

    private sealed class ScanRun
    {
        public ScanRun(
            Guid id,
            MulticastScanRequest request,
            List<MulticastScanTarget> targets,
            IPAddress? localAddress,
            CancellationToken stopping)
        {
            Id = id;
            Request = request;
            Targets = targets;
            LocalAddress = localAddress;
            Cancellation = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        }

        public Guid Id { get; }
        public MulticastScanRequest Request { get; }
        public List<MulticastScanTarget> Targets { get; }
        public IPAddress? LocalAddress { get; }
        public CancellationTokenSource Cancellation { get; }
        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset? FinishedAt { get; set; }
        public string Status { get; set; } = "scanning";
        public bool Stopping { get; set; }
        public string? ErrorMessage { get; set; }
        public int CompletedTargets { get; set; }
        public int ActiveTargets { get; set; }
        public int SkippedExisting { get; set; }
        public List<MulticastScanResult> Results { get; } = [];
        public Stopwatch Clock { get; } = Stopwatch.StartNew();
        public bool Active => Status == "scanning";
    }
}
