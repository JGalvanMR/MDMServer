using System.Text.Json;

namespace MDMServer.Core;

/// <summary>Tipos de parámetro soportados (los mismos nombres que usa JSON Schema).</summary>
public static class ParamTypes
{
    public const string String = "string";
    public const string Integer = "integer";
    public const string Number = "number";
    public const string Boolean = "boolean";
}

/// <summary>Un parámetro de un comando, tal como lo lee el handler del cliente Android.</summary>
public sealed record ParamSpec(
    string Name,
    string Type,
    bool Required,
    string Description,
    string? Example = null,
    double? Min = null,
    double? Max = null,
    string[]? Enum = null,
    int? MaxLength = null,
    bool MustBeTrue = false);

/// <summary>Definición completa de un comando: metadatos para el panel + esquema de sus parámetros.</summary>
/// <param name="Since">Versión de protocolo en la que el comando apareció (el cliente debe soportarla).</param>
public sealed record CommandSpec(
    string Type,
    string Group,
    string Label,
    string Description,
    IReadOnlyList<ParamSpec> Params,
    bool Dangerous = false,
    bool RequiresDeviceOwner = true,
    int Since = 1)
{
    /// <summary>Con <c>confirm:true</c> como único parámetro, el panel lo inyecta y no muestra formulario.</summary>
    public bool AutoConfirm => Params.Count == 1 && Params[0].MustBeTrue;

    /// <summary>Algún parámetro obligatorio (el panel exige completar el formulario).</summary>
    public bool HasRequiredParams => Params.Any(p => p.Required && !p.MustBeTrue);
}

/// <summary>
/// Fuente única de verdad de los comandos del MDM: qué existen, cómo se llaman, qué parámetros aceptan y con
/// qué límites. Antes esta información estaba escrita a mano en el servidor, en el cliente Android y en el panel.
/// El panel la consume por <c>GET /api/admin/commands/catalog</c> y el servidor valida con ella los parámetros.
/// Los límites reflejan lo que realmente valida cada handler Android.
/// </summary>
public static class CommandCatalog
{
    /// <summary>Versión del protocolo que describe este catálogo. Se incrementa al romper compatibilidad.</summary>
    public const int ProtocolVersion = 1;

    private static readonly ParamSpec[] None = Array.Empty<ParamSpec>();
    private static readonly ParamSpec[] Confirm =
    {
        new("confirm", ParamTypes.Boolean, true, "Confirmación explícita de la acción destructiva.", "true", MustBeTrue: true),
    };

    private static ParamSpec Pkg(string desc = "Nombre de paquete de la app.") =>
        new("packageName", ParamTypes.String, true, desc, "com.ejemplo.app", MaxLength: 255);

    private static ParamSpec Level(string desc, int max) =>
        new("level", ParamTypes.Integer, true, desc, (max / 2).ToString(), Min: 0, Max: max);

