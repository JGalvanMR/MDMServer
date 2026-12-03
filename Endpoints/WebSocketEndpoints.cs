using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using MDMServer.Services;
using Microsoft.AspNetCore.Mvc;

namespace MDMServer.Endpoints;

/// <summary>Límites del canal viewer (panel de administración).</summary>
public static class ViewerLimits
{
    /// <summary>Tamaño máximo de un mensaje del viewer. Los mensajes legítimos (SDP, ICE, input) son pequeños.</summary>
    public const int MaxMessageBytes = 64 * 1024;

    /// <summary>Mensajes por segundo por viewer antes de cortar la conexión.</summary>
    public const int MaxMessagesPerSecond = 300;

    /// <summary>Viewers simultáneos en todo el servidor.</summary>
    public const int MaxConcurrentViewers = 50;

    /// <summary>Tiempo para que un viewer recién conectado elija un dispositivo con "watch".</summary>
    public static readonly TimeSpan WatchTimeout = TimeSpan.FromSeconds(30);

    public const int MaxDeviceIdLength = 100;
    public const int MaxEventTypeLength = 20;
}

/// <summary>Mensajes que envía el panel por /ws/viewer. La autenticación va en el handshake (ticket).</summary>
public class ViewerMessage
{
    public string Type { get; set; } = "";
    public string? DeviceId { get; set; }
    public string? EventType { get; set; }
    public float? X { get; set; }
    public float? Y { get; set; }
    public int? KeyCode { get; set; }

    // Señalización WebRTC (rtc_answer / rtc_ice)
    public string? Sdp { get; set; }
    public string? Candidate { get; set; }
    public string? SdpMid { get; set; }
    public int? SdpMLineIndex { get; set; }
}

