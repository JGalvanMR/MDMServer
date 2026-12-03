using System.Net.WebSockets;
using MDMServer.Core;
using MDMServer.DTOs.Command;
using MDMServer.DTOs.Device;
using MDMServer.DTOs.Poll;
using MDMServer.Models;
using MDMServer.Services;

namespace MDMServer.Tests;

/// <summary>Hub de dispositivos falso: registra lo que se le envía y qué dispositivos están "en línea".</summary>
internal sealed class FakeHub : IWebSocketHub
{
    private readonly object _lock = new();
    private readonly List<(string DeviceId, string Json)> _sent = new();

    public HashSet<string> Online { get; } = new();

    public IReadOnlyList<(string DeviceId, string Json)> Sent
    {
        get { lock (_lock) return _sent.ToList(); }
    }

    public bool IsOnline(string deviceId) => Online.Contains(deviceId);
    public int OnlineCount => Online.Count;
    public IReadOnlyList<string> OnlineDeviceIds => Online.ToList();

    public Task<bool> SendTextAsync(string deviceId, string text)
    {
        lock (_lock) _sent.Add((deviceId, text));
        return Task.FromResult(true);
    }

    public WsDeviceStatus GetDeviceStatus(string deviceId) =>
        new(Online.Contains(deviceId), null, null, null, null, 0, null, null);

    public Task<bool> PushCommandAsync(string deviceId, WsCommandMessage message) => Task.FromResult(false);

    public Task HandleConnectionAsync(string deviceId, WebSocket ws, Func<string, Task> onText, CancellationToken ct)
        => throw new NotSupportedException();
}

/// <summary>Servicio de dispositivos falso: solo "dev1" existe.</summary>
internal sealed class FakeDeviceService : IDeviceService
{
    public const string KnownDevice = "dev1";

    public Task<bool> ExistsAsync(string deviceId) => Task.FromResult(deviceId == KnownDevice);

    public Task<(Device Device, bool IsNew)> AuthenticateOrThrowAsync(string token) => throw new NotSupportedException();
    public Task<RegisterDeviceResponse> RegisterAsync(RegisterDeviceRequest request, string clientIp) => throw new NotSupportedException();
    public Task UpdateHeartbeatAsync(string deviceId, HeartbeatRequest request, string? ip) => throw new NotSupportedException();
    public Task<List<DeviceListItemDto>> GetAllAsync() => throw new NotSupportedException();
    public Task<DeviceDetailDto> GetDetailAsync(string deviceId) => throw new NotSupportedException();
    public Task DeactivateAsync(string deviceId) => throw new NotSupportedException();
    public Task UpdateNotesAsync(string deviceId, string notes) => throw new NotSupportedException();
    public Task<SystemStatsDto> GetStatsAsync() => throw new NotSupportedException();
}

internal static class Wait
{
    /// <summary>Espera (sin dormir de más) a que se cumpla una condición asíncrona.</summary>
    public static async Task Until(Func<bool> condition, int timeoutMs = 3000, string? because = null)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException("Condición no cumplida a tiempo" + (because is null ? "" : $": {because}"));
            await Task.Delay(10);
        }
    }
}
