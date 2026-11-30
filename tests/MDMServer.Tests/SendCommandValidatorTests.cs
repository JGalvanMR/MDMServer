using MDMServer.Core;
using MDMServer.Core.Exceptions;
using MDMServer.DTOs.Command;
using MDMServer.Services;
using MDMServer.Validators;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace MDMServer.Tests;

public class SendCommandValidatorTests
{
    private readonly SendCommandValidator _validator = new();

    private static SendCommandRequest Req(
        string type = "GET_DEVICE_INFO", string? parameters = null,
        int? priority = null, int? expires = null, string deviceId = "dev-0001")
        => new(deviceId, type, parameters, priority, expires);

    [Fact]
    public void Comando_simple_valido_pasa()
        => Assert.True(_validator.Validate(Req()).IsValid);

    [Theory]
    [InlineData("WIPE_DATA")]
    [InlineData("REBOOT_DEVICE")]
    public void Comandos_destructivos_exigen_confirm_true(string type)
    {
        Assert.False(_validator.Validate(Req(type)).IsValid);                              // sin parámetros
        Assert.False(_validator.Validate(Req(type, "{}")).IsValid);                        // sin confirm
        Assert.False(_validator.Validate(Req(type, "{\"confirm\":false}")).IsValid);       // confirm falso
        Assert.False(_validator.Validate(Req(type, "no es json")).IsValid);                // basura
        Assert.True(_validator.Validate(Req(type, "{\"confirm\":true}")).IsValid);         // correcto
    }

    [Fact]
    public void Tipo_de_comando_desconocido_es_invalido()
        => Assert.False(_validator.Validate(Req("HACK_THE_PLANET")).IsValid);

    [Fact]
    public void GRANT_SCREEN_CAPTURE_ya_no_es_un_comando_valido()
        => Assert.False(_validator.Validate(Req("GRANT_SCREEN_CAPTURE")).IsValid);

    [Theory]
    [InlineData("START_SCREEN_STREAM")]
    [InlineData("STOP_SCREEN_STREAM")]
    public void Comandos_de_streaming_WebRTC_siguen_siendo_validos(string type)
        => Assert.True(_validator.Validate(Req(type)).IsValid);

    [Theory]
    [InlineData(0, false)]
    [InlineData(11, false)]
    [InlineData(1, true)]
    [InlineData(5, true)]
    [InlineData(10, true)]
    public void Priority_debe_estar_entre_1_y_10(int priority, bool valido)
        => Assert.Equal(valido, _validator.Validate(Req(priority: priority)).IsValid);

    [Theory]
    [InlineData(0, false)]
    [InlineData(-5, false)]
    [InlineData(10081, false)]
    [InlineData(1, true)]
    [InlineData(10080, true)]
    public void ExpiresInMinutes_tiene_limites(int minutes, bool valido)
        => Assert.Equal(valido, _validator.Validate(Req(expires: minutes)).IsValid);

    [Fact]
    public void Parameters_debe_ser_JSON_valido()
    {
        Assert.False(_validator.Validate(Req(parameters: "esto no es json")).IsValid);
        Assert.False(_validator.Validate(Req(parameters: "{\"a\":")).IsValid);
        Assert.True(_validator.Validate(Req(parameters: "{\"seconds\":30}")).IsValid);
        Assert.True(_validator.Validate(Req(parameters: "   ")).IsValid); // vacío/espacios = sin parámetros
    }

    [Fact]
    public void Parameters_tiene_tamano_maximo()
    {
        var grande = "{\"x\":\"" + new string('a', 20_000) + "\"}";
        Assert.False(_validator.Validate(Req(parameters: grande)).IsValid);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void DeviceId_requerido(string deviceId)
        => Assert.False(_validator.Validate(Req(deviceId: deviceId)).IsValid);

    [Fact]
    public void DeviceId_maximo_100_caracteres()
        => Assert.False(_validator.Validate(Req(deviceId: new string('d', 101))).IsValid);

    // ── Validación centralizada: CommandService.SendAsync valida antes de tocar repositorios ──
    // Los repositorios se pasan como null: si SendAsync los usara antes de validar, lanzaría
    // NullReferenceException en lugar de MdmException. Es la regresión del bulk que se saltaba la validación.
    [Fact]
    public async Task CommandService_rechaza_WIPE_sin_confirm_antes_de_usar_repositorios()
    {
        var service = new CommandService(
            commandRepo: null!, deviceRepo: null!, config: new ConfigurationBuilder().Build(),
            telemetryRepo: null!, wsHub: new FakeHub(), sendValidator: _validator,
            logger: NullLogger<CommandService>.Instance);

        var ex = await Assert.ThrowsAsync<MdmException>(
            () => service.SendAsync(Req("WIPE_DATA"), "127.0.0.1"));

        Assert.Equal(400, ex.StatusCode);
        Assert.Equal("VALIDATION_ERROR", ex.ErrorCode);
    }

    [Fact]
    public async Task CommandService_rechaza_tipo_invalido_y_priority_fuera_de_rango()
    {
        var service = new CommandService(
            null!, null!, new ConfigurationBuilder().Build(), null!, new FakeHub(), _validator,
            NullLogger<CommandService>.Instance);

        await Assert.ThrowsAsync<MdmException>(() => service.SendAsync(Req("NOPE"), "ip"));
        await Assert.ThrowsAsync<MdmException>(() => service.SendAsync(Req(priority: 99), "ip"));
    }
}
