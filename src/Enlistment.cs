using Transactions = System.Transactions;

namespace System.Data.SqlServerCe;

public sealed partial class SqlCeConnection
{
    // Transaction manager callbacks can arrive on another thread, including
    // timeout rollbacks while a command is executing.
    internal readonly object TransactionGate = new();
    Enlistment? enlistment;
    internal SqlCeTransaction? EnlistedTransaction => enlistment == null ? null : transaction;

    public override void EnlistTransaction(Transactions.Transaction? transaction)
    {
        // CE also ignores explicit enlistment when Enlist is disabled.
        if (!settings.Enlist) return;
        if (transaction == null) throw new NullReferenceException("SysTrans");
        lock (TransactionGate)
        {
            if (file == null) throw CannotEnlist();
            if (enlistment != null)
            {
                if (enlistment.Scope == transaction) return;
                throw CannotEnlist();
            }
            if (this.transaction != null || !locals.IsEmpty)
                throw new InvalidOperationException("Cannot enlist while a local transaction is in progress.");
            if (Cursors.Any()) throw SqlCeCommand.PendingCursors();
            var level = transaction.IsolationLevel switch
            {
                Transactions.IsolationLevel.Serializable => IsolationLevel.Serializable,
                Transactions.IsolationLevel.RepeatableRead => IsolationLevel.RepeatableRead,
                _ => IsolationLevel.ReadCommitted
            };
            FlushDeferred();
            var local = this.transaction = new SqlCeTransaction(this, level);
            var participant = new Enlistment(this, transaction);
            try
            {
                if (!transaction.EnlistPromotableSinglePhase(participant)) throw CannotEnlist();
                enlistment = participant;
            }
            catch
            {
                local.Rollback();
                throw;
            }
        }
    }

    static InvalidOperationException CannotEnlist() =>
        new("The connection object can not be enlisted in transaction scope.");

    sealed class Enlistment(SqlCeConnection connection, Transactions.Transaction scope)
        : Transactions.IPromotableSinglePhaseNotification
    {
        internal readonly Transactions.Transaction Scope = scope;
        readonly object gate = connection.TransactionGate;
        SqlCeConnection owner = connection;
        bool detached;

        public void Initialize() { }

        public byte[] Promote() => throw new Transactions.TransactionPromotionException(
            "SQL Server Compact does not support distributed transactions.");

        // Closing the public connection must not roll back a still-active scope.
        // Transfer its private image and locks until the coordinator decides.
        internal void Detach()
        {
            var held = new SqlCeConnection
            {
                file = owner.file,
                database = owner.database,
                pending = owner.pending,
                target = owner.target,
                settings = owner.settings
            };
            held.transaction = new SqlCeTransaction(held, owner.transaction!.IsolationLevel);
            foreach (var pair in owner.reserved) held.reserved.Add(pair.Key, pair.Value);
            owner.file = null;
            owner.enlistment = null;
            owner = held;
            detached = true;
        }

        public void SinglePhaseCommit(Transactions.SinglePhaseEnlistment notification) => Finish(notification, true);
        public void Rollback(Transactions.SinglePhaseEnlistment notification) => Finish(notification, false);

        void Finish(Transactions.SinglePhaseEnlistment notification, bool commit)
        {
            Exception? failure = null;
            bool uncertain = false;
            try
            {
                lock (gate)
                {
                    // The coordinator owns completion. CE closes every enlisted
                    // cursor first, then honors CloseConnection after the outcome.
                    bool closeConnection = false;
                    var local = owner.transaction!;
                    try
                    {
                        closeConnection = owner.CloseCursors();
                        if (commit) local.Commit();
                        else local.Rollback();
                    }
                    catch (Exception error)
                    {
                        failure = error;
                        uncertain = owner.file?.Shared.Faulted == true;
                        local.Detach();
                        owner.ResetTransaction();
                    }
                    finally
                    {
                        owner.enlistment = null;
                        if (detached) owner.Dispose();
                        else if (closeConnection) owner.CloseSession();
                    }
                }
            }
            finally
            {
                // A user StateChange handler can throw during CloseConnection.
                // Always report the actual database outcome to the coordinator.
                if (uncertain) notification.InDoubt(failure);
                else if (failure != null) notification.Aborted(failure);
                else if (commit) notification.Committed();
                else notification.Aborted();
            }
        }
    }
}
