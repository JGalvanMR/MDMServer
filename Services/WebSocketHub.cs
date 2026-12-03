using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using MDMServer.Core;
using Microsoft.Extensions.Options;

namespace MDMServer.Services;

/// <summary>
/// Gestiona todas las conexiones WebSocket activas de los dispositivos.
/// Thread-safe. Permite push directo de comandos.
/// </summary>
public interface IWebSocketHub
{
    /// <summary>
    /// Ciclo de vida de la conexión de un dispositivo. Bloquea hasta que cierra.
    /// <paramref name="onText"/> procesa cada mensaje de texto de ESTA conexión (un handler por
    /// conexión: antes era un evento global compartido, donde <c>await</c> solo esperaba al último
    /// suscriptor, las excepciones de los demás se perdían y cada mensaje se entregaba N veces).
    /// </summary>
    Task HandleConnectionAsync(string deviceId, WebSocket ws, Func<string, Task> onText, CancellationToken ct);
    Task<bool> PushCommandAsync(string deviceId, WsCommandMessage message);
    bool IsOnline(string deviceId);
    int OnlineCount { get; }
    IReadOnlyList<string> OnlineDeviceIds { get; }
    Task<bool> SendTextAsync(string deviceId, string text);

    /// <summary>Estado de la conexión WS de un dispositivo (también si está offline).</summary>
    WsDeviceStatus GetDeviceStatus(string deviceId);
}

public class WebSocketHub : IWebSocketHub
{
    private readonly ConcurrentDictionary<string, WebSocketConnection> _connections = new();
    private readonly ILogger<WebSocketHub> _logger;
    private readonly StreamingConnectionManager _connMgr;

    private readonly ConcurrentDictionary<string, DateTime> _lastConnectTime = new();
    private readonly ConcurrentDictionary<string, DeviceWsHistory> _history = new();
    private static readonly TimeSpan ReconnectCooldown = TimeSpan.FromSeconds(2);

    private readonly JsonSerializerOptions _jsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly TimeSpan _pingInterval;
    private readonly TimeSpan _pongTimeout;

    // Tamaño del buffer por lectura individual (no limita el mensaje total)
    private const int ReadBufferSize = 65536; // 64KB por chunk

    // Límite máximo de un mensaje ensamblado
    private const int MaxMessageSize = 5 * 1024 * 1024; // 5MB

    public WebSocketHub(
        ILogger<WebSocketHub> logger, StreamingConnectionManager connMgr, IOptions<WsOptions>? options = null)
    {
        _logger = logger;
        _connMgr = connMgr;
        var o = options?.Value ?? new WsOptions();
        _pingInterval = TimeSpan.FromSeconds(Math.Max(o.PingIntervalSeconds, 1));
        // El timeout debe superar al intervalo de ping, o se cerraría una conexión sana entre dos PING.
        _pongTimeout = TimeSpan.FromSeconds(Math.Max(o.PongTimeoutSeconds, o.PingIntervalSeconds + 1));
    }

    public int OnlineCount => _connections.Count(c => c.Value.IsAlive);

    public IReadOnlyList<string> OnlineDeviceIds =>
        _connections.Where(c => c.Value.IsAlive).Select(c => c.Key).ToList();

    public bool IsOnline(string deviceId) =>
        _connections.TryGetValue(deviceId, out var conn) && conn.IsAlive;

    public WsDeviceStatus GetDeviceStatus(string deviceId)
    {
        var now = DateTime.UtcNow;
        var (lastAt, lastReason) = _history.TryGetValue(deviceId, out var h) ? h.Last() : (null, null);
        var disconnects = h?.DisconnectsSince(now.AddHours(-1)) ?? 0;

        if (_connections.TryGetValue(deviceId, out var conn) && conn.IsAlive)
        {
            return new WsDeviceStatus(
                Online: true,
                ConnectionId: conn.ConnectionId,
                ConnectedAt: conn.ConnectedAt,
                ConnectedSeconds: (int)(now - conn.ConnectedAt).TotalSeconds,
                IdleSeconds: (int)conn.IdleFor(now).TotalSeconds,
                DisconnectsLastHour: disconnects,
                LastClosedAt: lastAt,
                LastCloseReason: lastReason);
        }

        return new WsDeviceStatus(false, null, null, null, null, disconnects, lastAt, lastReason);
    }

