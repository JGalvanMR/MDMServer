using FluentValidation;
using MDMServer.Core;
using MDMServer.DTOs.Command;
using MDMServer.Validators;
using Microsoft.Extensions.Options;

namespace MDMServer.Tests;

/// <summary>
/// El catálogo es la fuente única de comandos y parámetros. Estas pruebas fijan que cubre todos los
/// comandos del servidor y que los esquemas aceptan lo que hoy usa el panel y rechazan lo que el cliente
/// Android rechazaría.
/// </summary>
public sealed class CommandCatalogTests
{
    // ── Cobertura ────────────────────────────────────────────────────────────────

    [Fact]
    public void Todos_los_comandos_del_servidor_tienen_definicion()
    {
        var sinDefinicion = MdmConstants.CommandTypes.All.Where(t => CommandCatalog.Find(t) is null).ToList();
        Assert.Empty(sinDefinicion);
    }

    [Fact]
    public void El_catalogo_no_define_comandos_desconocidos_ni_repetidos()
    {
        var tipos = CommandCatalog.All.Select(c => c.Type).ToList();
        Assert.Equal(tipos.Count, tipos.Distinct().Count());
        Assert.Empty(tipos.Except(MdmConstants.CommandTypes.All));
    }

    [Fact]
    public void Solo_reinicio_y_borrado_se_confirman_automaticamente()
    {
        var auto = CommandCatalog.All.Where(c => c.AutoConfirm).Select(c => c.Type).OrderBy(t => t).ToArray();
        Assert.Equal(new[] { "REBOOT_DEVICE", "WIPE_DATA" }, auto);
    }

    [Fact]
    public void Todo_parametro_tiene_ejemplo_y_descripcion()
    {
        foreach (var p in CommandCatalog.All.SelectMany(c => c.Params))
        {
            Assert.False(string.IsNullOrWhiteSpace(p.Description), $"{p.Name} sin descripción");
            Assert.False(string.IsNullOrWhiteSpace(p.Example), $"{p.Name} sin ejemplo");
        }
    }

    // ── Validación de parámetros ─────────────────────────────────────────────────

    [Theory]
    [InlineData("SET_SCREEN_TIMEOUT", "{\"seconds\":60}")]
    [InlineData("SET_VOLUME", "{\"level\":0}")]
    [InlineData("SET_VOLUME", "{\"level\":100}")]
    [InlineData("SET_BRIGHTNESS", "{\"level\":255}")]
    [InlineData("WIPE_DATA", "{\"confirm\":true}")]
    [InlineData("INSTALL_APP", "{\"url\":\"https://x/app.apk\",\"packageName\":\"com.a.b\"}")]
    [InlineData("SET_WIFI_CONFIG", "{\"ssid\":\"MiRed\",\"password\":\"clave123\",\"security\":\"WPA2\"}")]
    [InlineData("SET_WIFI_CONFIG", "{\"ssid\":\"Abierta\",\"security\":\"wpa2\"}")]            // enum sin distinguir mayúsculas
    [InlineData("SEND_MESSAGE", "{\"title\":\"Aviso\",\"body\":\"Texto\",\"urgent\":false}")]  // lo que envía el panel
    [InlineData("START_SCREEN_STREAM", "{\"width\":720,\"height\":1560,\"bitrate\":2000000,\"fps\":30}")] // STREAM_PARAMS del visor
    [InlineData("START_SCREEN_STREAM", null)]                                                  // todo opcional
    [InlineData("START_LOCATION_TRACK", "{\"intervalSeconds\":60,\"minDistanceMeters\":10}")]
    [InlineData("LOCK_DEVICE", null)]
    [InlineData("LOCK_DEVICE", "{}")]
    public void Parametros_validos_no_generan_problemas(string comando, string? parametros)
        => Assert.Empty(CommandCatalog.Validate(comando, parametros));

