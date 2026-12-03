namespace MDMServer.Services;

/// <summary>
/// Estado de la conexión WebSocket de un dispositivo, pensado para el panel de Monitoreo.
/// </summary>
/// <param name="Online">Hay una conexión WS abierta ahora mismo.</param>
/// <param name="ConnectionId">Id corto de la conexión actual (el mismo que aparece en los logs).</param>
/// <param name="ConnectedAt">Cuándo se abrió la conexión actual (UTC).</param>
/// <param name="ConnectedSeconds">Segundos que lleva abierta la conexión actual.</param>
/// <param name="IdleSeconds">Segundos desde el último mensaje recibido del dispositivo.</param>
/// <param name="DisconnectsLastHour">Caídas de conexión en la última hora (un reemplazo por reconexión no cuenta).</param>
/// <param name="LastClosedAt">Cuándo terminó la última conexión (UTC), si el servidor la vio.</param>
/// <param name="LastCloseReason">closed, pong_timeout o error.</param>
public sealed record WsDeviceStatus(
    bool Online,
    string? ConnectionId,
    DateTime? ConnectedAt,
    int? ConnectedSeconds,
    int? IdleSeconds,
    int DisconnectsLastHour,
    DateTime? LastClosedAt,
    string? LastCloseReason);

/// <summary>
/// Historial en memoria de las desconexiones de un dispositivo (se pierde al reiniciar el servidor).
/// Acotado a las últimas <see cref="MaxEvents"/> para no crecer sin límite.
/// </summary>
internal sealed class DeviceWsHistory
{
    private const int MaxEvents = 50;
    private readonly object _lock = new();
    private readonly Queue<DateTime> _disconnects = new();

    public DateTime? LastClosedAt { get; private set; }
    public string? LastCloseReason { get; private set; }

    /// <summary>Un cierre por "replaced" es el dispositivo reconectando y no cuenta como caída.</summary>
    public void Closed(DateTime utcNow, string reason)
    {
        lock (_lock)
        {
            if (reason == "replaced") return;
            LastClosedAt = utcNow;
            LastCloseReason = reason;
            _disconnects.Enqueue(utcNow);
            while (_disconnects.Count > MaxEvents) _disconnects.Dequeue();
        }
    }

    public int DisconnectsSince(DateTime since)
    {
        lock (_lock) return _disconnects.Count(t => t >= since);
    }

    public (DateTime? At, string? Reason) Last()
    {
        lock (_lock) return (LastClosedAt, LastCloseReason);
    }
}
