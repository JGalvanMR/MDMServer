using System.Diagnostics.Metrics;
using System.Net.WebSockets;
using System.Text;
using MDMServer.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MDMServer.Tests;

/// <summary>
/// Detección de conexiones muertas: un dispositivo que pierde la red sin cerrar el TCP seguía contando
/// como online porque el servidor enviaba PING pero nunca comprobaba que llegara respuesta.
/// Los intervalos mínimos son de 1 s, así que cada prueba tarda unos segundos.
/// </summary>
public sealed class WebSocketLivenessTests : IAsyncLifetime
{
    // Ping cada 1 s; sin ningún mensaje del dispositivo durante 2 s, la conexión se cierra.
    private readonly WebSocketHub _hub = new(
        NullLogger<WebSocketHub>.Instance,
        new StreamingConnectionManager(),
        Options.Create(new WsOptions { PingIntervalSeconds = 1, PongTimeoutSeconds = 2 }));

    private IHost _host = null!;
    private TestServer _server = null!;

    public async Task InitializeAsync()
    {
        _host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(s => s.AddRouting())
                .Configure(app =>
                {
                    app.UseWebSockets();
                    app.UseRouting();
                    app.UseEndpoints(e => e.MapGet("/dev/{id}", async (HttpContext ctx, string id) =>
                    {
                        var ws = await ctx.WebSockets.AcceptWebSocketAsync();
                        await _hub.HandleConnectionAsync(id, ws, _ => Task.CompletedTask, ctx.RequestAborted);
                    }));
                }))
            .StartAsync();
        _server = _host.GetTestServer();
    }

    public async Task DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private Task<WebSocket> ConnectAsync(string id)
        => _server.CreateWebSocketClient().ConnectAsync(new Uri(_server.BaseAddress, $"/dev/{id}"), CancellationToken.None);

    private static Task SendAsync(WebSocket ws, string text)
        => ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

    [Fact]
    public async Task Un_dispositivo_que_no_responde_se_cierra_y_deja_de_contar_como_online()
    {
        long pongTimeouts = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (inst, l) =>
        {
            if (inst.Meter.Name == WsMetrics.MeterName && inst.Name == "mdm.ws.pong_timeouts")
                l.EnableMeasurementEvents(inst);
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref pongTimeouts, value));
        listener.Start();

        using var silent = await ConnectAsync("MUDO");
        await Wait.Until(() => _hub.IsOnline("MUDO"));

        // El cliente jamás envía nada: tras ~2–3 s el servidor debe darlo por muerto.
        await Wait.Until(() => !_hub.IsOnline("MUDO"), timeoutMs: 6000, because: "el servidor debía cerrar la conexión sin actividad");

        Assert.Equal(0, _hub.OnlineCount);

        // El estado por dispositivo (lo que consume el panel) refleja el corte y su motivo.
        var status = _hub.GetDeviceStatus("MUDO");
        Assert.False(status.Online);
        Assert.Equal("pong_timeout", status.LastCloseReason);
        Assert.Equal(1, status.DisconnectsLastHour);
        Assert.NotNull(status.LastClosedAt);
        Assert.True(Interlocked.Read(ref pongTimeouts) >= 1, "debía registrarse un pong_timeout en las métricas");
    }

    [Fact]
    public async Task Un_dispositivo_que_envia_mensajes_no_se_cierra()
    {
        using var alive = await ConnectAsync("VIVO");
        await Wait.Until(() => _hub.IsOnline("VIVO"));

        var online = _hub.GetDeviceStatus("VIVO");
        Assert.True(online.Online);
        Assert.False(string.IsNullOrEmpty(online.ConnectionId));
        Assert.True(online.ConnectedSeconds is >= 0 and < 5);
        Assert.Equal(0, online.DisconnectsLastHour);

        // Cualquier mensaje cuenta como señal de vida (no solo PONG): se envía uno cada 500 ms durante 4 s,
        // el doble del timeout.
        var until = Environment.TickCount64 + 4000;
        while (Environment.TickCount64 < until)
        {
            await SendAsync(alive, "{\"type\":\"PONG\"}");
            await Task.Delay(500);
            Assert.True(_hub.IsOnline("VIVO"), "una conexión con actividad no debe cerrarse");
        }
    }

    [Fact]
    public void IdleFor_se_reinicia_con_Touch()
    {
        var conn = new WebSocketConnection(new ClientWebSocketStub(), "X");
        var later = DateTime.UtcNow.AddSeconds(100);
        Assert.True(conn.IdleFor(later) > TimeSpan.FromSeconds(90));

        conn.Touch();
        Assert.True(conn.IdleFor(DateTime.UtcNow) < TimeSpan.FromSeconds(1));
    }

    /// <summary>WebSocket mínimo: solo hace falta construir una <see cref="WebSocketConnection"/>.</summary>
    private sealed class ClientWebSocketStub : WebSocket
    {
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus s, string? d, CancellationToken c) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus s, string? d, CancellationToken c) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> b, CancellationToken c)
            => Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));
        public override Task SendAsync(ArraySegment<byte> b, WebSocketMessageType t, bool e, CancellationToken c)
            => Task.CompletedTask;
    }
}
