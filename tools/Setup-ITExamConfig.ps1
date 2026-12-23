# Generates private ASP.NET Framework configuration files; never prints secrets.
[CmdletBinding()]
param(
    [string] $OutputDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) 'App_Data\ITExamConfig')
)

$ErrorActionPreference = 'Stop'
$OutputDirectory = [System.IO.Path]::GetFullPath($OutputDirectory)
$connectionPath = Join-Path $OutputDirectory 'connectionStrings.config'
$machineKeyPath = Join-Path $OutputDirectory 'machineKey.config'

# No automatic rotation/overwrite: a changed machine key affects sessions/tokens.
if ((Test-Path -LiteralPath $connectionPath) -or (Test-Path -LiteralPath $machineKeyPath)) {
    throw 'Private configuration already exists. Use a new empty output directory for rotation.'
}

function New-RandomHex([int]$ByteCount) {
    $buffer = New-Object byte[] $ByteCount
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try {
        $rng.GetBytes($buffer)
        return ([BitConverter]::ToString($buffer)).Replace('-', '')
    } finally {
        $rng.Dispose()
        [Array]::Clear($buffer, 0, $buffer.Length)
    }
}

function Save-XmlExclusive([string]$Path, [System.Xml.XmlDocument]$Doc) {
    # CreateNew prevents silently replacing an existing file.
    $stream = [System.IO.File]::Open($Path, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write)
    try {
        $settings = New-Object System.Xml.XmlWriterSettings
        $settings.Encoding = New-Object System.Text.UTF8Encoding($false)
        $settings.Indent = $true
        $writer = [System.Xml.XmlWriter]::Create($stream, $settings)
        try { $Doc.Save($writer) } finally { $writer.Dispose() }
    } finally { $stream.Dispose() }
}

# Use a masked prompt for the complete connection string, preserving the user's
# driver options (including MARS) and allowing either Windows or SQL auth.
Add-Type -AssemblyName System.Data
$secure = Read-Host 'Enter the NEW full SQL connection string (input hidden)' -AsSecureString
$ptr = [IntPtr]::Zero
$plain = $null
$builder = $null
$connectionDoc = $null
$machineDoc = $null
$entry = $null
$validation = $null
$decryption = $null
try {
    $ptr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    $plain = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr)
    try {
        $builder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
        $builder.ConnectionString = $plain
    } catch {
        throw 'Invalid SQL connection string syntax. Review it locally without sharing the value.'
    }
    if ([string]::IsNullOrWhiteSpace($builder.DataSource) -or [string]::IsNullOrWhiteSpace($builder.InitialCatalog)) {
        throw 'Data Source and Initial Catalog are required.'
    }
    if (-not $builder.IntegratedSecurity -and
        ([string]::IsNullOrWhiteSpace($builder.UserID) -or [string]::IsNullOrWhiteSpace($builder.Password))) {
        throw 'For SQL authentication, User ID and Password are required.'
    }
    $builder.MultipleActiveResultSets = $true
    $builder.PersistSecurityInfo = $false

    $connectionDoc = New-Object System.Xml.XmlDocument
    [void]$connectionDoc.AppendChild($connectionDoc.CreateXmlDeclaration('1.0','utf-8',$null))
    $root = $connectionDoc.CreateElement('connectionStrings')
    [void]$connectionDoc.AppendChild($root)
    $entry = $connectionDoc.CreateElement('add')
    $entry.SetAttribute('name','ItExamDbConnection')
    $entry.SetAttribute('providerName','System.Data.SqlClient')
    $entry.SetAttribute('connectionString',$builder.ConnectionString)
    [void]$root.AppendChild($entry)

    $machineDoc = New-Object System.Xml.XmlDocument
    [void]$machineDoc.AppendChild($machineDoc.CreateXmlDeclaration('1.0','utf-8',$null))
    $machine = $machineDoc.CreateElement('machineKey')
    $validation = New-RandomHex 64
    $decryption = New-RandomHex 32
    $machine.SetAttribute('validationKey',$validation)
    $machine.SetAttribute('decryptionKey',$decryption)
    $machine.SetAttribute('validation','HMACSHA256')
    $machine.SetAttribute('decryption','AES')
    [void]$machineDoc.AppendChild($machine)

    [void][System.IO.Directory]::CreateDirectory($OutputDirectory)
    Save-XmlExclusive $connectionPath $connectionDoc
    try {
        Save-XmlExclusive $machineKeyPath $machineDoc
    } catch {
        # Only remove the connection file this invocation successfully created.
        Remove-Item -LiteralPath $connectionPath -ErrorAction SilentlyContinue
        throw
    }
    Write-Host 'Created both private configuration files. No keys printed.'
    Write-Host 'Keep these files out of Git, published packages, and shared backups.'
    Write-Host 'Set NTFS permissions for the proper application pool identity.'
} finally {
    if ($ptr -ne [IntPtr]::Zero) { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr) }
    if ($null -ne $secure) { $secure.Dispose() }
    $plain = $null
    $builder = $null
    $entry = $null
    $connectionDoc = $null
    $machineDoc = $null
    $machine = $null
    $validation = $null
    $decryption = $null
}