    public static readonly IReadOnlyList<CommandSpec> All = new CommandSpec[]
    {
        // ── Dispositivo ────────────────────────────────────────────────────────────
        new(MdmConstants.CommandTypes.LockDevice, "Dispositivo", "Bloquear Pantalla", "Bloquea la pantalla inmediatamente", None),
        new(MdmConstants.CommandTypes.WakeScreen, "Dispositivo", "Encender Pantalla", "Enciende la pantalla remotamente (sin PIN)", None, RequiresDeviceOwner: false),
        new(MdmConstants.CommandTypes.RebootDevice, "Dispositivo", "Reiniciar", "Reinicia el dispositivo", Confirm, Dangerous: true),
        new(MdmConstants.CommandTypes.WipeData, "Dispositivo", "Borrar Datos (Factory)", "Restablece a valores de fábrica", Confirm, Dangerous: true),
        new(MdmConstants.CommandTypes.GetDeviceInfo, "Dispositivo", "Obtener Info", "Solicita información completa del dispositivo", None, RequiresDeviceOwner: false),
        new(MdmConstants.CommandTypes.GetBatteryDetail, "Dispositivo", "Detalle de Batería", "Estado detallado de la batería", None, RequiresDeviceOwner: false),
        new(MdmConstants.CommandTypes.SetScreenTimeout, "Dispositivo", "Timeout Pantalla", "Configura el timeout de pantalla (5–3600 s)", new[]
        {
            new ParamSpec("seconds", ParamTypes.Integer, true, "Segundos hasta apagar la pantalla.", "60", Min: 5, Max: 3600),
        }),
        new(MdmConstants.CommandTypes.RingDevice, "Dispositivo", "Hacer Sonar", "Hace sonar el dispositivo para localizarlo", new[]
        {
            new ParamSpec("seconds", ParamTypes.Integer, false, "Duración del sonido (por defecto 10).", "10", Min: 1),
        }, RequiresDeviceOwner: false),
        new(MdmConstants.CommandTypes.SetPasswordPolicy, "Dispositivo", "Política de Contraseña", "Define las reglas de la contraseña de pantalla", new[]
        {
            new ParamSpec("quality", ParamTypes.String, false, "Calidad exigida (por defecto SOMETHING).", "NUMERIC",
                Enum: new[] { "NONE", "SOMETHING", "NUMERIC", "ALPHABETIC", "ALPHANUMERIC", "COMPLEX" }),
            new ParamSpec("minLength", ParamTypes.Integer, false, "Longitud mínima.", "6", Min: 0),
            new ParamSpec("expirationDays", ParamTypes.Integer, false, "Días hasta que caduca.", "90", Min: 0),
            new ParamSpec("historySize", ParamTypes.Integer, false, "Contraseñas anteriores que no se pueden repetir.", "5", Min: 0),
            new ParamSpec("maxFailedAttempts", ParamTypes.Integer, false, "Intentos fallidos antes de borrar el dispositivo.", "10", Min: 0),
            new ParamSpec("maxTimeToLockSeconds", ParamTypes.Integer, false, "Segundos de inactividad antes de bloquear.", "300", Min: 0),
        }),

        // ── Cámara / Kiosk ─────────────────────────────────────────────────────────
        new(MdmConstants.CommandTypes.DisableCamera, "Cámara / Kiosk", "Deshabilitar Cámara", "Desactiva la cámara vía DevicePolicyManager", None),
        new(MdmConstants.CommandTypes.EnableCamera, "Cámara / Kiosk", "Habilitar Cámara", "Reactiva la cámara del dispositivo", None),
        new(MdmConstants.CommandTypes.EnableKioskMode, "Cámara / Kiosk", "Activar Kiosk Mode", "Bloquea el dispositivo a una sola app", None),
        new(MdmConstants.CommandTypes.DisableKioskMode, "Cámara / Kiosk", "Desactivar Kiosk Mode", "Sale del modo kiosco", None),
        new(MdmConstants.CommandTypes.PushConfig, "Cámara / Kiosk", "Enviar Configuración", "Aplica kiosco y/o cámara en una sola operación", new[]
        {
            new ParamSpec("kioskMode", ParamTypes.Boolean, false, "Activar o desactivar el modo kiosco.", "true"),
            new ParamSpec("cameraDisabled", ParamTypes.Boolean, false, "Deshabilitar o habilitar la cámara.", "false"),
        }),

        // ── Apps ───────────────────────────────────────────────────────────────────
        new(MdmConstants.CommandTypes.ListApps, "Apps", "Listar Apps", "Lista todas las apps del usuario instaladas", None, RequiresDeviceOwner: false),
        new(MdmConstants.CommandTypes.InstallApp, "Apps", "Instalar App", "Descarga e instala APK silenciosamente", new[]
        {
            new ParamSpec("url", ParamTypes.String, true, "URL del APK.", "https://servidor/app.apk"),
            Pkg(),
        }),
        new(MdmConstants.CommandTypes.UninstallApp, "Apps", "Desinstalar App", "Desinstala una app", new[] { Pkg() }, Dangerous: true),
        new(MdmConstants.CommandTypes.ClearAppData, "Apps", "Limpiar Datos App", "Borra datos y caché de una app", new[] { Pkg() }, Dangerous: true),
        new(MdmConstants.CommandTypes.GetAppUsage, "Apps", "Uso de Apps", "Tiempo de uso por app en las últimas horas", new[]
        {
            new ParamSpec("hours", ParamTypes.Integer, false, "Ventana en horas (por defecto 24).", "24", Min: 1),
        }, RequiresDeviceOwner: false),

        // ── Red ────────────────────────────────────────────────────────────────────
        new(MdmConstants.CommandTypes.EnableWifi, "Red", "Activar WiFi", "Enciende el WiFi", None),
        new(MdmConstants.CommandTypes.DisableWifi, "Red", "Desactivar WiFi", "Apaga el WiFi", None),
        new(MdmConstants.CommandTypes.SetWifiConfig, "Red", "Configurar WiFi", "Conecta a una red WiFi específica", new[]
        {
            new ParamSpec("ssid", ParamTypes.String, true, "Nombre de la red.", "MiRed", MaxLength: 32),
            new ParamSpec("password", ParamTypes.String, false, "Contraseña (vacía si la red es abierta).", "clave123", MaxLength: 63),
            new ParamSpec("security", ParamTypes.String, false, "Tipo de seguridad (por defecto WPA2).", "WPA2", Enum: new[] { "WPA2", "WPA", "OPEN" }),
        }),
        new(MdmConstants.CommandTypes.EnableBluetooth, "Red", "Activar Bluetooth", "Enciende el Bluetooth", None),
        new(MdmConstants.CommandTypes.DisableBluetooth, "Red", "Desactivar Bluetooth", "Apaga el Bluetooth", None),
        new(MdmConstants.CommandTypes.GetNetworkInfo, "Red", "Info de Red", "Estado de la conexión de red", None, RequiresDeviceOwner: false),

        // ── Sistema ────────────────────────────────────────────────────────────────
        new(MdmConstants.CommandTypes.SetVolume, "Sistema", "Ajustar Volumen", "Cambia el volumen (0–100)", new[] { Level("Volumen en porcentaje.", 100) }),
        new(MdmConstants.CommandTypes.SetBrightness, "Sistema", "Ajustar Brillo", "Cambia el brillo de pantalla (0–255)", new[] { Level("Brillo.", 255) }),
        new(MdmConstants.CommandTypes.GetLocation, "Sistema", "Obtener Ubicación", "Retorna la última ubicación GPS conocida", None, RequiresDeviceOwner: false),
        new(MdmConstants.CommandTypes.SendMessage, "Sistema", "Enviar Mensaje", "Muestra notificación en el dispositivo", new[]
        {
            new ParamSpec("title", ParamTypes.String, false, "Título (por defecto \"Mensaje del administrador\").", "Aviso"),
            new ParamSpec("body", ParamTypes.String, true, "Texto del mensaje.", "Regresa a tu estación"),
            new ParamSpec("urgent", ParamTypes.Boolean, false, "Reservado: el cliente actual aún no lo usa.", "false"),
        }, RequiresDeviceOwner: false),
        new(MdmConstants.CommandTypes.GetLogs, "Sistema", "Obtener Logs", "Últimas líneas del log del dispositivo", new[]
        {
            new ParamSpec("lines", ParamTypes.Integer, false, "Cantidad de líneas (por defecto 100).", "100", Min: 1),
        }, RequiresDeviceOwner: false),
        new(MdmConstants.CommandTypes.TakeScreenshot, "Sistema", "Captura de Pantalla", "Toma una captura de pantalla", None),
        new(MdmConstants.CommandTypes.StartLocationTrack, "Sistema", "Iniciar Tracking GPS", "Reporta ubicación de forma continua", new[]
        {
            new ParamSpec("intervalSeconds", ParamTypes.Integer, false, "Cada cuántos segundos reporta (por defecto 60).", "60", Min: 1),
            new ParamSpec("minDistanceMeters", ParamTypes.Number, false, "Distancia mínima entre reportes (por defecto 10).", "10", Min: 0),
        }, RequiresDeviceOwner: false),
        new(MdmConstants.CommandTypes.StopLocationTrack, "Sistema", "Detener Tracking GPS", "Detiene el reporte continuo de ubicación", None, RequiresDeviceOwner: false),

        // ── Remoto ─────────────────────────────────────────────────────────────────
        new(MdmConstants.CommandTypes.StartScreenStream, "Remoto", "Iniciar streaming", "Comienza la transmisión de pantalla en tiempo real", new[]
        {
            new ParamSpec("width", ParamTypes.Integer, false, "Ancho en píxeles (por defecto 720).", "720", Min: 1),
            new ParamSpec("height", ParamTypes.Integer, false, "Alto en píxeles (por defecto 1560).", "1560", Min: 1),
            new ParamSpec("fps", ParamTypes.Integer, false, "Cuadros por segundo (por defecto 30).", "30", Min: 1),
            new ParamSpec("bitrate", ParamTypes.Integer, false, "Bits por segundo (por defecto 2 000 000).", "2000000", Min: 1),
        }),
        new(MdmConstants.CommandTypes.StopScreenStream, "Remoto", "Detener streaming", "Detiene la transmisión de pantalla", None),
    };

