using System;
using System.Net;

namespace PluginDatabricks.API.Factory
{
    /// <summary>
    /// Databricks rejected a request (non-success HTTP status)
    /// </summary>
    public class DatabricksException : Exception
    {
        /// <summary>
        /// HTTP status, or null for a statement that failed with HTTP 200
        /// </summary>
        public HttpStatusCode? StatusCode { get; }

        /// <summary>
        /// Databricks error_code, e.g. INVALID_PARAMETER_VALUE or BAD_REQUEST
        /// </summary>
        public string ErrorCode { get; }

        public DatabricksException(string message, HttpStatusCode? statusCode = null, string errorCode = null,
            Exception innerException = null) : base(message, innerException)
        {
            StatusCode = statusCode;
            ErrorCode = errorCode;
        }
    }

    /// <summary>
    /// A statement ran and ended in the FAILED or CANCELED state
    /// </summary>
    public class DatabricksStatementException : DatabricksException
    {
        public string StatementId { get; }
        public string State { get; }
        public string SqlState { get; }

        public DatabricksStatementException(string message, string statementId, string state, string errorCode,
            string sqlState) : base(message, null, errorCode)
        {
            StatementId = statementId;
            State = state;
            SqlState = sqlState;
        }
    }

    /// <summary>
    /// The credentials could not be exchanged for an access token
    /// </summary>
    public class DatabricksAuthenticationException : DatabricksException
    {
        public DatabricksAuthenticationException(string message, HttpStatusCode? statusCode = null,
            string errorCode = null) : base(message, statusCode, errorCode)
        {
        }
    }
}
