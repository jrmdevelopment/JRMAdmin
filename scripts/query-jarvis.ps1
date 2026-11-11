<#
  Read-only query against the live Jarvis database (shared with JarvisRec), for investigation.

    powershell -NoProfile -ExecutionPolicy Bypass -File scripts/query-jarvis.ps1 -Sql "SELECT ... FROM ..."

  Safety, in layers:
    1. Only a single SELECT (or WITH ... SELECT) statement is accepted. String literals and comments are
       stripped before checking, then any write/DDL/exec keyword, SELECT INTO, or a second statement is refused.
    2. The query runs inside a transaction that is always rolled back.
    3. The connection asks for ApplicationIntent=ReadOnly.
  The connection string comes from JarvisAdmin.Web\appsettings.Production.local.json and is never printed.
#>
param(
    [Parameter(Mandatory = $true)][string]$Sql,
    [int]$MaxRows = 500,
    [int]$TimeoutSeconds = 60
)

$ErrorActionPreference = 'Stop'

# --- 1. Validate the statement ---------------------------------------------------------------
$check = $Sql
$check = [regex]::Replace($check, "'(?:[^']|'')*'", "''")           # string literals
$check = [regex]::Replace($check, '\[[^\]]*\]', '[x]')               # [bracketed] identifiers
$check = [regex]::Replace($check, '--[^\r\n]*', ' ')                 # line comments
$check = [regex]::Replace($check, '/\*[\s\S]*?\*/', ' ')             # block comments
$check = $check.Trim().TrimEnd(';').Trim()

if ($check -notmatch '^(?i)(select|with)\b') {
    Write-Error "Refused: only a SELECT (or WITH ... SELECT) statement is allowed."
    exit 2
}
if ($check.Contains(';')) {
    Write-Error "Refused: only one statement is allowed (no ';' between statements)."
    exit 2
}
$blocked = '\b(insert|update|delete|merge|drop|alter|create|truncate|exec|execute|grant|revoke|deny|into|bulk|openrowset|opendatasource|openquery|dbcc|backup|restore|shutdown|kill|waitfor|use|reconfigure|sp_\w+|xp_\w+)\b'
$m = [regex]::Match($check, $blocked, 'IgnoreCase')
if ($m.Success) {
    Write-Error "Refused: '$($m.Value)' is not allowed in a read-only query."
    exit 2
}

# --- 2. Connection string --------------------------------------------------------------------
$settingsPath = Join-Path $PSScriptRoot '..\JarvisAdmin.Web\appsettings.Production.local.json'
$settings = Get-Content $settingsPath -Raw | ConvertFrom-Json
$builder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder $settings.ConnectionStrings.JarvisConnection
$builder.ApplicationIntent = 'ReadOnly'

# --- 3. Run inside a transaction that is always rolled back -----------------------------------
$conn = New-Object System.Data.SqlClient.SqlConnection $builder.ConnectionString
try {
    $conn.Open()
    $tx = $conn.BeginTransaction()
    try {
        $cmd = $conn.CreateCommand()
        $cmd.Transaction = $tx
        $cmd.CommandTimeout = $TimeoutSeconds
        $cmd.CommandText = $Sql
        $reader = $cmd.ExecuteReader()
        $table = New-Object System.Data.DataTable
        $table.Load($reader)
        $reader.Close()
    }
    finally {
        $tx.Rollback()
    }
}
finally {
    $conn.Close()
}

$total = $table.Rows.Count
$rows = $table.Rows | Select-Object -First $MaxRows
if ($total -eq 0) {
    "(no rows)"
} else {
    $rows | Select-Object * -ExcludeProperty RowError, RowState, Table, ItemArray, HasErrors |
        Format-Table -AutoSize | Out-String -Width 500
    if ($total -gt $MaxRows) { "($total rows; first $MaxRows shown)" } else { "($total rows)" }
}
