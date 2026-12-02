using Npgsql;

namespace Kairo.Storage.PostgreSql;

/// <summary>
/// Transactional enqueue: jobs created inside <see cref="EnlistTransaction"/> are written in the
/// app's own transaction, so they are saved only if the business data is saved too.
/// </summary>
/// <example>
/// <code>
/// await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync();
/// // ... insert the order with this transaction ...
/// using (KairoPostgreSql.EnlistTransaction(transaction))
/// {
///     await jobs.EnqueueAsync&lt;SendOrderEmailJob, OrderId&gt;(orderId);
/// }
/// await transaction.CommitAsync();   // the job exists only from here on
/// </code>
/// </example>
public static class KairoPostgreSql
{
    // AsyncLocal flows with the async calls of the current operation, and not to other requests.
    private static readonly AsyncLocal<NpgsqlTransaction?> s_currentTransaction = new AsyncLocal<NpgsqlTransaction?>();

    internal static NpgsqlTransaction? CurrentTransaction => s_currentTransaction.Value;

    /// <summary>
    /// Until the returned object is disposed, jobs created by <see cref="IJobClient"/> in this async flow
    /// are written with <paramref name="transaction"/>. Workers are notified when it commits.
    /// </summary>
    public static IDisposable EnlistTransaction(NpgsqlTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);

        NpgsqlTransaction? previous = s_currentTransaction.Value;
        s_currentTransaction.Value = transaction;
        return new Enlistment(previous);
    }

    /// <summary>
    /// Returns the SQL that creates or upgrades Kairo's tables, for a DBA to run when
    /// <see cref="PostgreSqlStorageOptions.AutoMigrate"/> is off. The script runs in one transaction,
    /// and records the versions it applies so the storage accepts the schema.
    /// </summary>
    /// <param name="schema">The schema that holds Kairo's tables.</param>
    /// <param name="fromVersion">The version already applied; 0 creates everything.</param>
    /// <param name="inTransaction">
    /// Wraps the script in begin/commit. Pass false when the caller already runs it in a transaction,
    /// as an EF Core migration does; a commit inside would end the caller's transaction early.
    /// </param>
    public static string GenerateMigrationScript(string schema = PostgreSqlStorageOptions.DefaultSchema, int fromVersion = 0, bool inTransaction = true)
    {
        PostgreSqlStorageOptions.ValidateSchema(schema);
        ArgumentOutOfRangeException.ThrowIfNegative(fromVersion);

        return PostgreSqlMigrator.GenerateScript(schema, fromVersion, inTransaction);
    }

    /// <summary>The newest schema version this package creates; pass it as <c>fromVersion</c> when the next version comes out.</summary>
    public static int LatestSchemaVersion => PostgreSqlMigrator.LatestVersion;

    private sealed class Enlistment : IDisposable
    {
        private readonly NpgsqlTransaction? _previous;

        public Enlistment(NpgsqlTransaction? previous)
        {
            _previous = previous;
        }

        public void Dispose()
        {
            s_currentTransaction.Value = _previous;
        }
    }
}
