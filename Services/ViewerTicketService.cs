using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace MDMServer.Services;

/// <summary>
/// Tickets de un solo uso para autenticar el WebSocket del viewer en el handshake.
/// Un navegador no puede enviar cabeceras en un WebSocket, así que en lugar de mandar la clave de
/// administrador (larga vida) por el socket, el panel la usa por HTTPS para pedir un ticket aleatorio
/// que caduca en segundos y solo sirve una vez.
/// </summary>
public interface IViewerTicketService
{
    /// <summary>Emite un ticket nuevo. Devuelve el ticket y su vigencia en segundos.</summary>
    (string Ticket, int ExpiresInSeconds) Issue();

    /// <summary>Consume el ticket: true solo si existe, no ha caducado y no se había usado.</summary>
    bool TryConsume(string? ticket);
}

public sealed class ViewerTicketService : IViewerTicketService
{
    public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);
    public const int MaxOutstanding = 1000;

    private readonly ConcurrentDictionary<string, DateTimeOffset> _tickets = new();
    private readonly TimeProvider _clock;

    public ViewerTicketService(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
    }

    public (string Ticket, int ExpiresInSeconds) Issue()
    {
        var now = _clock.GetUtcNow();
        Purge(now);

        // Tope de tickets vivos: evita que un cliente con la clave admin llene la memoria.
        if (_tickets.Count >= MaxOutstanding)
            throw new InvalidOperationException("Demasiados tickets de viewer pendientes.");

        var ticket = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        _tickets[ticket] = now + Ttl;
        return (ticket, (int)Ttl.TotalSeconds);
    }

    public bool TryConsume(string? ticket)
    {
        if (string.IsNullOrEmpty(ticket) || ticket.Length > 128) return false;

        // TryRemove es atómico: dos conexiones con el mismo ticket → solo una lo obtiene.
        if (!_tickets.TryRemove(ticket, out var expiresAt)) return false;
        return expiresAt > _clock.GetUtcNow();
    }

    private void Purge(DateTimeOffset now)
    {
        foreach (var kv in _tickets)
            if (kv.Value <= now)
                _tickets.TryRemove(kv.Key, out _);
    }
}
