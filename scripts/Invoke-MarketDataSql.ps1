param(
    [Parameter(Mandatory=$true)][string]$SqlPath,
    [string]$ReportPrefix,
    [ValidateRange(1,1800)][int]$CommandTimeoutSeconds = 180,
    [switch]$TemporaryBenchmark,
    [switch]$BenchmarkInMarketData,
    [switch]$IncludeQueryPlans,
    [ValidateRange(1,200000)][int]$DailyRows = 200000,
    [ValidateRange(1,100000)][int]$IntradayRows = 100000
)
$ErrorActionPreference = 'Stop'
$taskConnectionString = $env:MARKETDATA_CONNECTION_STRING
if (-not $taskConnectionString) {
    $taskConnectionString = 'Server=.\SQLEXPRESS;Database=MarketData;Integrated Security=True;TrustServerCertificate=True;Connect Timeout=5'
}
$taskBuilder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder $taskConnectionString
if ($taskBuilder.InitialCatalog -ne 'MarketData') { throw 'This runner only targets MarketData.' }
$taskBuilder['Connect Timeout'] = [Math]::Max(30, [int]$taskBuilder['Connect Timeout'])
$taskConnectionString = $taskBuilder.ConnectionString
$taskSqlText = [IO.File]::ReadAllText((Resolve-Path -LiteralPath $SqlPath))
if (-not $TemporaryBenchmark -and ($PSBoundParameters.ContainsKey('DailyRows') -or $PSBoundParameters.ContainsKey('IntradayRows'))) {
    throw 'Fixture row overrides are only enabled for temporary benchmark fixtures.'
}
if ($BenchmarkInMarketData -and -not $TemporaryBenchmark) { throw 'BenchmarkInMarketData requires the bundled TemporaryBenchmark mode.' }
if ($TemporaryBenchmark) {
    if ((Resolve-Path -LiteralPath $SqlPath).Path -ne (Join-Path $PSScriptRoot 'Benchmark-MarketDataIndexes.sql')) {
        throw 'TemporaryBenchmark only supports the bundled temporary-table benchmark.'
    }
    if (-not $BenchmarkInMarketData) {
        $taskBuilder['Initial Catalog'] = 'tempdb'
        $taskConnectionString = $taskBuilder.ConnectionString
        $taskSqlText = $taskSqlText.Replace('USE [MarketData];', 'USE [tempdb];')
    }
    $taskFixtureDeclaration = 'DECLARE @DailyRows int = 200000, @IntradayRows int = 100000;'
    if (-not $taskSqlText.Contains($taskFixtureDeclaration)) { throw 'The bundled fixture declaration changed; review the row override before running.' }
    $taskSqlText = $taskSqlText.Replace($taskFixtureDeclaration, "DECLARE @DailyRows int = $DailyRows, @IntradayRows int = $IntradayRows;")
}
if ($IncludeQueryPlans) {
    if (-not $TemporaryBenchmark) { throw 'Query plan capture is only enabled for temporary benchmark fixtures.' }
    $taskSqlText = $taskSqlText.Replace('DECLARE @IncludeXmlPlans bit = 0;', 'DECLARE @IncludeXmlPlans bit = 1;')
}
# SqlClient may deliver InfoMessage from a worker thread while Fill is waiting.
# Keep that callback entirely in C#: a PowerShell scriptblock callback can wait
# on the occupied runspace and deadlock the data adapter.
if (-not ('DreamAlpha.MarketData.SqlBatchRunner' -as [type])) {
    Add-Type -ReferencedAssemblies @('System.dll', 'System.Data.dll', 'System.Xml.dll') -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;

namespace DreamAlpha.MarketData
{
    public sealed class SqlBatchResult
    {
        public DataSet[] DataSets { get; set; }
        public string[] Messages { get; set; }
    }

    public static class SqlBatchRunner
    {
        public static SqlBatchResult Execute(string connectionString, string[] batches, int timeoutSeconds)
        {
            var messages = new List<string>();
            var results = new List<DataSet>();
            var messageLock = new object();
            using (var connection = new SqlConnection(connectionString))
            {
                SqlInfoMessageEventHandler handler = delegate(object sender, SqlInfoMessageEventArgs args)
                {
                    lock (messageLock) { messages.Add(args.Message); }
                    if (args.Message.StartsWith("MARKETDATA_PROGRESS", StringComparison.Ordinal))
                        Console.WriteLine(args.Message);
                };
                connection.InfoMessage += handler;
                try
                {
                    connection.Open();
                    using (var command = connection.CreateCommand())
                    {
                        command.CommandTimeout = timeoutSeconds;
                        command.CommandText = "SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ServerName'))";
                        if (!String.Equals(Convert.ToString(command.ExecuteScalar()), @"RINAI\SQLEXPRESS", StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("Unexpected SQL Server instance.");

                        foreach (var batch in batches)
                        {
                            if (String.IsNullOrWhiteSpace(batch)) continue;
                            command.CommandText = batch;
                            var dataSet = new DataSet();
                            try
                            {
                                using (var adapter = new SqlDataAdapter(command)) { adapter.Fill(dataSet); }
                                results.Add(dataSet);
                            }
                            catch
                            {
                                dataSet.Dispose();
                                throw;
                            }
                        }
                    }
                }
                catch
                {
                    foreach (var dataSet in results) dataSet.Dispose();
                    throw;
                }
                finally { connection.InfoMessage -= handler; }
            }
            lock (messageLock)
            {
                return new SqlBatchResult { DataSets = results.ToArray(), Messages = messages.ToArray() };
            }
        }
    }
}
'@
}
$taskBatches = [regex]::Split($taskSqlText, '(?m)^GO\s*\r?$')
$taskExecution = [DreamAlpha.MarketData.SqlBatchRunner]::Execute($taskConnectionString, [string[]]$taskBatches, $CommandTimeoutSeconds)
$taskMessages = @($taskExecution.Messages)
$taskResults = New-Object 'System.Collections.Generic.List[object]'
try {
    foreach ($taskDataSet in $taskExecution.DataSets) {
        foreach ($taskTable in $taskDataSet.Tables) {
            $taskRows = @($taskTable.Rows | ForEach-Object {
                $taskRow = [ordered]@{}
                foreach ($taskColumn in $taskTable.Columns) {
                    $taskValue = $_[$taskColumn.ColumnName]
                    $taskRow[$taskColumn.ColumnName] = if ($taskValue -is [DBNull]) { $null } else { $taskValue }
                }
                [pscustomobject]$taskRow
            })
            $taskResults.Add([pscustomobject]@{Columns=@($taskTable.Columns | ForEach-Object ColumnName); Rows=$taskRows})
        }
    }
    $taskReport = [pscustomobject]@{VerifiedAtUtc=[DateTime]::UtcNow.ToString('o'); Script=(Resolve-Path -LiteralPath $SqlPath).Path; Results=$taskResults; Messages=$taskMessages}
    if ($ReportPrefix) {
        $taskParent = Split-Path ([IO.Path]::GetFullPath($ReportPrefix)) -Parent
        $null = New-Item -ItemType Directory -Path $taskParent -Force
        $taskReport | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath ($ReportPrefix+'.json') -Encoding UTF8
        $taskMessages | Set-Content -LiteralPath ($ReportPrefix+'.messages.txt') -Encoding UTF8
        Write-Output "Saved SQL verification report: $ReportPrefix.json"
    } else { $taskReport | ConvertTo-Json -Depth 10 }
} finally { foreach ($taskDataSet in $taskExecution.DataSets) { $taskDataSet.Dispose() } }
