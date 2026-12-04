using Serilog.Core;
using Serilog.Events;

namespace RtspRecServer.Server.Logging;

/// <summary>
/// 为每条日志附加配置业务时区下的时间，供 Serilog 输出模板使用。
/// </summary>
internal sealed class BusinessTimeZoneEnricher(TimeZoneInfo timeZone) : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        var localTimestamp = TimeZoneInfo.ConvertTime(logEvent.Timestamp, timeZone);
        logEvent.AddPropertyIfAbsent(new LogEventProperty("LocalTimestamp", new ScalarValue(localTimestamp)));
    }
}
