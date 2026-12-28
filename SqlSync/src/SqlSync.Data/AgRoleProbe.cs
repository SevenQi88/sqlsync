using Dapper;
using Microsoft.Data.SqlClient;

namespace SqlSync.Data;

// The live state of one instance. Error is set when it could not be read, which is different
// from a standalone instance (Error and Role both null).
public record AgRoleProbe(string? ServerName, string? Role, string? Error)
{
    public static async Task<AgRoleProbe> QueryAsync(string connectionString, string configuredRole)
    {
        try
        {
            using var conn = new SqlConnection(connectionString);
            var serverName = await conn.ExecuteScalarAsync<string>("SELECT CONVERT(NVARCHAR(256), SERVERPROPERTY('ServerName'))");
            var roles = (await conn.QueryAsync<string>(@"
                SELECT DISTINCT ISNULL(rs.role_desc, N'UNKNOWN')
                FROM sys.dm_hadr_availability_replica_states rs
                WHERE rs.is_local = 1")).ToList();

            return new AgRoleProbe(serverName, PickRole(roles, configuredRole), null);
        }
        catch (Exception ex)
        {
            return new AgRoleProbe(null, null, ex.Message);
        }
    }

    // An instance in several AGs can hold different roles at once. It matches its configured role
    // when it holds that role in at least one of them.
    public static string? PickRole(IReadOnlyCollection<string> roles, string configuredRole) =>
        roles.FirstOrDefault(r => string.Equals(r, configuredRole, StringComparison.OrdinalIgnoreCase))
        ?? roles.OrderBy(r => r, StringComparer.Ordinal).FirstOrDefault();
}