    /// <summary>
    /// Maneja el ciclo de vida completo de una conexión WS de un dispositivo.
    /// Bloquea hasta que la conexión cierra.
    /// </summary>
    public async Task HandleConnectionAsync(
        string deviceId, WebSocket ws, Func<string, Task> onText, CancellationToken ct)
    {
        var now = DateTime.UtcNow;

        // ★ FIX ANTI-STORM: Rechazar conexiones demasiado rápidas del mismo dispositivo
        if (_lastConnectTime.TryGetValue(deviceId, out var lastTime) && (now - lastTime) < ReconnectCooldown)
        {
            _logger.LogWarning("WS Storm bloqueado para {DeviceId}. Reconexión muy rápida.", deviceId);
            try
            {
                await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Reconnect too fast", CancellationToken.None);
            }
            catch { /* ignorar */ }
            return;
        }

        // Registrar el tiempo de esta nueva conexión válida
        _lastConnectTime[deviceId] = now;

        // ═══════════════════════════════════════════════════════════════════════
        // ★ FIX RAÍZ: Cerrar conexión anterior si existe
        // ═══════════════════════════════════════════════════════════════════════
        // Sin esto, cuando el Android reconecta rápido, la conexión vieja sigue
        // viva en su propio ReceiveLoopAsync. Sigue consumiendo mensajes del
        // dispositivo y disparando OnMessageText. Peor aún, cuando la vieja
        // finalmente muere, su bloque 'finally' ejecuta TryRemove y ELIMINA
        // la conexión nueva del diccionario, dejando el sistema en estado roto.
        // ═══════════════════════════════════════════════════════════════════════
        if (_connections.TryGetValue(deviceId, out var oldConn))
        {
            try
            {
                if (oldConn.IsAlive)
                {
                    _logger.LogInformation(
                        "WS cerrando conexión previa de {DeviceId} (anti-zombi)", deviceId);
                    oldConn.CloseReason = "replaced";
                    await oldConn.Ws.CloseAsync(
                        WebSocketCloseStatus.PolicyViolation,
                        "Replaced by new connection",
                        CancellationToken.None);
                }
            }
            catch { /* ignorar error al matar zombi */ }
        }

        var conn = new WebSocketConnection(ws, deviceId);
        _connections[deviceId] = conn;
        WsMetrics.ConnectionsOpened.Add(1);
        WsMetrics.ActiveConnections.Add(1);

        // Todo lo que se registre durante esta conexión lleva DeviceId y ConnectionId.
        using var logScope = _logger.BeginScope(new Dictionary<string, object>
        {
            ["DeviceId"] = deviceId,
            ["ConnectionId"] = conn.ConnectionId,
        });
        _logger.LogInformation("WS conectado: {DeviceId} (conexión {ConnectionId})", deviceId, conn.ConnectionId);

        using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pingTask = PingLoopAsync(conn, pingCts.Token);

        try
        {
            await ReceiveLoopAsync(conn, onText, ct);
        }
        catch (Exception) when (conn.CloseReason == "closed")
        {
            conn.CloseReason = "error";
            throw;
        }
        finally
        {
            pingCts.Cancel();
            try { await pingTask; } catch { /* ignore */ }

            // ═══════════════════════════════════════════════════════════════════════
            // ★ FIX RAÍZ: Solo eliminar si SOMOS la conexión activa
            // ═══════════════════════════════════════════════════════════════════════
            // Si fuimos reemplazados por una conexión nueva, NO debemos eliminar
            // al recién llegado del diccionario. ReferenceEquals verifica que
            // el objeto en el diccionario es exactamente este objeto en memoria.
            // ═══════════════════════════════════════════════════════════════════════
            if (_connections.TryGetValue(deviceId, out var currentConn)
                && ReferenceEquals(currentConn, conn))
            {
                _connections.TryRemove(deviceId, out _);
            }

            _history.GetOrAdd(deviceId, _ => new DeviceWsHistory()).Closed(DateTime.UtcNow, conn.CloseReason);
            WsMetrics.ActiveConnections.Add(-1);
            WsMetrics.ConnectionsClosed.Add(1, new KeyValuePair<string, object?>("reason", conn.CloseReason));
            _logger.LogInformation(
                "WS desconectado: {DeviceId} (conexión {ConnectionId}) motivo={Reason} duración={DurationSeconds}s",
                deviceId, conn.ConnectionId, conn.CloseReason,
                (int)(DateTime.UtcNow - conn.ConnectedAt).TotalSeconds);
        }
    }