    private static readonly Dictionary<string, CommandSpec> ByType =
        All.ToDictionary(c => c.Type, StringComparer.Ordinal);

    /// <summary>
    /// Fase C: null si el dispositivo soporta el comando; si no, el motivo en lenguaje claro.
    /// Un dispositivo que declara protocolo menor al que introdujo el comando no puede ejecutarlo.
    /// </summary>
    public static string? CheckCompatibility(string commandType, int deviceProtocol)
    {
        var spec = Find(commandType);
        if (spec is null || deviceProtocol >= spec.Since) return null;
        return $"El dispositivo usa el protocolo v{deviceProtocol} y {commandType} requiere v{spec.Since} o superior. " +
               "Actualiza la app del dispositivo.";
    }

    public static CommandSpec? Find(string commandType) =>
        ByType.TryGetValue(commandType, out var spec) ? spec : null;

    /// <summary>
    /// Comprueba los parámetros de un comando contra su esquema. Devuelve la lista de problemas (vacía si es válido).
    /// Los mensajes nunca incluyen el valor recibido: pueden ser contraseñas (SET_WIFI_CONFIG).
    /// </summary>
    public static IReadOnlyList<string> Validate(string commandType, string? parametersJson)
    {
        var spec = Find(commandType);
        if (spec is null) return Array.Empty<string>();   // el tipo desconocido lo rechaza otra regla

        var errors = new List<string>();
        JsonElement root = default;
        var hasObject = false;

        if (!string.IsNullOrWhiteSpace(parametersJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(parametersJson);
                root = doc.RootElement.Clone();
                if (root.ValueKind != JsonValueKind.Object)
                {
                    errors.Add("Parameters debe ser un objeto JSON.");
                    return errors;
                }
                hasObject = true;
            }
            catch (JsonException)
            {
                return new[] { "Parameters debe ser JSON válido." };
            }
        }

        // Propiedades que el comando no define
        if (hasObject)
        {
            var known = spec.Params.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var prop in root.EnumerateObject())
                if (!known.Contains(prop.Name))
                    errors.Add($"{spec.Type}: parámetro desconocido '{prop.Name}'.");
        }

