using System.Diagnostics.Metrics;

namespace MDMServer.Services;

/// <summary>
/// Parámetros de la capa WebSocket. Se enlazan desde la sección <c>Mdm:Ws</c> de la configuración;
/// los valores por defecto son los de producción (las pruebas los reducen).
/// </summary>
public sealed class WsOptions
{
    /// <summary>Cada cuánto el servidor envía PING a un dispositivo.</summary>
    public int PingIntervalSeconds { get; set; } = 30;

    /// <summary>
    /// Sin ningún mensaje del dispositivo durante este tiempo la conexión se considera muerta y se cierra.
    /// Debe ser mayor que <see cref="PingIntervalSeconds"/> (por defecto, 3 intervalos).
    /// </summary>
    public int PongTimeoutSeconds { get; set; } = 90;

    /// <summary>Cada cuánto se vuelca el resumen de métricas WS a los logs (0 = desactivado).</summary>
    public int MetricsLogIntervalSeconds { get; set; } = 60;
}

/// <summary>
/// Métricas de la capa WebSocket (System.Diagnostics.Metrics, sin dependencias externas).
/// Se pueden leer con <c>dotnet-counters</c>, exportar a OpenTelemetry/Prometheus más adelante,
/// o ver como resumen periódico en los logs (<see cref="WsMetricsReporter"/>).
/// </summary>
public static class WsMetrics
{
    public const string MeterName = "MDMServer.Ws";

    private static readonly Meter Meter = new(MeterName, "1.0.0");

    /// <summary>Conexiones de dispositivos abiertas ahora mismo.</summary>
    public static readonly UpDownCounter<int> ActiveConnections =
        Meter.CreateUpDownCounter<int>("mdm.ws.connections.active");

    public static readonly Counter<long> ConnectionsOpened =
        Meter.CreateCounter<long>("mdm.ws.connections.opened");

    /// <summary>Etiqueta <c>reason</c>: closed, replaced, pong_timeout, error.</summary>
    public static readonly Counter<long> ConnectionsClosed =
        Meter.CreateCounter<long>("mdm.ws.connections.closed");

    public static readonly Counter<long> PongTimeouts =
        Meter.CreateCounter<long>("mdm.ws.pong_timeouts");

    /// <summary>Etiqueta <c>result</c>: sent, failed, offline, stale.</summary>
    public static readonly Counter<long> CommandPushes =
        Meter.CreateCounter<long>("mdm.ws.command_pushes");

    /// <summary>Etiqueta <c>success</c>: true/false.</summary>
    public static readonly Counter<long> CommandResults =
        Meter.CreateCounter<long>("mdm.ws.command_results");
}
