using System.Data.Common;
using Kairo.Storage.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Kairo.EntityFrameworkCore.SqlServer;

/// <summary>Enqueues Kairo jobs in the transaction of a DbContext.</summary>
public static class KairoDatabaseFacadeExtensions
{
    /// <summary>
    /// Until the returned object is disposed, jobs created by <see cref="IJobClient"/> in this async flow are
    /// written in the DbContext's current transaction: they are saved only if the transaction commits.
    /// </summary>
    /// <example>
    /// <code>
    /// await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync();
    /// db.Orders.Add(order);
    /// await db.SaveChangesAsync();
    /// using (db.Database.EnlistKairoTransaction())
    /// {
    ///     await jobs.EnqueueAsync&lt;SendOrderEmailJob, int&gt;(order.Id);
    /// }
    /// await transaction.CommitAsync();   // the order and the job are saved together
    /// </code>
    /// </example>
    /// <exception cref="InvalidOperationException">No transaction is open, or it is not a SQL Server transaction.</exception>
    public static IDisposable EnlistKairoTransaction(this DatabaseFacade database)
    {
        ArgumentNullException.ThrowIfNull(database);

        IDbContextTransaction? current = database.CurrentTransaction;
        if (current is null)
        {
            throw new InvalidOperationException("The DbContext has no open transaction. Call Database.BeginTransaction() before EnlistKairoTransaction().");
        }

        DbTransaction transaction = current.GetDbTransaction();
        SqlTransaction? sqlTransaction = transaction as SqlTransaction;
        if (sqlTransaction is null)
        {
            throw new InvalidOperationException(
                $"The DbContext's transaction is a {transaction.GetType().Name}, not a SQL Server transaction. Use the Kairo.EntityFrameworkCore package of its database.");
        }

        return KairoSqlServer.EnlistTransaction(sqlTransaction);
    }
}