public static class WebSocketEndpoints
{
    // ══════════════════════════════════════════════════════════════════════════
    // /ws/device
    // ══════════════════════════════════════════════════════════════════════════
    public static async Task HandleDeviceWebSocket(
        HttpContext ctx,
        [FromServices] IDeviceService deviceService,
        [FromServices] ICommandService commandService,
        [FromServices] IWebSocketHub hub,
        [FromServices] StreamingConnectionManager connMgr,
        [FromServices] ILogger<WebSocketHandlerLog> logger,
        [FromServices] IClientInfoRegistry clientInfo)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = 400;
            return;
        }

        if (!ctx.Request.Headers.TryGetValue("Device-Token", out var token))
        {
            ctx.Response.StatusCode = 401;
            return;
        }

        MDMServer.Models.Device device;
        try
        {
            using var scope = ctx.RequestServices.CreateScope();
            var devSvc = scope.ServiceProvider.GetRequiredService<IDeviceService>();
            (device, _) = await devSvc.AuthenticateOrThrowAsync(token!);
        }
        catch
        {
            ctx.Response.StatusCode = 401;
            return;
        }

        clientInfo.Report(device.DeviceId, ctx.Request.Headers);

        var ws = await ctx.WebSockets.AcceptWebSocketAsync();

        // Handler propio de ESTA conexión (ya no un evento global compartido por todos los dispositivos).
        async Task OnDeviceMessage(string json)
        {
            string? msgType = null;
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("type", out var typeEl))
                    msgType = typeEl.GetString()?.ToUpperInvariant();
            }
            catch (JsonException)
            {
                logger.LogDebug("Mensaje no JSON de dispositivo {DeviceId} ignorado", device.DeviceId);
                return;
            }

            if (msgType is null or "RESULT" or "STATUS" or "PONG" or "HELLO")
            {
                await ProcessWsMessageAsync(json, device.DeviceId, commandService, deviceService, logger);
                return;
            }

            // Cualquier otro tipo (rtc_offer, rtc_ice, stream_stop…) es señalización para el panel.
            var viewers = connMgr.GetViewersForDevice(device.DeviceId);
            if (viewers.Count == 0) return;
            // ViewerConnection.SendTextAsync serializa los envíos y no lanza; en paralelo para que
            // un viewer lento no retrase a los demás.
            await Task.WhenAll(viewers.Select(v => v.SendTextAsync(json)));
        }

        try
        {
            await hub.HandleConnectionAsync(device.DeviceId, ws, OnDeviceMessage, ctx.RequestAborted);
        }
        finally
        {
            logger.LogDebug(
                "Conexión WS cerrada para {DeviceId}. Conexiones activas: {Count}",
                device.DeviceId, hub.OnlineCount);
        }
    }

    // ══════════════════════════════════════════════════════════════════════════
    // /ws/viewer?ticket=...
    // ══════════════════════════════════════════════════════════════════════════
    public static async Task HandleViewerWebSocket(
        HttpContext ctx,
        [FromServices] IDeviceService deviceService,
        [FromServices] IWebSocketHub deviceHub,
        [FromServices] StreamingConnectionManager connMgr,
        [FromServices] IViewerTicketService tickets,
        [FromServices] IConfiguration config,
        [FromServices] ILogger<WebSocketHandlerLog> logger)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = 400;
            return;
        }

        var ip = ctx.Connection.RemoteIpAddress;

        // 1) Origin permitido (si hay lista configurada).
        if (!IsOriginAllowed(ctx, config))
        {
            logger.LogWarning("[SECURITY] Viewer rechazado por Origin no permitido. IP={Ip}", ip);
            ctx.Response.StatusCode = 403;
            return;
        }

        // 2) Autenticación en el handshake: ticket de un solo uso emitido por /api/admin/viewer-ticket.
        if (!tickets.TryConsume(ctx.Request.Query["ticket"]))
        {
            logger.LogWarning("[SECURITY] Viewer rechazado: ticket inválido, caducado o ya usado. IP={Ip}", ip);
            ctx.Response.StatusCode = 401;
            return;
        }

        // 3) Tope global de viewers.
        if (connMgr.ViewerCount >= ViewerLimits.MaxConcurrentViewers)
        {
            logger.LogWarning("Viewer rechazado: límite de {Max} viewers alcanzado", ViewerLimits.MaxConcurrentViewers);
            ctx.Response.StatusCode = 503;
            return;
        }

        var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        var viewerId = Guid.NewGuid().ToString("N");
        var viewer = connMgr.AddViewer(viewerId, ws);
        logger.LogInformation("Viewer {ViewerId} conectado desde {Ip}", viewerId, ip);

        var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var msgBuf = ArrayPool<byte>.Shared.Rent(ViewerLimits.MaxMessageBytes);

        // Si no elige dispositivo (watch) a tiempo, se cierra: evita conexiones autenticadas ociosas.
        using var watchCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        watchCts.CancelAfter(ViewerLimits.WatchTimeout);

        var windowStart = Environment.TickCount64;
        var windowCount = 0;

        try
        {
            while (ws.State == WebSocketState.Open)
            {
                // ── Ensamblar un mensaje con tope duro de tamaño ────────────────
                var offset = 0;
                WebSocketReceiveResult result;
                do
                {
                    if (offset >= ViewerLimits.MaxMessageBytes)
                    {
                        logger.LogWarning("Viewer {ViewerId} excedió {Max} bytes por mensaje", viewerId, ViewerLimits.MaxMessageBytes);
                        await TryCloseAsync(ws, WebSocketCloseStatus.MessageTooBig, "Message too big");
                        return;
                    }

                    result = await ws.ReceiveAsync(
                        new ArraySegment<byte>(msgBuf, offset, ViewerLimits.MaxMessageBytes - offset),
                        watchCts.Token);

                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        logger.LogInformation("Viewer {ViewerId} cerró la conexión", viewerId);
                        return;
                    }
                    offset += result.Count;
                } while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text)
                {
                    await TryCloseAsync(ws, WebSocketCloseStatus.InvalidMessageType, "Only text supported");
                    return;
                }

                // ── Límite de tasa ──────────────────────────────────────────────
                var now = Environment.TickCount64;
                if (now - windowStart >= 1000) { windowStart = now; windowCount = 0; }
                if (++windowCount > ViewerLimits.MaxMessagesPerSecond)
                {
                    logger.LogWarning("Viewer {ViewerId} excedió {Max} mensajes/s", viewerId, ViewerLimits.MaxMessagesPerSecond);
                    await TryCloseAsync(ws, WebSocketCloseStatus.PolicyViolation, "Rate limit");
                    return;
                }

                ViewerMessage? msg;
                try
                {
                    msg = JsonSerializer.Deserialize<ViewerMessage>(
                        Encoding.UTF8.GetString(msgBuf, 0, offset), jsonOpts);
                }
                catch (JsonException)
                {
                    await viewer.SendTextAsync("{\"error\":\"Invalid JSON\"}");
                    continue;
                }

                // No se registra el contenido de los mensajes (SDP, input táctil): solo el tipo.
                switch (msg?.Type)
                {
                    case "watch":
                    {
                        var deviceId = msg.DeviceId;
                        if (string.IsNullOrEmpty(deviceId) ||
                            deviceId.Length > ViewerLimits.MaxDeviceIdLength ||
                            !await deviceService.ExistsAsync(deviceId))
                        {
                            await viewer.SendTextAsync("{\"error\":\"Device not found\"}");
                            continue;
                        }

                        connMgr.MapViewerToDevice(viewerId, deviceId);
                        watchCts.CancelAfter(Timeout.InfiniteTimeSpan); // ya eligió dispositivo
                        await viewer.SendTextAsync("{\"status\":\"watching\"}");
                        logger.LogInformation("Viewer {ViewerId} observa {DeviceId}", viewerId, deviceId);
                        break;
                    }

                    case "rtc_request" or "rtc_answer" or "rtc_ice":
                    {
                        // El servidor solo retransmite viewer → dispositivo, reconstruyendo el mensaje
                        // con campos conocidos (no se reenvía JSON arbitrario).
                        var target = connMgr.GetDeviceForViewer(viewerId);
                        var rtcMsg = JsonSerializer.Serialize(new
                        {
                            type = msg.Type,
                            sdp = msg.Sdp,
                            candidate = msg.Candidate,
                            sdpMid = msg.SdpMid,
                            sdpMLineIndex = msg.SdpMLineIndex
                        });
                        if (!await TrySendToDeviceAsync(deviceHub, target, rtcMsg, logger))
                            await viewer.SendTextAsync("{\"error\":\"Device offline\"}");
                        break;
                    }

                    case "input":
                    {
                        var target = connMgr.GetDeviceForViewer(viewerId);
                        if (target is null) break;

                        // Entradas inválidas se descartan en silencio (no hay a quién avisar con sentido).
                        if (msg.EventType is { Length: > ViewerLimits.MaxEventTypeLength }) break;
                        if (msg.X is { } x && !float.IsFinite(x)) break;
                        if (msg.Y is { } y && !float.IsFinite(y)) break;

                        var inputMsg = JsonSerializer.Serialize(new
                        {
                            type = "INPUT",
                            eventType = msg.EventType,
                            x = msg.X,
                            y = msg.Y,
                            keyCode = msg.KeyCode
                        });
                        await TrySendToDeviceAsync(deviceHub, target, inputMsg, logger);
                        break;
                    }

                    default:
                        logger.LogWarning("Viewer {ViewerId} mensaje de tipo desconocido: {Type}",
                            viewerId, msg?.Type ?? "(null)");
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
        {
            logger.LogWarning("Viewer {ViewerId} no eligió dispositivo en {Seconds}s; cerrando",
                viewerId, (int)ViewerLimits.WatchTimeout.TotalSeconds);
            await TryCloseAsync(ws, WebSocketCloseStatus.PolicyViolation, "Watch timeout");
        }
        catch (OperationCanceledException) { /* el cliente se fue */ }
        catch (WebSocketException ex)
        {
            logger.LogDebug("Viewer {ViewerId} error de WebSocket: {Error}", viewerId, ex.Message);
        }
        finally
        {
            connMgr.RemoveViewer(viewerId);
            ArrayPool<byte>.Shared.Return(msgBuf);
            logger.LogInformation("Viewer {ViewerId} desconectado", viewerId);

            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await TryCloseAsync(ws, WebSocketCloseStatus.NormalClosure, "Closed");
        }
    }

    // ══════════════════════════════════════════════════════════════════════════
    // Auxiliares
    // ══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Si Mdm:AllowedOrigins está configurado, solo esos orígenes de navegador pueden abrir el viewer.
    /// Sin lista configurada (desarrollo) se permite todo. Clientes sin cabecera Origin pasan, pero
    /// siguen necesitando ticket.
    /// </summary>
    public static bool IsOriginAllowed(HttpContext ctx, IConfiguration config)
    {
        var allowed = config.GetSection("Mdm:AllowedOrigins").Get<string[]>();
        if (allowed is null || allowed.Length == 0) return true;

        var origin = ctx.Request.Headers.Origin.ToString();
        if (string.IsNullOrEmpty(origin)) return true;

        return allowed.Contains(origin, StringComparer.OrdinalIgnoreCase);
    }

    private static async Task<bool> TrySendToDeviceAsync(
        IWebSocketHub hub, string? deviceId, string json, ILogger logger)
    {
        if (deviceId is null || !hub.IsOnline(deviceId)) return false;
        try
        {
            return await hub.SendTextAsync(deviceId, json);
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
            // El dispositivo se cayó a mitad de envío: no debe romper el bucle del viewer.
            logger.LogDebug("No se pudo enviar al dispositivo {DeviceId}: {Error}", deviceId, ex.Message);
            return false;
        }
    }

    private static async Task TryCloseAsync(WebSocket ws, WebSocketCloseStatus status, string reason)
    {
        try
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await ws.CloseAsync(status, reason, cts.Token);
            }
        }
        catch { /* el socket ya estaba roto */ }
    }

    private static async Task ProcessWsMessageAsync(
        string json,
        string deviceId,
        ICommandService cmdSvc,
        IDeviceService devSvc,
        ILogger logger)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var type = doc.RootElement.GetProperty("type").GetString()?.ToUpperInvariant();

            switch (type)
            {
                case "RESULT":
                    var commandId = doc.RootElement.GetProperty("commandId").GetInt32();
                    var success = doc.RootElement.GetProperty("success").GetBoolean();
                    var resultJson = doc.RootElement.TryGetProperty("resultJson", out var rj) ? rj.GetString() : null;
                    var errorMessage = doc.RootElement.TryGetProperty("errorMessage", out var em) ? em.GetString() : null;
                    await cmdSvc.ReportResultAsync(deviceId,
                        new MDMServer.DTOs.Poll.CommandResultRequest(
                            commandId, success, resultJson, errorMessage));
                    WsMetrics.CommandResults.Add(1, new KeyValuePair<string, object?>("success", success));
                    // Nunca se registra el contenido del resultado ni del error: pueden traer datos del dispositivo.
                    logger.LogInformation(
                        "WS resultado: DeviceId={DeviceId} CommandId={CommandId} Success={Success} ResultBytes={ResultBytes}",
                        deviceId, commandId, success, resultJson?.Length ?? 0);
                    break;

                case "STATUS":
                    var battery = doc.RootElement.TryGetProperty("batteryLevel", out var bat) ? (int?)bat.GetInt32() : null;
                    var storage = doc.RootElement.TryGetProperty("storageAvailableMB", out var sto) ? (long?)sto.GetInt64() : null;
                    var kiosk = doc.RootElement.TryGetProperty("kioskModeEnabled", out var ki) ? (bool?)ki.GetBoolean() : null;
                    var camOff = doc.RootElement.TryGetProperty("cameraDisabled", out var cam) ? (bool?)cam.GetBoolean() : null;
                    var ip = doc.RootElement.TryGetProperty("ipAddress", out var ipad) ? ipad.GetString() : null;
                    await devSvc.UpdateHeartbeatAsync(deviceId,
                        new MDMServer.DTOs.Poll.HeartbeatRequest(
                            battery, storage, kiosk ?? false, camOff ?? false, ip), ip);
                    break;

                case "PONG":
                case "HELLO":
                    break;

                default:
                    logger.LogDebug("Mensaje WS desconocido tipo={Type} de {DeviceId}", type, deviceId);
                    break;
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            // Antes era LogDebug: un RESULT mal formado se perdía sin rastro y el comando quedaba en "Sent".
            logger.LogWarning("Mensaje WS mal formado de {DeviceId}: {Err}", deviceId, ex.Message);
        }
    }
}

/// <summary>Categoría de log para los handlers WebSocket.</summary>
public sealed class WebSocketHandlerLog { }
