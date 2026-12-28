using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using SqlSync.Core.DTOs;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;

namespace SqlSync.SyncEngine.Modules;

public class LinkedServerSyncModule : ISyncModule
{
    private readonly ILogger<LinkedServerSyncModule> _logger;
    public string ModuleName => "LinkedServers";

    public LinkedServerSyncModule(ILogger<LinkedServerSyncModule> logger) => _logger = logger;

    private const string ServersSql = @"
        SELECT s.name                AS Name,
               s.product             AS ProductName,
               s.provider            AS ProviderName,
               s.data_source         AS DataSource,
               s.catalog             AS Catalog,
               s.provider_string     AS ProviderString,
               s.location            AS Location,
               s.is_remote_login_enabled  AS RpcEnabled,
               s.is_rpc_out_enabled       AS RpcOutEnabled,
               s.is_data_access_enabled   AS DataAccessEnabled,
               s.is_collation_compatible  AS CollationCompatible,
               s.uses_remote_collation    AS UseRemoteCollation,
               s.lazy_schema_validation   AS LazySchemaValidation,
               s.is_remote_proc_transaction_promotion_enabled AS RemoteProcTransactionPromotion,
               s.connect_timeout          AS ConnectTimeout,
               s.query_timeout            AS QueryTimeout
        FROM sys.servers s
        WHERE s.is_linked = 1
          AND s.name <> @@SERVERNAME";

