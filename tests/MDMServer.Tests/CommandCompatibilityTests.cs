using MDMServer.Core;
using MDMServer.Core.Exceptions;
using MDMServer.DTOs.Command;
using MDMServer.Services;
using MDMServer.Validators;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace MDMServer.Tests;

/// <summary>Fase C: un comando que el protocolo del dispositivo no soporta se rechaza en vez de encolarse.</summary>
public sealed class CommandCompatibilityTests
{
    private sealed class FixedRegistry(ClientInfo? info) : IClientInfoRegistry
    {
        public void Report(string deviceId, IHeaderDictionary headers) { }
        public ClientInfo? Get(string deviceId) => info;
    }

    private static CommandService Service(ClientInfo? info) => new(
        commandRepo: null!, deviceRepo: null!, config: new ConfigurationBuilder().Build(),
        telemetryRepo: null!, wsHub: new FakeHub(), sendValidator: new SendCommandValidator(),
        logger: NullLogger<CommandService>.Instance, clientInfo: new FixedRegistry(info));

    private static SendCommandRequest Req(string type = "GET_DEVICE_INFO")
        => new("dev-0001", type, null, null, null);

    [Fact]
    public void Todo_comando_actual_es_compatible_con_el_protocolo_1()
    {
        foreach (var spec in CommandCatalog.All)
            Assert.Null(CommandCatalog.CheckCompatibility(spec.Type, 1));
    }

    [Fact]
    public void Un_protocolo_anterior_al_del_comando_se_rechaza_con_motivo_claro()
    {
        var motivo = CommandCatalog.CheckCompatibility("GET_DEVICE_INFO", 0);

        Assert.NotNull(motivo);
        Assert.Contains("GET_DEVICE_INFO", motivo);
        Assert.Contains("v1", motivo);
    }

    [Fact]
    public void Un_comando_desconocido_no_se_juzga_aqui()
        => Assert.Null(CommandCatalog.CheckCompatibility("NOPE", 0));

    [Fact]
    public async Task El_servicio_rechaza_con_422_antes_de_tocar_repositorios()
    {
        var info = new ClientInfo(0, "0.9", true, DateTime.UtcNow);

        var ex = await Assert.ThrowsAsync<MdmException>(() => Service(info).SendAsync(Req(), "ip"));

        Assert.Equal(422, ex.StatusCode);
        Assert.Equal("COMMAND_NOT_SUPPORTED", ex.ErrorCode);
    }

    [Fact]
    public async Task Un_dispositivo_compatible_o_desconocido_pasa_la_comprobacion()
    {
        // Pasada la compatibilidad, SendAsync llega a deviceRepo (null aquí): NullReference prueba que no se rechazó antes.
        var compatible = new ClientInfo(1, null, false, DateTime.UtcNow);
        await Assert.ThrowsAsync<NullReferenceException>(() => Service(compatible).SendAsync(Req(), "ip"));
        await Assert.ThrowsAsync<NullReferenceException>(() => Service(null).SendAsync(Req(), "ip"));
    }
}