    /// <summary>
    /// Envía un comando al dispositivo por WebSocket.
    /// Retorna false si el dispositivo no está conectado.
    /// </summary>
    public async Task<bool> PushCommandAsync(string deviceId, WsCommandMessage message)
    {
        if (!_connections.TryGetValue(deviceId, out var conn) || !conn.IsAlive)
        {
            WsMetrics.CommandPushes.Add(1, new KeyValuePair<string, object?>("result", "offline"));
            return false;
        }

        // Sin señales del dispositivo desde hace más de un timeout: el socket parece abierto pero la
        // red está caída. Se devuelve false para que el comando quede en cola y salga por polling.
        if (conn.IdleFor(DateTime.UtcNow) > _pongTimeout)
        {
            WsMetrics.CommandPushes.Add(1, new KeyValuePair<string, object?>("result", "stale"));
            _logger.LogWarning(
                "WS push omitido: {DeviceId} sin actividad desde hace {IdleSeconds}s; el comando se entregará por polling",
                deviceId, (int)conn.IdleFor(DateTime.UtcNow).TotalSeconds);
            return false;
        }

        try
        {
            var json = JsonSerializer.Serialize(message, _jsonOpts);
            var bytes = Encoding.UTF8.GetBytes(json);
            await conn.SendAsync(bytes, WebSocketMessageType.Text, true);
            WsMetrics.CommandPushes.Add(1, new KeyValuePair<string, object?>("result", "sent"));
            _logger.LogInformation(
                "WS push: DeviceId={DeviceId} CommandId={Id} Type={Type}",
                deviceId, message.CommandId, message.CommandType);
            return true;
        }
        catch (Exception ex)
        {
            WsMetrics.CommandPushes.Add(1, new KeyValuePair<string, object?>("result", "failed"));
            _logger.LogWarning(
                "WS push fallido para {DeviceId}: {Error}", deviceId, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Loop principal de recepción con soporte correcto de fragmentación WebSocket:
    /// un mensaje puede llegar en varios frames, así que se ensambla completo
    /// (do...while(!EndOfMessage)) antes de entregarlo a <paramref name="onText"/>.
    /// </summary>
    private async Task ReceiveLoopAsync(
        WebSocketConnection conn, Func<string, Task> onText, CancellationToken ct)
    {
        var buffer = new byte[ReadBufferSize];

        while (conn.IsAlive && !ct.IsCancellationRequested)
        {
            try
            {
                // ── Ensamblar el mensaje completo antes de procesarlo ──────────
                // Un mensaje WebSocket puede llegar en N frames (EndOfMessage=false
                // en los N-1 primeros). Debemos acumular todos los chunks antes
                // de emitir el evento para garantizar integridad del payload.
                using var msgStream = new MemoryStream();
                WebSocketReceiveResult result;
                bool oversized = false;
                WebSocketMessageType msgType = WebSocketMessageType.Text;

                do
                {
                    result = await conn.Ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    conn.Touch();

                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        // Completar handshake de cierre si el socket aún lo permite
                        if (conn.Ws.State == WebSocketState.Open ||
                            conn.Ws.State == WebSocketState.CloseReceived)
                        {
                            await conn.Ws.CloseAsync(
                                WebSocketCloseStatus.NormalClosure, "Cerrando", ct);
                        }
                        return;
                    }

                    msgType = result.MessageType;

                    if (!oversized)
                    {
                        msgStream.Write(buffer, 0, result.Count);

                        if (msgStream.Length > MaxMessageSize)
                        {
                            oversized = true;
                            _logger.LogError(
                                "Mensaje WS de {DeviceId} excede {Max}MB — descartado",
                                conn.DeviceId, MaxMessageSize / 1024 / 1024);
                            // Seguimos leyendo hasta EndOfMessage para no desincronizar
                            // el stream, pero descartamos el contenido.
                        }
                    }
                }
                while (!result.EndOfMessage);

                // Mensaje descartado por tamaño excesivo
                if (oversized) continue;

                var payload = msgStream.ToArray();
                if (payload.Length == 0) continue;

                // ── Despachar por tipo ────────────────────────────────────────
                if (msgType == WebSocketMessageType.Text)
                {
                    var text = Encoding.UTF8.GetString(payload);
                    try
                    {
                        await onText(text);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Un mensaje defectuoso no debe tumbar la conexión del dispositivo.
                        _logger.LogWarning(ex, "Error procesando mensaje WS de {DeviceId}", conn.DeviceId);
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (WebSocketException ex)
            {
                _logger.LogDebug("WS error {DeviceId}: {Msg}", conn.DeviceId, ex.Message);
                if (conn.CloseReason == "closed") conn.CloseReason = "error";
                break;
            }
        }
    }

    public async Task<bool> SendTextAsync(string deviceId, string text)
    {
        if (!_connections.TryGetValue(deviceId, out var conn) || !conn.IsAlive)
            return false;

        var bytes = Encoding.UTF8.GetBytes(text);
        await conn.SendAsync(bytes, WebSocketMessageType.Text, true);
        return true;
    }

    /// <summary>
    /// Cierra una conexión cuyo extremo ya no responde. No se espera el handshake de cierre completo
    /// (un peer muerto nunca lo contesta): se intenta un cierre ordenado con tope de 2 s y luego se aborta,
    /// lo que libera el <c>ReceiveAsync</c> pendiente y deja correr el bloque finally de la conexión.
    /// </summary>
    private static async Task AbortAsync(WebSocketConnection conn)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await conn.Ws.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "Pong timeout", cts.Token);
        }
        catch { /* el peer no está: se aborta igualmente */ }
        finally { conn.Ws.Abort(); }
    }

    private async Task PingLoopAsync(WebSocketConnection conn, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && conn.IsAlive)
        {
            try
            {
                await Task.Delay(_pingInterval, ct);
                if (!conn.IsAlive) break;

                var idle = conn.IdleFor(DateTime.UtcNow);
                if (idle > _pongTimeout)
                {
                    conn.CloseReason = "pong_timeout";
                    WsMetrics.PongTimeouts.Add(1);
                    _logger.LogWarning(
                        "WS sin actividad de {DeviceId} desde hace {IdleSeconds}s (límite {LimitSeconds}s): cerrando conexión",
                        conn.DeviceId, (int)idle.TotalSeconds, (int)_pongTimeout.TotalSeconds);
                    await AbortAsync(conn);
                    break;
                }

                var ping = JsonSerializer.Serialize(new { type = "PING" });
                var bytes = Encoding.UTF8.GetBytes(ping);
                await conn.SendAsync(bytes, WebSocketMessageType.Text, true);
            }
            catch { break; }
        }
    }
}

// ── Abstracción de una conexión individual ────────────────────────────────────
public class WebSocketConnection
{
    public WebSocket Ws { get; }
    public string DeviceId { get; }
    public DateTime ConnectedAt { get; } = DateTime.UtcNow;

