using System.Collections.Concurrent;
using System.Net.WebSockets;

namespace MDMServer.Services;

/// <summary>Registro de viewers conectados y de qué dispositivo observa cada uno.</summary>
public class StreamingConnectionManager
{
    // viewerId → conexión del viewer
    private readonly ConcurrentDictionary<string, ViewerConnection> _viewers = new();

    // viewerId → deviceId
    private readonly ConcurrentDictionary<string, string> _viewerToDevice = new();

    // deviceId → set de viewerIds activos
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _deviceToViewers = new();

    public int ViewerCount => _viewers.Count;

    public ViewerConnection AddViewer(string viewerId, WebSocket ws)
    {
        var viewer = new ViewerConnection(viewerId, ws);
        _viewers[viewerId] = viewer;
        return viewer;
    }

    public void MapViewerToDevice(string viewerId, string deviceId)
    {
        // Remover mapping anterior si existe
        if (_viewerToDevice.TryGetValue(viewerId, out var oldDeviceId))
        {
            if (_deviceToViewers.TryGetValue(oldDeviceId, out var oldViewers))
            {
                oldViewers.TryRemove(viewerId, out _);
                if (oldViewers.IsEmpty)
                    _deviceToViewers.TryRemove(oldDeviceId, out _);
            }
        }

        _viewerToDevice[viewerId] = deviceId;

        var viewers = _deviceToViewers.GetOrAdd(
            deviceId, _ => new ConcurrentDictionary<string, byte>());

        viewers[viewerId] = 0;
    }

    /// <summary>
    /// Viewers abiertos que observan un dispositivo. Limpia en línea las entradas de viewers que se
    /// cayeron sin pasar por <see cref="RemoveViewer"/> (ConcurrentDictionary.TryRemove es atómico).
    /// </summary>
    public List<ViewerConnection> GetViewersForDevice(string deviceId)
    {
        if (!_deviceToViewers.TryGetValue(deviceId, out var viewers))
            return new List<ViewerConnection>();

        var result = new List<ViewerConnection>();
        var stale = new List<string>();

        foreach (var viewerId in viewers.Keys)
        {
            if (_viewers.TryGetValue(viewerId, out var viewer) && viewer.IsOpen)
                result.Add(viewer);
            else
                stale.Add(viewerId);
        }

        foreach (var id in stale)
        {
            viewers.TryRemove(id, out _);
            _viewers.TryRemove(id, out _);
            _viewerToDevice.TryRemove(id, out _);
        }

        if (viewers.IsEmpty)
            _deviceToViewers.TryRemove(deviceId, out _);

        return result;
    }

    public string? GetDeviceForViewer(string viewerId)
        => _viewerToDevice.TryGetValue(viewerId, out var deviceId) ? deviceId : null;

    public void RemoveViewer(string viewerId)
    {
        if (_viewerToDevice.TryRemove(viewerId, out var deviceId))
        {
            if (_deviceToViewers.TryGetValue(deviceId, out var viewers))
            {
                viewers.TryRemove(viewerId, out _);

                if (viewers.IsEmpty)
                    _deviceToViewers.TryRemove(deviceId, out _);
            }
        }

        _viewers.TryRemove(viewerId, out _);
    }
}
