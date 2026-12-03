using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Options;

namespace MDMServer.Services;

/// <summary>
/// Vuelca a los logs, cada <see cref="WsOptions.MetricsLogIntervalSeconds"/>, el resumen de lo ocurrido en la
/// capa WebSocket durante el intervalo. Es la salida mínima de las métricas mientras no haya un backend
/// (Prometheus, Application Insights…) donde exportarlas.
/// </summary>
public sealed class WsMetricsReporter : BackgroundService
{
    private readonly ILogger<WsMetricsReporter> _logger;
    private readonly IWebSocketHub _hub;
    private readonly WsOptions _options;
    private readonly ConcurrentDictionary<string, long> _totals = new();
    private Dictionary<string, long> _previous = new();

    public WsMetricsReporter(
        ILogger<WsMetricsReporter> logger, IWebSocketHub hub, IOptions<WsOptions> options)
    {
        _logger = logger;
        _hub = hub;
        _options = options.Value;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_options.MetricsLogIntervalSeconds <= 0) return;

        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == WsMetrics.MeterName) l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((inst, value, tags, _) => Add(inst, value, tags));
        listener.SetMeasurementEventCallback<int>((inst, value, tags, _) => Add(inst, value, tags));
        listener.Start();

        var interval = TimeSpan.FromSeconds(_options.MetricsLogIntervalSeconds);
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                LogSummary(interval);
        }
        catch (OperationCanceledException) { /* apagado normal */ }
    }

    private void Add(Instrument inst, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        // Una sola etiqueta por instrumento: se incorpora a la clave (p. ej. closed[pong_timeout]).
        var key = tags.Length > 0 ? $"{inst.Name}[{tags[0].Value}]" : inst.Name;
        _totals.AddOrUpdate(key, value, (_, current) => current + value);
    }

    private void LogSummary(TimeSpan interval)
    {
        var snapshot = _totals.ToDictionary(kv => kv.Key, kv => kv.Value);
        var deltas = snapshot
            .Where(kv => !kv.Key.StartsWith("mdm.ws.connections.active", StringComparison.Ordinal))
            .Select(kv => (kv.Key, Delta: kv.Value - _previous.GetValueOrDefault(kv.Key)))
            .Where(x => x.Delta != 0)
            .OrderBy(x => x.Key)
            .Select(x => $"{x.Key.Replace("mdm.ws.", "")}={x.Delta}");
        _previous = snapshot;

        _logger.LogInformation(
            "Métricas WS (últimos {Seconds}s): conectados={Active}; {Deltas}",
            (int)interval.TotalSeconds, _hub.OnlineCount,
            string.Join(' ', deltas) is { Length: > 0 } s ? s : "sin actividad");
    }
}
