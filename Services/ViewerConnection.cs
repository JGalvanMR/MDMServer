using System.Net.WebSockets;
using System.Text;

namespace MDMServer.Services;

/// <summary>
/// Un viewer (panel) conectado. Serializa los envíos: <see cref="WebSocket.SendAsync(ArraySegment{byte}, WebSocketMessageType, bool, CancellationToken)"/>
/// no admite envíos concurrentes, y aquí escriben a la vez el reenvío desde el dispositivo y las
/// respuestas propias del servidor al viewer.
/// </summary>
public sealed class ViewerConnection
{
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(2);

    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public string ViewerId { get; }
    public WebSocket Ws { get; }

    public ViewerConnection(string viewerId, WebSocket ws)
    {
        ViewerId = viewerId;
        Ws = ws;
    }

    public bool IsOpen => Ws.State == WebSocketState.Open;

    /// <summary>Envía texto. Nunca lanza: devuelve false si el viewer está cerrado, lento o falla.</summary>
    public async Task<bool> SendTextAsync(string text)
    {
        if (!IsOpen) return false;

        using var cts = new CancellationTokenSource(SendTimeout);
        try
        {
            await _sendLock.WaitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            return false; // otro envío lo tiene bloqueado demasiado tiempo
        }

        try
        {
            if (!IsOpen) return false;
            var bytes = Encoding.UTF8.GetBytes(text);
            await Ws.SendAsync(bytes, WebSocketMessageType.Text, true, cts.Token);
            return true;
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            return false;
        }
        finally
        {
            _sendLock.Release();
        }
    }
}