    [Theory]
    [InlineData("SET_SCREEN_TIMEOUT", null)]                          // falta
    [InlineData("SET_SCREEN_TIMEOUT", "{}")]
    [InlineData("SET_SCREEN_TIMEOUT", "{\"seconds\":4}")]             // bajo el mínimo del cliente
    [InlineData("SET_SCREEN_TIMEOUT", "{\"seconds\":3601}")]          // sobre el máximo
    [InlineData("SET_SCREEN_TIMEOUT", "{\"seconds\":\"60\"}")]        // texto en vez de número
    [InlineData("SET_SCREEN_TIMEOUT", "{\"seconds\":60.5}")]          // no entero
    [InlineData("SET_VOLUME", "{\"level\":101}")]
    [InlineData("SET_VOLUME", "{\"level\":-1}")]
    [InlineData("SET_BRIGHTNESS", "{\"level\":256}")]
    [InlineData("WIPE_DATA", "{\"confirm\":false}")]
    [InlineData("WIPE_DATA", "{\"confirm\":\"true\"}")]
    [InlineData("INSTALL_APP", "{\"url\":\"https://x/app.apk\"}")]    // falta packageName
    [InlineData("SET_WIFI_CONFIG", "{\"password\":\"x\"}")]           // falta ssid
    [InlineData("SET_WIFI_CONFIG", "{\"ssid\":\"A\",\"security\":\"WEP\"}")]
    [InlineData("SEND_MESSAGE", "{\"title\":\"Sin cuerpo\"}")]
    [InlineData("LOCK_DEVICE", "{\"nope\":1}")]                       // parámetro desconocido
    [InlineData("SET_VOLUME", "[1,2]")]                               // no es un objeto
    [InlineData("SET_VOLUME", "{no json")]
    public void Parametros_invalidos_generan_problemas(string comando, string? parametros)
        => Assert.NotEmpty(CommandCatalog.Validate(comando, parametros));

    [Fact]
    public void Un_tipo_desconocido_no_genera_problemas_de_esquema()
        => Assert.Empty(CommandCatalog.Validate("COMANDO_INEXISTENTE", "{\"x\":1}"));

    [Fact]
    public void Los_mensajes_nunca_incluyen_el_valor_recibido()
    {
        // SET_WIFI_CONFIG lleva contraseñas: un error de validación no debe filtrarlas a logs ni respuestas.
        const string secreto = "contrasena-super-secreta-123";
        var problemas = CommandCatalog.Validate(
            "SET_WIFI_CONFIG", $"{{\"ssid\":\"A\",\"password\":\"{secreto}\",\"security\":\"WEP\"}}");

        Assert.NotEmpty(problemas);
        Assert.DoesNotContain(problemas, p => p.Contains(secreto));
    }

    // ── Modos del validador ──────────────────────────────────────────────────────

    private static SendCommandValidator Validator(CommandSchemaMode mode) =>
        new(Options.Create(new CommandSchemaOptions { Mode = mode }));

    private static SendCommandRequest Req(string type, string? parameters) =>
        new("dev1", type, parameters, null, null);

    [Fact]
    public void Modo_Warn_acepta_parametros_fuera_de_esquema()
        => Assert.True(Validator(CommandSchemaMode.Warn).Validate(Req("SET_VOLUME", "{\"level\":500}")).IsValid);

    [Fact]
    public void Modo_Off_acepta_parametros_fuera_de_esquema()
        => Assert.True(Validator(CommandSchemaMode.Off).Validate(Req("SET_VOLUME", "{\"level\":500}")).IsValid);

    [Fact]
    public void Modo_Enforce_rechaza_parametros_fuera_de_esquema_con_un_mensaje_claro()
    {
        var result = Validator(CommandSchemaMode.Enforce).Validate(Req("SET_VOLUME", "{\"level\":500}"));

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.ErrorMessage.Contains("'level'") && e.ErrorMessage.Contains("100"));
    }

    [Fact]
    public void Modo_Enforce_acepta_parametros_correctos()
        => Assert.True(Validator(CommandSchemaMode.Enforce).Validate(Req("SET_VOLUME", "{\"level\":50}")).IsValid);

    [Fact]
    public void Sin_opciones_el_validador_arranca_en_modo_Warn()
        => Assert.True(new SendCommandValidator().Validate(Req("SET_VOLUME", "{\"level\":500}")).IsValid);
}