    public async Task<SyncModuleResult> ExecuteAsync(SqlInstance primary, SqlInstance secondary, SyncConfiguration config)
    {
        var result = new SyncModuleResult { ModuleName = ModuleName };
        try
        {
            using var primConn = new SqlConnection(primary.ConnectionString);
            using var secConn = new SqlConnection(secondary.ConnectionString);

            var primaryServers = (await primConn.QueryAsync<LinkedServerInfo>(ServersSql)).ToList();
            var secondaryServers = (await secConn.QueryAsync<LinkedServerInfo>(ServersSql))
                .ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);

            foreach (var ls in primaryServers)
            {
                try
                {
                    if (!secondaryServers.TryGetValue(ls.Name, out var sec))
                    {
                        await CreateLinkedServerAsync(secConn, ls);

                        // Self-mapping (current security context). Password-based login mappings cannot be
                        // read from the source and must be configured manually on the secondary.
                        await AddSelfMappingAsync(secConn, ls.Name);

                        // A new linked server starts with default options — apply the primary's.
                        var created = await QueryOneAsync(secConn, ls.Name);
                        if (created != null) await ApplyOptionDifferencesAsync(secConn, ls, created);

                        result.ObjectsCreated++;
                        result.Log("Created", ls.Name, $"Created linked server: {ls.Name}");
                        continue;
                    }

                    var changes = new List<string>();

                    var definitionDiffs = DescribeDefinitionDifferences(ls, sec);
                    if (definitionDiffs.Count > 0)
                    {
                        // The connection definition itself differs — it can only be changed by drop and recreate.
                        // This removes the secondary's login mappings, so the self-mapping is re-added.
                        await secConn.ExecuteAsync("EXEC sp_dropserver @server = @Name, @droplogins = N'droplogins'",
                            new { ls.Name });
                        await CreateLinkedServerAsync(secConn, ls);
                        await AddSelfMappingAsync(secConn, ls.Name);
                        changes.Add($"recreated ({string.Join(", ", definitionDiffs)}); login mappings reset to self-mapping");

                        sec = await QueryOneAsync(secConn, ls.Name) ?? sec;
                    }

                    // Options are changed in place — no drop, so login mappings are kept.
                    var optionChanges = await ApplyOptionDifferencesAsync(secConn, ls, sec);
                    if (optionChanges.Count > 0) changes.Add($"options: {string.Join(", ", optionChanges)}");

                    if (changes.Count == 0)
                    {
                        // Identical — leave the secondary's linked server (and its login mappings) untouched.
                        result.ObjectsUnchanged++;
                    }
                    else
                    {
                        result.ObjectsUpdated++;
                        result.Log("Updated", ls.Name, $"Updated linked server: {ls.Name} ({string.Join("; ", changes)})");
                    }
                }
                catch (Exception ex)
                {
                    result.ObjectsFailed++;
                    result.Log("Failed", ls.Name, $"Failed linked server [{ls.Name}]: {ex.Message}");
                    _logger.LogError(ex, "Failed to sync linked server {Server}", ls.Name);
                }
            }
            result.Success = true;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.ErrorMessage = ex.Message;
            _logger.LogError(ex, "LinkedServerSyncModule failed");
        }
        return result;
    }

    // Product name is not compared: the sync always creates with @srvproduct = '' so that
    // provider/datasrc/catalog are honoured, so the product name legitimately differs.
    private static List<string> DescribeDefinitionDifferences(LinkedServerInfo p, LinkedServerInfo s)
    {
        var diffs = new List<string>();
        if (!SameText(p.ProviderName, s.ProviderName)) diffs.Add("provider");
        if (!SameText(p.DataSource, s.DataSource)) diffs.Add("data source");
        if (!SameText(p.Catalog, s.Catalog)) diffs.Add("catalog");
        if (!SameText(p.ProviderString, s.ProviderString)) diffs.Add("provider string");
        if (!SameText(p.Location, s.Location)) diffs.Add("location");
        return diffs;
    }

    private static bool SameText(string? a, string? b) =>
        string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);

    // Sets each server option that differs from the primary; returns the names of the options changed.
    private static async Task<List<string>> ApplyOptionDifferencesAsync(SqlConnection conn, LinkedServerInfo p, LinkedServerInfo s)
    {
        var options = new List<(string Option, string Value, bool Differs)>
        {
            ("rpc",                               Bool(p.RpcEnabled),                     p.RpcEnabled != s.RpcEnabled),
            ("rpc out",                           Bool(p.RpcOutEnabled),                  p.RpcOutEnabled != s.RpcOutEnabled),
            ("data access",                       Bool(p.DataAccessEnabled),              p.DataAccessEnabled != s.DataAccessEnabled),
            ("collation compatible",              Bool(p.CollationCompatible),            p.CollationCompatible != s.CollationCompatible),
            ("use remote collation",              Bool(p.UseRemoteCollation),             p.UseRemoteCollation != s.UseRemoteCollation),
            ("lazy schema validation",            Bool(p.LazySchemaValidation),           p.LazySchemaValidation != s.LazySchemaValidation),
            ("remote proc transaction promotion", Bool(p.RemoteProcTransactionPromotion), p.RemoteProcTransactionPromotion != s.RemoteProcTransactionPromotion),
            ("connect timeout",                   p.ConnectTimeout.ToString(),            p.ConnectTimeout != s.ConnectTimeout),
            ("query timeout",                     p.QueryTimeout.ToString(),              p.QueryTimeout != s.QueryTimeout),
        };

        var changed = new List<string>();
        foreach (var (option, value, differs) in options)
        {
            if (!differs) continue;
            await conn.ExecuteAsync("EXEC sp_serveroption @server = @Server, @optname = @Option, @optvalue = @Value",
                new { Server = p.Name, Option = option, Value = value });
            changed.Add($"{option}={value}");
        }
        return changed;
    }

    private static string Bool(bool b) => b ? "true" : "false";

    private static async Task CreateLinkedServerAsync(SqlConnection conn, LinkedServerInfo ls)
    {
        // Always pass @srvproduct = '' so that @provider, @datasrc, and @catalog are respected.
        // When @srvproduct = 'SQL Server', sp_addlinkedserver ignores those parameters and uses
        // @server as the data source instead.
        await conn.ExecuteAsync(@"
            EXEC sp_addlinkedserver
                @server     = @Name,
                @srvproduct = N'',
                @provider   = @ProviderName,
                @datasrc    = @DataSource,
                @location   = @Location,
                @provstr    = @ProviderString,
                @catalog    = @Catalog",
            new { ls.Name, ls.ProviderName, ls.DataSource, ls.Location, ls.ProviderString, ls.Catalog });
    }

    private static Task AddSelfMappingAsync(SqlConnection conn, string name) =>
        conn.ExecuteAsync(@"
            EXEC sp_addlinkedsrvlogin
                @rmtsrvname  = @Name,
                @useself     = N'True',
                @locallogin  = NULL,
                @rmtuser     = NULL,
                @rmtpassword = NULL", new { Name = name });

    private static async Task<LinkedServerInfo?> QueryOneAsync(SqlConnection conn, string name) =>
        (await conn.QueryAsync<LinkedServerInfo>(ServersSql)).FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
}
