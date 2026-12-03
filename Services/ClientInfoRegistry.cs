using System.Collections.Concurrent;

namespace MDMServer.Services;

/// <summary>
/// Lo que el cliente Android declara sobre sí mismo en las cabeceras <c>X-Mdm-Protocol</c> y
/// <c>X-Mdm-App-Version</c>.
/// </summary>
/// <param name="ProtocolVersion">Versión de protocolo; 1 si el cliente no declara ninguna (clientes anteriores).</param>
/// <param name="AppVersion">Versión de la app (p. ej. 1.2.0), o null si no la envió.</param>
/// <param name="Declared">El cliente envió explícitamente su versión de protocolo.</param>
/// <param name="LastReportedAt">Última petición (HTTP o WebSocket) que informó este dato (UTC).</param>
public sealed record ClientInfo(int ProtocolVersion, string? AppVersion, bool Declared, DateTime LastReportedAt);

public interface IClientInfoRegistry
{
    /// <summary>Anota lo que declara un dispositivo ya autenticado, a partir de las cabeceras de su petición.</summary>
    void Report(string deviceId, IHeaderDictionary headers);

    /// <summary>Último dato conocido de un dispositivo, o null si no ha hecho peticiones desde que arrancó el servidor.</summary>
    ClientInfo? Get(string deviceId);
}

/// <summary>
/// Registro en memoria de versión de protocolo y de app por dispositivo. No se persiste: cada dispositivo lo
/// vuelve a declarar en su siguiente poll, así que tras reiniciar el servidor se repuebla solo y no hace falta
/// tocar la base de datos.
/// </summary>
public sealed class ClientInfoRegistry : IClientInfoRegistry
{
    public const string ProtocolHeader = "X-Mdm-Protocol";
    public const string AppVersionHeader = "X-Mdm-App-Version";

    /// <summary>Versión asumida para un cliente que no declara ninguna.</summary>
    public const int DefaultProtocol = 1;

    private const int MaxAppVersionLength = 50;

    private readonly ConcurrentDictionary<string, ClientInfo> _byDevice = new();

    public void Report(string deviceId, IHeaderDictionary headers)
        => _byDevice[deviceId] = Parse(headers, DateTime.UtcNow);

    public ClientInfo? Get(string deviceId)
        => _byDevice.TryGetValue(deviceId, out var info) ? info : null;

    /// <summary>
    /// Lee y sanea las cabeceras: son datos que envía el dispositivo y acaban en logs y en el panel, así que se
    /// acota la longitud y se descartan los caracteres que no sean de una versión (letras, dígitos, . - _ +).
    /// </summary>
    public static ClientInfo Parse(IHeaderDictionary headers, DateTime utcNow)
    {
        var declared = false;
        var protocol = DefaultProtocol;
        if (headers.TryGetValue(ProtocolHeader, out var p)
            && int.TryParse(p.ToString(), out var parsed) && parsed is >= 1 and <= 1000)
        {
            protocol = parsed;
            declared = true;
        }

        string? appVersion = null;
        if (headers.TryGetValue(AppVersionHeader, out var v))
        {
            var raw = v.ToString().Trim();
            if (raw.Length is > 0 and <= MaxAppVersionLength && raw.All(IsVersionChar))
                appVersion = raw;
        }

        return new ClientInfo(protocol, appVersion, declared, utcNow);
    }

    private static bool IsVersionChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+';
}
