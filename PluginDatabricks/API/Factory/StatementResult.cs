using System;
using System.Collections.Generic;
using System.Threading;
using PluginDatabricks.DataContracts;

namespace PluginDatabricks.API.Factory
{
    /// <summary>
    /// A successful statement. Rows are fetched lazily, chunk by chunk, while ReadRowsAsync is enumerated.
    /// </summary>
    public class StatementResult
    {
        private readonly Func<CancellationToken, IAsyncEnumerable<object[]>> _readRows;
        private bool _read;

        public string StatementId { get; }
        public ResultManifest Manifest { get; }

        public IReadOnlyList<ColumnInfo> Columns =>
            Manifest?.Schema?.Columns ?? (IReadOnlyList<ColumnInfo>) Array.Empty<ColumnInfo>();

        /// <summary>
        /// True when a row limit cut the result short
        /// </summary>
        public bool Truncated => Manifest?.Truncated ?? false;

        public long TotalRowCount => Manifest?.TotalRowCount ?? 0;

        public StatementResult(string statementId, ResultManifest manifest,
            Func<CancellationToken, IAsyncEnumerable<object[]>> readRows)
        {
            StatementId = statementId;
            Manifest = manifest;
            _readRows = readRows;
        }

        /// <summary>
        /// Rows in column order, with values converted by TypeConversion. Can be enumerated once.
        /// </summary>
        public IAsyncEnumerable<object[]> ReadRowsAsync(CancellationToken cancellationToken = default)
        {
            if (_read)
            {
                throw new InvalidOperationException("The rows of a statement result can only be read once.");
            }

            _read = true;
            return _readRows(cancellationToken);
        }
    }
}
