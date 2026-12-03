namespace MDMServer.Core;

/// <summary>Qué hace el servidor cuando los parámetros de un comando no cumplen su esquema.</summary>
public enum CommandSchemaMode
{
    /// <summary>No se comprueba el esquema.</summary>
    Off,
    /// <summary>Se registra una advertencia y el comando se acepta (modo de adopción).</summary>
    Warn,
    /// <summary>Se rechaza el comando con un error 400.</summary>
    Enforce,
}

/// <summary>Configuración en <c>Mdm:CommandSchema</c>.</summary>
public sealed class CommandSchemaOptions
{
    public CommandSchemaMode Mode { get; set; } = CommandSchemaMode.Warn;
}
