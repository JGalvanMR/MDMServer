using MDMServer.Services;
using Microsoft.AspNetCore.Http;

namespace MDMServer.Tests;

/// <summary>
/// Las cabeceras X-Mdm-* las envía el dispositivo y terminan en logs y en el panel: se leen con tolerancia
/// (un cliente anterior no las manda) y se sanean (un valor hostil no debe pasar tal cual).
/// </summary>
public sealed class ClientInfoRegistryTests
{
    private static IHeaderDictionary Headers(string? protocol = null, string? app = null)
    {
        var h = new HeaderDictionary();
        if (protocol is not null) h[ClientInfoRegistry.ProtocolHeader] = protocol;
        if (app is not null) h[ClientInfoRegistry.AppVersionHeader] = app;
        return h;
    }

    [Fact]
    public void Un_cliente_que_declara_version_queda_registrado()
    {
        var info = ClientInfoRegistry.Parse(Headers("2", "1.4.0"), DateTime.UtcNow);

        Assert.True(info.Declared);
        Assert.Equal(2, info.ProtocolVersion);
        Assert.Equal("1.4.0", info.AppVersion);
    }

    [Fact]
    public void Un_cliente_anterior_sin_cabeceras_se_asume_en_protocolo_1()
    {
        var info = ClientInfoRegistry.Parse(Headers(), DateTime.UtcNow);

        Assert.False(info.Declared);
        Assert.Equal(ClientInfoRegistry.DefaultProtocol, info.ProtocolVersion);
        Assert.Null(info.AppVersion);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("1001")]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData("2.5")]
    public void Un_protocolo_invalido_se_ignora_y_se_asume_1(string valor)
    {
        var info = ClientInfoRegistry.Parse(Headers(valor), DateTime.UtcNow);

        Assert.False(info.Declared);
        Assert.Equal(1, info.ProtocolVersion);
    }

    [Theory]
    [InlineData("1.2.0-debug+5", "1.2.0-debug+5")]
    [InlineData("  1.0  ", "1.0")]                       // se recorta
    [InlineData("1.0\nSet-Cookie: x", null)]              // salto de línea: posible inyección en logs
    [InlineData("<script>alert(1)</script>", null)]
    [InlineData("v 1.0", null)]                           // espacios internos
    [InlineData("", null)]
    public void La_version_de_app_se_sanea(string entrada, string? esperado)
    {
        var info = ClientInfoRegistry.Parse(Headers("1", entrada), DateTime.UtcNow);
        Assert.Equal(esperado, info.AppVersion);
    }

    [Fact]
    public void Una_version_de_app_demasiado_larga_se_descarta()
    {
        var info = ClientInfoRegistry.Parse(Headers("1", new string('9', 51)), DateTime.UtcNow);
        Assert.Null(info.AppVersion);
    }

    [Fact]
    public void El_registro_guarda_lo_ultimo_que_declaro_cada_dispositivo()
    {
        var registry = new ClientInfoRegistry();
        Assert.Null(registry.Get("dev1"));

        registry.Report("dev1", Headers("1", "1.0.0"));
        registry.Report("dev2", Headers("2", "2.0.0"));
        registry.Report("dev1", Headers("1", "1.1.0"));      // actualización de la app

        Assert.Equal("1.1.0", registry.Get("dev1")!.AppVersion);
        Assert.Equal(2, registry.Get("dev2")!.ProtocolVersion);
        Assert.Null(registry.Get("dev3"));
    }
}
