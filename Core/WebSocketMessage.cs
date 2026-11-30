namespace MDMServer.Core;

// ── Mensajes Servidor → Dispositivo ──────────────────────────────────────────
// (Los mensajes dispositivo → servidor se leen directamente con JsonDocument en
//  Endpoints/WebSocketEndpoints.cs: RESULT | STATUS | PONG | HELLO.)
public record WsCommandMessage(
    string Type,        // "COMMAND"
    int CommandId,
    string CommandType,
    string? Parameters,
    int Priority
);
