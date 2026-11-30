using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using MDMServer.Endpoints;
using MDMServer.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace MDMServer.Tests;

/// <summary>
/// Pruebas del canal /ws/viewer: autenticación por ticket en el handshake, límites y reenvío de la
/// señalización WebRTC (rtc_*) viewer → dispositivo. Se ejecutan contra el endpoint REAL
/// (<see cref="WebSocketEndpoints.HandleViewerWebSocket"/>) servido en memoria con TestServer.
/// </summary>
public sealed class ViewerSignalingTests : IAsyncLifetime
{
    private readonly FakeHub _hub = new();
    private readonly ViewerTicketService _tickets = new();
    private IHost _host = null!;
    private TestServer _server = null!;

    public Task InitializeAsync() => StartAsync(new Dictionary<string, string?>());

    private async Task StartAsync(Dictionary<string, string?> config)
    {
        if (_host != null) await DisposeAsync();

        _host = await new HostBuilder()
            .ConfigureAppConfiguration(c => c.AddInMemoryCollection(config))
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(s =>
                {
                    s.AddRouting();
                    s.AddLogging();
                    s.AddSingleton<IViewerTicketService>(_tickets);
                    s.AddSingleton<StreamingConnectionManager>();
                    s.AddSingleton<IWebSocketHub>(_hub);
                    s.AddSingleton<IDeviceService>(new FakeDeviceService());
                })
                .Configure(app =>
                {
                    app.UseWebSockets();
                    app.UseRouting();
                    app.UseEndpoints(e => e.MapGet("/ws/viewer", WebSocketEndpoints.HandleViewerWebSocket));
                }))
            .StartAsync();
        _server = _host.GetTestServer();
    }

    public async Task DisposeAsync()
    {
        if (_host is null) return;
        await _host.StopAsync();
        _host.Dispose();
        _host = null!;
    }

    // ── Utilidades ──────────────────────────────────────────────────────────────

    private async Task<WebSocket> ConnectAsync(string? ticket, string? origin = null)
    {
        var client = _server.CreateWebSocketClient();
        if (origin != null) client.ConfigureRequest = r => r.Headers["Origin"] = origin;
        var url = new Uri(_server.BaseAddress, ticket is null ? "/ws/viewer" : $"/ws/viewer?ticket={ticket}");
        return await client.ConnectAsync(url, CancellationToken.None);
    }

    private Task<WebSocket> ConnectWithFreshTicketAsync(string? origin = null)
        => ConnectAsync(_tickets.Issue().Ticket, origin);

    private static Task SendAsync(WebSocket ws, string json)
        => ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<string> ReceiveTextAsync(WebSocket ws, int timeoutMs = 3000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        WebSocketReceiveResult r;
        do
        {
            r = await ws.ReceiveAsync(buffer, cts.Token);
            if (r.MessageType == WebSocketMessageType.Close)
                throw new InvalidOperationException($"Cierre inesperado: {r.CloseStatus} {r.CloseStatusDescription}");
            ms.Write(buffer, 0, r.Count);
        } while (!r.EndOfMessage);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static async Task<WebSocketReceiveResult> ReceiveCloseAsync(WebSocket ws, int timeoutMs = 3000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        var buffer = new byte[4096];
        while (true)
        {
            var r = await ws.ReceiveAsync(buffer, cts.Token);
            if (r.MessageType == WebSocketMessageType.Close) return r;
        }
    }

    private static async Task WatchAsync(WebSocket ws, string deviceId = FakeDeviceService.KnownDevice)
    {
        await SendAsync(ws, JsonSerializer.Serialize(new { type = "watch", deviceId }));
        Assert.Contains("watching", await ReceiveTextAsync(ws));
    }

    // ── Autenticación en el handshake ───────────────────────────────────────────

    [Fact]
    public async Task Sin_ticket_el_handshake_se_rechaza_con_401()
    {
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(ticket: null));
        Assert.Contains("401", ex.Message);
    }

    [Fact]
    public async Task Ticket_desconocido_se_rechaza_con_401()
    {
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync("ticket-inventado"));
        Assert.Contains("401", ex.Message);
    }

    [Fact]
    public async Task El_ticket_solo_sirve_una_vez()
    {
        var ticket = _tickets.Issue().Ticket;

        using var primera = await ConnectAsync(ticket);
        Assert.Equal(WebSocketState.Open, primera.State);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(ticket));
        Assert.Contains("401", ex.Message);
    }

    [Fact]
    public async Task La_clave_admin_ya_no_autentica_por_mensaje()
    {
        // El flujo antiguo mandaba {"type":"auth","adminKey":...} tras conectar. Ahora sin ticket ni siquiera conecta.
        await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(ticket: null));
    }

    [Fact]
    public async Task Origin_no_permitido_se_rechaza_con_403()
    {
        await StartAsync(new() { ["Mdm:AllowedOrigins:0"] = "https://panel.ejemplo.com" });

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => ConnectWithFreshTicketAsync(origin: "https://malo.com"));
        Assert.Contains("403", ex.Message);
    }

    [Fact]
    public async Task Origin_permitido_conecta()
    {
        await StartAsync(new() { ["Mdm:AllowedOrigins:0"] = "https://panel.ejemplo.com" });

        using var ws = await ConnectWithFreshTicketAsync(origin: "https://panel.ejemplo.com");
        Assert.Equal(WebSocketState.Open, ws.State);
    }

    // ── watch ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Watch_de_dispositivo_inexistente_devuelve_error()
    {
        using var ws = await ConnectWithFreshTicketAsync();
        await SendAsync(ws, "{\"type\":\"watch\",\"deviceId\":\"no-existe\"}");
        Assert.Contains("Device not found", await ReceiveTextAsync(ws));
    }

    [Fact]
    public async Task Watch_con_deviceId_demasiado_largo_se_rechaza()
    {
        using var ws = await ConnectWithFreshTicketAsync();
        await SendAsync(ws, JsonSerializer.Serialize(new { type = "watch", deviceId = new string('x', 101) }));
        Assert.Contains("Device not found", await ReceiveTextAsync(ws));
    }

    [Fact]
    public async Task Json_invalido_devuelve_error_y_la_conexion_sigue_abierta()
    {
        using var ws = await ConnectWithFreshTicketAsync();
        await SendAsync(ws, "{esto no es json");
        Assert.Contains("Invalid JSON", await ReceiveTextAsync(ws));

        await WatchAsync(ws); // sigue funcionando
    }

    // ── Señalización WebRTC viewer → dispositivo ────────────────────────────────

    [Theory]
    [InlineData("rtc_request")]
    [InlineData("rtc_answer")]
    [InlineData("rtc_ice")]
    public async Task Rtc_sin_haber_elegido_dispositivo_no_reenvia_nada(string tipo)
    {
        _hub.Online.Add(FakeDeviceService.KnownDevice);
        using var ws = await ConnectWithFreshTicketAsync();

        await SendAsync(ws, JsonSerializer.Serialize(new { type = tipo, sdp = "v=0" }));

        Assert.Contains("Device offline", await ReceiveTextAsync(ws));
        Assert.Empty(_hub.Sent);
    }

    [Fact]
    public async Task Rtc_a_dispositivo_desconectado_responde_Device_offline()
    {
        using var ws = await ConnectWithFreshTicketAsync();
        await WatchAsync(ws);                       // existe, pero no está en línea

        await SendAsync(ws, "{\"type\":\"rtc_ice\",\"candidate\":\"c\"}");

        Assert.Contains("Device offline", await ReceiveTextAsync(ws));
        Assert.Empty(_hub.Sent);
    }

    [Fact]
    public async Task Rtc_answer_se_reenvia_al_dispositivo_observado_con_solo_los_campos_conocidos()
    {
        _hub.Online.Add(FakeDeviceService.KnownDevice);
        using var ws = await ConnectWithFreshTicketAsync();
        await WatchAsync(ws);

        await SendAsync(ws,
            "{\"type\":\"rtc_answer\",\"sdp\":\"v=0 answer\",\"campoMalicioso\":\"x\",\"deviceId\":\"otro-dispositivo\"}");

        await Wait.Until(() => _hub.Sent.Count == 1, because: "el rtc_answer debe llegar al dispositivo");
        var (deviceId, json) = _hub.Sent[0];

        Assert.Equal(FakeDeviceService.KnownDevice, deviceId);   // el destino lo decide el servidor, no el viewer
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("rtc_answer", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal("v=0 answer", doc.RootElement.GetProperty("sdp").GetString());
        Assert.False(doc.RootElement.TryGetProperty("campoMalicioso", out _));
        Assert.False(doc.RootElement.TryGetProperty("deviceId", out _));
    }

    [Fact]
    public async Task Rtc_ice_conserva_candidate_sdpMid_y_sdpMLineIndex()
    {
        _hub.Online.Add(FakeDeviceService.KnownDevice);
        using var ws = await ConnectWithFreshTicketAsync();
        await WatchAsync(ws);

        await SendAsync(ws,
            "{\"type\":\"rtc_ice\",\"candidate\":\"candidate:1 1 UDP 1 1.2.3.4 5 typ host\",\"sdpMid\":\"0\",\"sdpMLineIndex\":0}");

        await Wait.Until(() => _hub.Sent.Count == 1);
        using var doc = JsonDocument.Parse(_hub.Sent[0].Json);
        Assert.Equal("rtc_ice", doc.RootElement.GetProperty("type").GetString());
        Assert.StartsWith("candidate:1", doc.RootElement.GetProperty("candidate").GetString());
        Assert.Equal("0", doc.RootElement.GetProperty("sdpMid").GetString());
        Assert.Equal(0, doc.RootElement.GetProperty("sdpMLineIndex").GetInt32());
    }

    [Fact]
    public async Task Rtc_request_llega_al_dispositivo()
    {
        _hub.Online.Add(FakeDeviceService.KnownDevice);
        using var ws = await ConnectWithFreshTicketAsync();
        await WatchAsync(ws);

        await SendAsync(ws, "{\"type\":\"rtc_request\"}");

        await Wait.Until(() => _hub.Sent.Count == 1);
        using var doc = JsonDocument.Parse(_hub.Sent[0].Json);
        Assert.Equal("rtc_request", doc.RootElement.GetProperty("type").GetString());
    }

    [Fact]
    public async Task Tipos_de_mensaje_desconocidos_no_se_reenvian()
    {
        _hub.Online.Add(FakeDeviceService.KnownDevice);
        using var ws = await ConnectWithFreshTicketAsync();
        await WatchAsync(ws);

        await SendAsync(ws, "{\"type\":\"WIPE_DATA\",\"deviceId\":\"dev1\"}");
        await SendAsync(ws, "{\"type\":\"rtc_request\"}");   // marcador: cuando llegue, el anterior ya se procesó

        await Wait.Until(() => _hub.Sent.Count >= 1);
        Assert.Single(_hub.Sent);
        Assert.Contains("rtc_request", _hub.Sent[0].Json);
    }

    [Fact]
    public async Task Input_con_coordenadas_no_finitas_o_tipo_excesivo_se_descarta()
    {
        _hub.Online.Add(FakeDeviceService.KnownDevice);
        using var ws = await ConnectWithFreshTicketAsync();
        await WatchAsync(ws);

        await SendAsync(ws, "{\"type\":\"input\",\"eventType\":\"" + new string('x', 21) + "\",\"x\":1,\"y\":1}");
        await SendAsync(ws, "{\"type\":\"input\",\"eventType\":\"tap\",\"x\":10,\"y\":20}");

        await Wait.Until(() => _hub.Sent.Count >= 1);
        Assert.Single(_hub.Sent);
        using var doc = JsonDocument.Parse(_hub.Sent[0].Json);
        Assert.Equal("INPUT", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal("tap", doc.RootElement.GetProperty("eventType").GetString());
    }

    // ── Límites ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Mensaje_mayor_al_limite_cierra_la_conexion_con_MessageTooBig()
    {
        using var ws = await ConnectWithFreshTicketAsync();

        var enorme = new string('a', ViewerLimits.MaxMessageBytes + 1024);
        await SendAsync(ws, enorme);

        var close = await ReceiveCloseAsync(ws);
        Assert.Equal(WebSocketCloseStatus.MessageTooBig, close.CloseStatus);
    }

    [Fact]
    public async Task Mensaje_binario_cierra_la_conexion()
    {
        using var ws = await ConnectWithFreshTicketAsync();

        await ws.SendAsync(new byte[] { 1, 2, 3 }, WebSocketMessageType.Binary, true, CancellationToken.None);

        var close = await ReceiveCloseAsync(ws);
        Assert.Equal(WebSocketCloseStatus.InvalidMessageType, close.CloseStatus);
    }

    [Fact]
    public async Task Exceso_de_mensajes_por_segundo_cierra_la_conexion()
    {
        using var ws = await ConnectWithFreshTicketAsync();

        for (var i = 0; i < ViewerLimits.MaxMessagesPerSecond + 50; i++)
        {
            try { await SendAsync(ws, "{\"type\":\"ping\"}"); }
            catch (WebSocketException) { break; }   // el servidor ya cortó
        }

        var close = await ReceiveCloseAsync(ws);
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, close.CloseStatus);
    }

    [Fact]
    public async Task Tras_cerrar_el_viewer_no_queda_registrado()
    {
        var mgr = _host.Services.GetRequiredService<StreamingConnectionManager>();
        using var ws = await ConnectWithFreshTicketAsync();
        await Wait.Until(() => mgr.ViewerCount == 1);

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);

        await Wait.Until(() => mgr.ViewerCount == 0, because: "el viewer debe limpiarse al desconectar");
    }
}