        foreach (var p in spec.Params)
        {
            JsonElement value = default;
            var present = hasObject && root.TryGetProperty(p.Name, out value);

            if (!present)
            {
                if (p.Required) errors.Add($"{spec.Type}: falta el parámetro '{p.Name}'.");
                continue;
            }

            ValidateValue(spec.Type, p, value, errors);
        }

        return errors;
    }

    private static void ValidateValue(string command, ParamSpec p, JsonElement v, List<string> errors)
    {
        string Fail(string why) => $"{command}: '{p.Name}' {why}.";

        switch (p.Type)
        {
            case ParamTypes.Boolean:
                if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    errors.Add(Fail("debe ser true o false"));
                else if (p.MustBeTrue && v.ValueKind != JsonValueKind.True)
                    errors.Add(Fail("debe ser true"));
                break;

            case ParamTypes.Integer:
            case ParamTypes.Number:
                if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out var n))
                {
                    errors.Add(Fail("debe ser un número"));
                    break;
                }
                if (p.Type == ParamTypes.Integer && n != Math.Floor(n))
                    errors.Add(Fail("debe ser un entero"));
                if (p.Min is { } min && n < min) errors.Add(Fail($"debe ser ≥ {min}"));
                if (p.Max is { } max && n > max) errors.Add(Fail($"debe ser ≤ {max}"));
                break;

            case ParamTypes.String:
                if (v.ValueKind != JsonValueKind.String)
                {
                    errors.Add(Fail("debe ser texto"));
                    break;
                }
                var s = v.GetString() ?? "";
                if (p.Required && s.Length == 0) errors.Add(Fail("no puede estar vacío"));
                if (p.MaxLength is { } len && s.Length > len) errors.Add(Fail($"excede {len} caracteres"));
                if (p.Enum is { } options && !options.Contains(s, StringComparer.OrdinalIgnoreCase))
                    errors.Add(Fail($"debe ser uno de: {string.Join(", ", options)}"));
                break;
        }
    }
}