    /// <summary>Identificador corto para correlacionar los logs de una misma conexión.</summary>
    public string ConnectionId { get; } = Guid.NewGuid().ToString("N")[..8];

    /// <summary>Por qué terminó la conexión: closed, replaced, pong_timeout o error.</summary>
    public volatile string CloseReason = "closed";

    private long _lastActivityTicks = DateTime.UtcNow.Ticks;

    /// <summary>Marca actividad del dispositivo (cualquier mensaje recibido, no solo PONG).</summary>
    public void Touch() => Interlocked.Exchange(ref _lastActivityTicks, DateTime.UtcNow.Ticks);

    /// <summary>Tiempo transcurrido sin recibir nada del dispositivo.</summary>
    public TimeSpan IdleFor(DateTime utcNow) =>
        utcNow - new DateTime(Interlocked.Read(ref _lastActivityTicks), DateTimeKind.Utc);

    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public WebSocketConnection(WebSocket ws, string deviceId)
    {
        Ws = ws;
        DeviceId = deviceId;
    }

    public bool IsAlive => Ws.State == WebSocketState.Open;

    public async Task SendAsync(byte[] data, WebSocketMessageType type, bool endOfMessage)
    {
        await _sendLock.WaitAsync();
        try
        {
            await Ws.SendAsync(data, type, endOfMessage, CancellationToken.None);
        }
        finally { _sendLock.Release(); }
    }
}