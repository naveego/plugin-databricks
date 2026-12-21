using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PluginDatabricks.DataContracts;

namespace PluginDatabricks.API.Factory
{
    public interface IApiClient
    {
        /// <summary>
        /// Gets the configured SQL warehouse
        /// </summary>
        Task<Warehouse> GetWarehouseAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Starts the configured SQL warehouse if it is stopped, and waits until it is running
        /// or WarehouseStartTimeoutSeconds passes
        /// </summary>
        Task<Warehouse> EnsureWarehouseRunningAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Runs a statement on the warehouse and waits for it to finish
        /// </summary>
        /// <exception cref="DatabricksStatementException">The statement failed or was canceled</exception>
        /// <exception cref="DatabricksException">Databricks rejected the request</exception>
        Task<StatementResult> ExecuteStatementAsync(string statement,
            IEnumerable<StatementParameter> parameters = null, StatementOptions options = null,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Checks the credentials and warehouse: makes sure the warehouse is running and runs SELECT 1
        /// </summary>
        Task TestConnectionAsync(CancellationToken cancellationToken = default);
    }
}
