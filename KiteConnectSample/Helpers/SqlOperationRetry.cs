using System;
using System.Threading;
using Microsoft.Data.SqlClient;

namespace KiteConnectSample.Helpers;

/// <summary>
/// Narrow operation-level retries. Every action invocation must create/dispose its
/// own context; write actions must be transactionally idempotent before using this.
/// This deliberately does not enable EF execution strategies around explicit transactions.
/// </summary>
public static class SqlOperationRetry
{
    public static bool IsRetryableNumber(int number) => number is -2 or 1205 or 1222;

    public static T Execute<T>(string operation, Func<T> action,
        Func<Exception, int?> classify = null, Action<TimeSpan> delay = null,
        Action reconnect = null, Action<string> log = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        classify ??= SqlNumber;
        delay ??= duration => Thread.Sleep(duration);
        reconnect ??= SqlConnection.ClearAllPools;
        log ??= Console.WriteLine;
        for (int attempt = 1; ; attempt++)
        {
            try { return action(); }
            catch (Exception exception)
            {
                int? number = classify(exception);
                if (!number.HasValue || !IsRetryableNumber(number.Value) || attempt >= 3) throw;
                var backoff = TimeSpan.FromMilliseconds(500 * attempt);
                // Do not log exception messages, command text, connection strings or tokens.
                log($"SQL retry: {operation}; number {number.Value}; next attempt {attempt + 1}/3; backoff {backoff.TotalMilliseconds:0}ms.");
                reconnect();
                delay(backoff);
            }
        }
    }

    public static void Execute(string operation, Action action,
        Func<Exception, int?> classify = null, Action<TimeSpan> delay = null,
        Action reconnect = null, Action<string> log = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        Execute(operation, () => { action(); return true; }, classify, delay, reconnect, log);
    }

    private static int? SqlNumber(Exception exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
            if (current is SqlException sql) return sql.Number;
        return null;
    }
}
