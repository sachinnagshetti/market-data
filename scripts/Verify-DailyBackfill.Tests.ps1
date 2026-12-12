# Offline Windows PowerShell regression: all inputs/locks/reports are isolated fixtures.
# The actual verifier is executed only with -SkipSql and a fake LOCALAPPDATA.
$ErrorActionPreference='Stop'
$taskVerifier=Join-Path $PSScriptRoot 'Verify-DailyBackfill.ps1'
$taskRoot=Join-Path ([IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../.work'))) ('verifier-array-tests-'+[Guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory -Path $taskRoot
function Write-FixtureJson([string]$Path,$Value){[IO.File]::WriteAllText($Path,(ConvertTo-Json -InputObject $Value -Depth 12),[Text.UTF8Encoding]::new($false))}
function Fixture-Hash([string]$Path){(Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()}
function New-Fixture([string]$Name){
    $taskDirectory=Join-Path $taskRoot $Name; $taskBatch=Join-Path $taskDirectory 'batch'; $null=New-Item -ItemType Directory -Path $taskBatch -Force
    $taskUniversePath=Join-Path $taskDirectory 'offline-companies.json'
    $taskStocks=@(1..3 | ForEach-Object{[pscustomobject][ordered]@{instrument_id=$_;instrument_token=(1000+$_);exchange_token=$_;symbol=('OFFLINE'+$_);name='Offline array regression only';exchange='NSE';isin=$null;lot_size=1;tick_size=0.05;backfill_eligible=$false;backfill_review_reason='offline fixture only'}})
    Write-FixtureJson $taskUniversePath $taskStocks
    Write-FixtureJson ($taskUniversePath+'.review.json') ([ordered]@{fixture_only=$true;note='OFFLINE TEST ONLY; not a real universe or completed collection'})
    Write-FixtureJson ($taskUniversePath+'.manifest.json') ([ordered]@{producer='DreamAlpha.MarketData.CompanyUniverseExporter/v1';fixture_only=$true;output_sha256=(Fixture-Hash $taskUniversePath);review_sha256=(Fixture-Hash ($taskUniversePath+'.review.json'))})
    $taskManifest=[ordered]@{Producer='DreamAlpha.MarketData.DailyBackfill/v1';FixtureOnly=$true;UniversePath=$taskUniversePath;UniverseSha256=(Fixture-Hash $taskUniversePath);UniverseReceiptSha256=(Fixture-Hash ($taskUniversePath+'.manifest.json'));From='2025-12-05';To='2026-12-05';Interval='day';Members=@($taskStocks|ForEach-Object{[ordered]@{Instrument=$_;InitiallyEligible=$false;IdentityReview='offline fixture only';SourceEligible=$false;SourceReviewReason='offline fixture only'}})}
    $taskManifestPath=Join-Path $taskBatch 'manifest.json'; Write-FixtureJson $taskManifestPath $taskManifest
    $taskState=[ordered]@{ManifestSha256=(Fixture-Hash $taskManifestPath);FixtureOnly=$true;Status='completed_with_review';Items=@(1..3|ForEach-Object{[ordered]@{InstrumentId=$_;Status='identity_review';Attempts=0;Candles=0;Error='offline fixture only'}})}
    Write-FixtureJson (Join-Path $taskBatch 'status.json') $taskState
    $taskLauncher=Join-Path $taskDirectory 'run.ps1'
    [IO.File]::WriteAllText($taskLauncher,@'
param([string]$Verifier)
$ErrorActionPreference='Stop'
$env:LOCALAPPDATA=Join-Path $PSScriptRoot 'fake-localappdata'
& $Verifier -BatchDirectory (Join-Path $PSScriptRoot 'batch') -OutputPath (Join-Path $PSScriptRoot 'offline-report.json') -SkipSql
'@,[Text.UTF8Encoding]::new($false))
    [pscustomobject]@{Name=$Name;Directory=$taskDirectory;Batch=$taskBatch;Universe=$taskUniversePath;Manifest=$taskManifest;State=$taskState;Launcher=$taskLauncher}
}
function Run-Fixture($Fixture,[int]$ExpectedExit,[string]$ExpectedError){
    $taskOut=Join-Path $Fixture.Directory 'stdout.log';$taskErr=Join-Path $Fixture.Directory 'stderr.log'
    $taskChild=Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') -ArgumentList @('-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',('"'+$Fixture.Launcher+'"'),'-Verifier',('"'+$taskVerifier+'"')) -WindowStyle Hidden -RedirectStandardOutput $taskOut -RedirectStandardError $taskErr -PassThru
    $null=$taskChild.Handle; $taskChild.WaitForExit();$taskExit=$taskChild.ExitCode
    if($taskExit -ne $ExpectedExit){throw "Fixture $($Fixture.Name) returned $taskExit rather than $ExpectedExit. See $taskErr"}
    if($ExpectedError -and [IO.File]::ReadAllText($taskErr) -notlike ('*'+$ExpectedError+'*')){throw "Fixture $($Fixture.Name) did not retain the expected strict rejection."}
    if($ExpectedExit -eq 0){$taskReport=Get-Content -LiteralPath (Join-Path $Fixture.Directory 'offline-report.json') -Raw|ConvertFrom-Json;if($taskReport.Membership -ne 3 -or $taskReport.Status -ne 'artifacts_only' -or $taskReport.SqlVerificationPerformed){throw 'Three-entry fixture did not verify exactly three memberships without SQL.'}}
    [pscustomobject]@{Case=$Fixture.Name;ExitCode=$taskExit;ExpectedError=$ExpectedError;Status='passed'}
}
function Test-ConnectionOptions([string]$ScriptName,[int]$Configured,[int]$Expected){
    $taskAst=[Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot $ScriptName),[ref]$null,[ref]$null)
    # Execute only the actual option assignment and connection-string handoff AST,
    # never a script body, Open(), SQL command, acquisition lease or real connection.
    $taskTimeout=@($taskAst.FindAll({param($n) $n -is [Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text -eq '$taskBuilder[''Connect Timeout'']'},$true))
    if($taskTimeout.Count -ne 1){throw 'Expected SQL timeout indexer assignment is missing; a property setter is not safe in Windows PowerShell.'}
    $taskConnectionString='Server=localhost;Database=MarketData;Connect Timeout='+$Configured
    $taskBuilder=New-Object System.Data.SqlClient.SqlConnectionStringBuilder $taskConnectionString
    Invoke-Expression $taskTimeout[0].Extent.Text
    if($ScriptName -eq 'Verify-DailyBackfill.ps1'){
        $taskHandoff=@($taskAst.FindAll({param($n) $n -is [Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text -eq '$taskConnection' -and $n.Right.Extent.Text -like '*New-Object*SqlConnection*$taskBuilder.ConnectionString*'},$true))
        if($taskHandoff.Count -ne 1){throw 'Verifier must construct its closed connection from the updated builder string.'}
        Invoke-Expression $taskHandoff[0].Extent.Text
    }else{
        $taskHandoff=@($taskAst.FindAll({param($n) $n -is [Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text -eq '$taskConnectionString' -and $n.Right.Extent.Text -eq '$taskBuilder.ConnectionString'},$true))
        if(-not $taskHandoff.Count){throw 'SQL runner does not hand its updated builder string to the managed runner.'}
        Invoke-Expression $taskHandoff[0].Extent.Text
        $taskConnection=New-Object System.Data.SqlClient.SqlConnection $taskConnectionString
    }
    try{
        if([int]$taskBuilder['Connect Timeout'] -ne $Expected -or $taskConnection.ConnectionTimeout -ne $Expected -or $taskConnection.Database -ne 'MarketData' -or $taskConnection.State -ne 'Closed'){throw 'Timeout settings did not reach a closed, MarketData-only connection.'}
    }finally{$taskConnection.Dispose()}
    [pscustomobject]@{Case=($ScriptName+' timeout '+$Configured+' => '+$Expected);Status='passed';SqlPerformed=$false}
}
function Test-JsonEncodings{
    $taskAst=[Management.Automation.Language.Parser]::ParseFile($taskVerifier,[ref]$null,[ref]$null)
    foreach($taskFunction in $taskAst.FindAll({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -in @('Read-Json','Read-SharedBytes','Get-Hash')},$false)){Invoke-Expression $taskFunction.Extent.Text}
    $taskUnicode='Rupee '+[char]0x20b9
    $taskJson=ConvertTo-Json -InputObject @([ordered]@{id=1;note=$taskUnicode;nested=@{kept='yes'}},[ordered]@{id=2},[ordered]@{id=3}) -Depth 5
    foreach($taskCase in @(@('utf8-no-bom',[Text.UTF8Encoding]::new($false)),@('utf8-bom',[Text.UTF8Encoding]::new($true)),@('utf16-le-bom',[Text.Encoding]::Unicode),@('utf16-be-bom',[Text.Encoding]::BigEndianUnicode))){
        $taskFile=Join-Path $taskRoot ($taskCase[0]+'.json');$taskEncoding=$taskCase[1]
        [IO.File]::WriteAllBytes($taskFile,[byte[]]($taskEncoding.GetPreamble()+$taskEncoding.GetBytes($taskJson)))
        $taskBefore=Fixture-Hash $taskFile;$taskRows=@(Read-Json $taskFile)
        if($taskRows.Count -ne 3 -or $taskRows[0].id -ne 1 -or $taskRows[0].note -cne $taskUnicode -or $taskRows[0].nested.kept -cne 'yes' -or (Get-Hash $taskFile) -ne $taskBefore -or (Fixture-Hash $taskFile) -ne $taskBefore){throw 'BOM-aware JSON decoding changed shape, Unicode, nested data or raw file hashes.'}
        [pscustomobject]@{Case=($taskCase[0]+' JSON preserves three rows, Unicode and raw SHA256');Status='passed';SqlPerformed=$false}
    }
    $taskMalformed=Join-Path $taskRoot 'malformed-bom.json';$taskEncoding=[Text.UTF8Encoding]::new($true)
    [IO.File]::WriteAllBytes($taskMalformed,[byte[]]($taskEncoding.GetPreamble()+$taskEncoding.GetBytes('[{"id":1},INVALID]')))
    $taskRejected=$false;try{Read-Json $taskMalformed|Out-Null}catch{$taskRejected=$true}
    if(-not $taskRejected){throw 'Malformed JSON was accepted after BOM decoding.'}
    [pscustomobject]@{Case='malformed UTF8-BOM JSON remains rejected';Status='passed';SqlPerformed=$false}
}
$taskResults=@()
$taskResults+=@(Test-JsonEncodings)
foreach($taskScriptName in @('Verify-DailyBackfill.ps1','Invoke-MarketDataSql.ps1')){$taskResults+=Test-ConnectionOptions $taskScriptName 5 30;$taskResults+=Test-ConnectionOptions $taskScriptName 90 90}
$taskFixture=New-Fixture 'three-root-array-entries';$taskResults+=Run-Fixture $taskFixture 0 ''
$taskFixture=New-Fixture 'count-mismatch';$taskFixture.State.Items=@($taskFixture.State.Items[0],$taskFixture.State.Items[1]);Write-FixtureJson (Join-Path $taskFixture.Batch 'status.json') $taskFixture.State;$taskResults+=Run-Fixture $taskFixture 1 'membership do not agree'
$taskFixture=New-Fixture 'order-mismatch';$taskFixture.State.Items=@($taskFixture.State.Items[1],$taskFixture.State.Items[0],$taskFixture.State.Items[2]);Write-FixtureJson (Join-Path $taskFixture.Batch 'status.json') $taskFixture.State;$taskResults+=Run-Fixture $taskFixture 1 'instrument order changed'
$taskFixture=New-Fixture 'instrument-token-mismatch';$taskFixture.Manifest.Members[0].Instrument.instrument_token=999999;Write-FixtureJson (Join-Path $taskFixture.Batch 'manifest.json') $taskFixture.Manifest;$taskFixture.State.ManifestSha256=Fixture-Hash (Join-Path $taskFixture.Batch 'manifest.json');Write-FixtureJson (Join-Path $taskFixture.Batch 'status.json') $taskFixture.State;$taskResults+=Run-Fixture $taskFixture 1 'Frozen universe field changed: instrument_token'
$taskFixture=New-Fixture 'hash-mismatch';[IO.File]::AppendAllText($taskFixture.Universe,"`n");$taskResults+=Run-Fixture $taskFixture 1 'universe or its attributed receipt/review has changed'
$taskReport=[pscustomobject]@{Producer='DreamAlpha.OfflineVerifierArrayRegression/v1';Status='passed';FixtureOnly=$true;SqlPerformed=$false;RealGlobalLeaseAcquired=$false;Results=$taskResults}
Write-FixtureJson (Join-Path $taskRoot 'test-results.json') $taskReport
$taskReport|ConvertTo-Json -Depth 5
Write-Output "Offline evidence: $taskRoot"
