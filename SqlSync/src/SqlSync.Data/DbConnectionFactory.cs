using Microsoft.Data.SqlClient;
using System.Data;

namespace SqlSync.Data;

public class DbConnectionFactory
{
    private readonly string _centralConnectionString;

    public DbConnectionFactory(string centralConnectionString)
    {
        _centralConnectionString = centralConnectionString;
    }

    public IDbConnection CreateCentralConnection()
        => new SqlConnection(_centralConnectionString);

    public IDbConnection CreateConnection(string connectionString)
        => new SqlConnection(connectionString);
}
