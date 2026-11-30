using System.Collections.Concurrent;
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

namespace MDMServer.Tests;

/// <summary>
/// Regresión del bug del evento multicast: antes todos los dispositivos compartían un evento global
/// (<c>OnMessageText</c>), de modo que cada mensaje llegaba a TODOS los handlers y las excepciones de
/// los suscriptores previos se perdían. Ahora cada conexión tiene su propio handler.
/// </summary>
public sealed class WebSocketHubTests : IAsyncLifetime
{
    private readonly WebSocketHub _hub = new(NullLogger<WebSocketHub>.Instance, new StreamingConnectionManager());
    private readonly ConcurrentDictionary<string, ConcurrentQueue<string>> _received = new();
    private IHost _host = null!;
    private TestServer _server = null!;

    /// <summary>Handler de prueba por dispositivo; el dispositivo "B" lanza al recibir "boom".</summary>
    private Task OnText(string deviceId, string text)
    {
        _received.GetOrAdd(deviceId, _ => new()).Enqueue(text);
        if (deviceId == "B" && text == "boom") throw new InvalidOperationException("fallo simulado del handler");
        return Task.CompletedTask;
    }

    private List<string> Received(string id) => _received.TryGetValue(id, out var q) ? q.ToList() : new();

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
                        await _hub.HandleConnectionAsync(id, ws, json => OnText(id, json), ctx.RequestAborted);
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
    public async Task Cada_mensaje_llega_solo_al_handler_de_su_propia_conexion()
    {
        using var a = await ConnectAsync("A");
        using var b = await ConnectAsync("B");
        await Wait.Until(() => _hub.OnlineCount == 2);

        await SendAsync(a, "de-A-1");
        await SendAsync(b, "de-B-1");
        await SendAsync(a, "de-A-2");

        await Wait.Until(() => Received("A").Count == 2 && Received("B").Count == 1);

        Assert.Equal(new[] { "de-A-1", "de-A-2" }, Received("A"));
        Assert.Equal(new[] { "de-B-1" }, Received("B"));   // antes B también recibía lo de A (y viceversa)
    }

    [Fact]
    public async Task Muchos_dispositivos_no_duplican_la_entrega()
    {
        var sockets = new List<WebSocket>();
        try
        {
            for (var i = 0; i < 10; i++) sockets.Add(await ConnectAsync($"D{i}"));
            await Wait.Until(() => _hub.OnlineCount == 10);

            await SendAsync(sockets[3], "unico");
            await Wait.Until(() => Received("D3").Count == 1);
            await Task.Delay(100);   // margen para detectar entregas duplicadas a otros handlers

            Assert.Single(Received("D3"));
            for (var i = 0; i < 10; i++)
                if (i != 3) Assert.Empty(Received($"D{i}"));
        }
        finally { foreach (var s in sockets) s.Dispose(); }
    }

    [Fact]
    public async Task Una_excepcion_del_handler_no_cierra_la_conexion_ni_pierde_mensajes_posteriores()
    {
        using var b = await ConnectAsync("B");
        await Wait.Until(() => _hub.IsOnline("B"));

        await SendAsync(b, "boom");        // el handler lanza
        await SendAsync(b, "despues");     // debe procesarse igualmente

        await Wait.Until(() => Received("B").Count == 2, because: "el mensaje posterior al fallo debe llegar");
        Assert.Equal(new[] { "boom", "despues" }, Received("B"));
        Assert.True(_hub.IsOnline("B"));
    }

    [Fact]
    public async Task El_fallo_de_un_dispositivo_no_afecta_a_otro()
    {
        using var a = await ConnectAsync("A");
        using var b = await ConnectAsync("B");
        await Wait.Until(() => _hub.OnlineCount == 2);

        await SendAsync(b, "boom");
        await SendAsync(a, "sano");

        await Wait.Until(() => Received("A").Count == 1);
        Assert.Equal(new[] { "sano" }, Received("A"));
    }

    [Fact]
    public async Task SendTextAsync_entrega_al_dispositivo_conectado()
    {
        using var a = await ConnectAsync("A");
        await Wait.Until(() => _hub.IsOnline("A"));

        Assert.True(await _hub.SendTextAsync("A", "hola"));

        var buffer = new byte[256];
        var r = await a.ReceiveAsync(buffer, new CancellationTokenSource(3000).Token);
        Assert.Equal("hola", Encoding.UTF8.GetString(buffer, 0, r.Count));
    }

    [Fact]
    public async Task SendTextAsync_a_dispositivo_desconocido_devuelve_false()
        => Assert.False(await _hub.SendTextAsync("nadie", "x"));
}
