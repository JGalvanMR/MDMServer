using MDMServer.Services;

namespace MDMServer.Tests;

/// <summary>Reloj controlable para probar la caducidad sin dormir.</summary>
internal sealed class FakeClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

public class ViewerTicketServiceTests
{
    private readonly FakeClock _clock = new();
    private readonly ViewerTicketService _svc;

    public ViewerTicketServiceTests() => _svc = new ViewerTicketService(_clock);

    [Fact]
    public void Ticket_es_de_un_solo_uso()
    {
        var (ticket, _) = _svc.Issue();
        Assert.True(_svc.TryConsume(ticket));
        Assert.False(_svc.TryConsume(ticket));
    }

    [Fact]
    public void Ticket_caduca_a_los_30_segundos()
    {
        var (valido, _) = _svc.Issue();
        _clock.Advance(TimeSpan.FromSeconds(29));
        Assert.True(_svc.TryConsume(valido));

        var (caducado, _) = _svc.Issue();
        _clock.Advance(TimeSpan.FromSeconds(31));
        Assert.False(_svc.TryConsume(caducado));
    }

    [Fact]
    public void Issue_informa_la_vigencia()
        => Assert.Equal(30, _svc.Issue().ExpiresInSeconds);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("no-existe")]
    public void Tickets_inexistentes_o_vacios_se_rechazan(string? ticket)
        => Assert.False(_svc.TryConsume(ticket));

    [Fact]
    public void Ticket_demasiado_largo_se_rechaza()
        => Assert.False(_svc.TryConsume(new string('a', 129)));

    [Fact]
    public void Los_tickets_son_unicos_e_impredecibles()
    {
        var set = new HashSet<string>(Enumerable.Range(0, 200).Select(_ => _svc.Issue().Ticket));
        Assert.Equal(200, set.Count);
        Assert.All(set, t => Assert.True(t.Length >= 40));
    }

    [Fact]
    public void Tope_de_tickets_pendientes()
    {
        for (var i = 0; i < ViewerTicketService.MaxOutstanding; i++) _svc.Issue();
        Assert.Throws<InvalidOperationException>(() => _svc.Issue());
    }

    [Fact]
    public void Los_caducados_liberan_espacio_del_tope()
    {
        for (var i = 0; i < ViewerTicketService.MaxOutstanding; i++) _svc.Issue();
        _clock.Advance(TimeSpan.FromSeconds(31));
        _svc.Issue(); // purga los caducados y no lanza
    }

    [Fact]
    public void Consumo_concurrente_del_mismo_ticket_solo_gana_uno()
    {
        var (ticket, _) = _svc.Issue();
        var wins = 0;
        Parallel.For(0, 64, _ => { if (_svc.TryConsume(ticket)) Interlocked.Increment(ref wins); });
        Assert.Equal(1, wins);
    }
}
