using Microsoft.Data.SqlClient;

namespace Kairo.Storage.SqlServer;

/// <summary>
/// Transactional enqueue and the DBA migration script for the SQL Server storage.
/// </summary>
/// <example>
/// <code>
/// await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync();
/// // ... insert the order with this transaction ...
/// using (KairoSqlServer.EnlistTransaction(transaction))
/// {
///     await jobs.EnqueueAsync&lt;SendOrderEmailJob, OrderId&gt;(orderId);
/// }
/// await transaction.CommitAsync();   // the job exists only from here on
/// </code>
/// </example>
public static class KairoSqlServer
{
    // AsyncLocal flows with the async calls of the current operation, and not to other requests.
    private static readonly AsyncLocal<SqlTransaction?> s_currentTransaction = new AsyncLocal<SqlTransaction?>();

    internal static SqlTransaction? CurrentTransaction => s_currentTransaction.Value;

    /// <summary>
    /// Until the returned object is disposed, jobs created by <see cref="IJobClient"/> in this async flow
    /// are written with <paramref name="transaction"/>, so they exist only if it commits.
    /// </summary>
    /// <remarks>
    /// A continuation created this way locks its parent job's row until the transaction ends, so the parent
    /// cannot finish before then.
    /// </remarks>
    public static IDisposable EnlistTransaction(SqlTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);

        SqlTransaction? previous = s_currentTransaction.Value;
        s_currentTransaction.Value = transaction;
        return new Enlistment(previous);
    }

    /// <summary>
    /// Returns the T-SQL that creates or upgrades Kairo's tables, for a DBA to run when
    /// <see cref="SqlServerStorageOptions.AutoMigrate"/> is off. It is one batch in one transaction, and
    /// records the versions it applies so the storage accepts the schema.
    /// </summary>
    /// <param name="schema">The schema that holds Kairo's tables.</param>
    /// <param name="fromVersion">The version already applied; 0 creates everything.</param>
    /// <param name="inTransaction">
    /// Wraps the script in its own transaction. Pass false when the caller already runs it in a transaction,
    /// as an EF Core migration does.
    /// </param>
    public static string GenerateMigrationScript(string schema = SqlServerStorageOptions.DefaultSchema, int fromVersion = 0, bool inTransaction = true)
    {
        SqlServerStorageOptions.ValidateSchema(schema);
        ArgumentOutOfRangeException.ThrowIfNegative(fromVersion);

        return SqlServerMigrator.GenerateScript(schema, fromVersion, inTransaction);
    }

    /// <summary>The newest schema version this package creates; pass it as <c>fromVersion</c> when the next version comes out.</summary>
    public static int LatestSchemaVersion => SqlServerMigrator.LatestVersion;

    private sealed class Enlistment : IDisposable
    {
        private readonly SqlTransaction? _previous;

        public Enlistment(SqlTransaction? previous)
        {
            _previous = previous;
        }

        public void Dispose()
        {
            s_currentTransaction.Value = _previous;
        }
    }
}
