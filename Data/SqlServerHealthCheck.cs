using Microsoft.Extensions.Diagnostics.HealthChecks;
using MDMServer.Data;

public class SqlServerHealthCheck : IHealthCheck
{
    private readonly IDbConnectionFactory _factory;

    public SqlServerHealthCheck(IDbConnectionFactory factory)
    {
        _factory = factory;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (_factory is SqlConnectionFactory sqlFactory)
            {
                bool ok = await sqlFactory.TestConnectionAsync();
                return ok ?
                    HealthCheckResult.Healthy("SQL Server conectado") :
                    HealthCheckResult.Unhealthy("No se pudo conectar a SQL Server");
            }
            return HealthCheckResult.Degraded("Factory no es SqlConnectionFactory");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("Error de conexión", ex);
        }
    }
}