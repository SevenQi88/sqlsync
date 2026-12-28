namespace SqlSync.Core.DTOs;

public class LinkedServerInfo
{
    public string Name { get; set; } = "";
    public string ProductName { get; set; } = "";
    public string ProviderName { get; set; } = "";
    public string DataSource { get; set; } = "";
    public string? Catalog { get; set; }
    public string? ProviderString { get; set; }
    public string? Location { get; set; }

    // Server options (sp_serveroption)
    public bool RpcEnabled { get; set; }                 // 'rpc'           (is_remote_login_enabled)
    public bool RpcOutEnabled { get; set; }              // 'rpc out'
    public bool DataAccessEnabled { get; set; }          // 'data access'
    public bool CollationCompatible { get; set; }        // 'collation compatible'
    public bool UseRemoteCollation { get; set; }         // 'use remote collation'
    public bool LazySchemaValidation { get; set; }       // 'lazy schema validation'
    public bool RemoteProcTransactionPromotion { get; set; } // 'remote proc transaction promotion'
    public int ConnectTimeout { get; set; }              // 'connect timeout'
    public int QueryTimeout { get; set; }                // 'query timeout'
}
