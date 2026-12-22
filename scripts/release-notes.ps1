#Requires -Version 5.1
<#
.SYNOPSIS
Writes the release notes for a version tag to a file, used as the GitHub release body.

.DESCRIPTION
If docs/releases/<Tag>.md exists and is not empty, its content is used as-is.
Otherwise the notes are collected from the files added to docs/releases/next/ since the
previous version tag, one file per ticket and one bullet per line; blanks and duplicates
are skipped. Without any such file a short neutral line is written, so the notes are never
empty. Commit subjects and ticket titles are never published.

.PARAMETER Tag
The release tag, for example v0.10.4.

.PARAMETER OutFile
The file to write, encoded as UTF-8 without BOM.

.EXAMPLE
./scripts/release-notes.ps1 -Tag v0.10.4 -OutFile release-notes.md
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Tag,
    [Parameter(Mandatory = $true)][string]$OutFile
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# Git writes UTF-8; without this, PowerShell decodes umlauts and other non-ASCII text wrongly.
try { [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false) } catch { Write-Warning 'Output encoding could not be set to UTF-8.' }

$repoRoot = Split-Path -Parent $PSScriptRoot

function Invoke-Git {
    param(
        [Parameter(Mandatory = $true)][string[]]$GitArguments,
        [switch]$AllowFailure
    )
    # Native output arrives line by line; stderr must not turn into a terminating error.
    $ErrorActionPreference = 'Continue'
    $output = & git -C $repoRoot -c core.quotepath=false -c i18n.logOutputEncoding=UTF-8 @GitArguments 2>&1
    $exitCode = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'
    if ($exitCode -ne 0) {
        $detail = (($output | ForEach-Object { "$_" }) -join ' ').Trim()
        if ($AllowFailure) { return $null }
        throw "git $($GitArguments -join ' ') failed with exit code $exitCode. $detail"
    }
    # Git warnings on stderr arrive as error records; only real output belongs to the result.
    return @($output | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] } | ForEach-Object { "$_" })
}

function Write-Notes {
    param([Parameter(Mandatory = $true)][AllowEmptyString()][string]$Text)
    # The .NET file APIs do not follow PowerShell's current location, so resolve the path first.
    $target = $OutFile
    if (-not [System.IO.Path]::IsPathRooted($target)) {
        $target = Join-Path (Get-Location).ProviderPath $target
    }
    $directory = Split-Path -Parent $target
    if ($directory -and -not (Test-Path $directory)) { New-Item -ItemType Directory -Path $directory | Out-Null }
    [System.IO.File]::WriteAllText($target, $Text, [System.Text.UTF8Encoding]::new($false))
}

$Tag = $Tag.Trim()
if (-not $Tag) { throw 'The tag must not be empty.' }

# Fail early with a clear message when the tag is unknown, so a broken release does not
# silently fall back to the whole history.
Invoke-Git @('rev-parse', '--verify', "$Tag^{commit}") | Out-Null

$curated = Join-Path $repoRoot "docs/releases/$Tag.md"
if (Test-Path -LiteralPath $curated -PathType Leaf) {
    # Read once with explicit UTF-8 (a leading BOM is still stripped), so non-ASCII text
    # is decoded correctly even under Windows PowerShell 5.1.
    $curatedText = [System.IO.File]::ReadAllText($curated, [System.Text.UTF8Encoding]::new($false))
    if (-not [string]::IsNullOrWhiteSpace($curatedText)) {
        # Pass the curated text through unchanged: no TrimEnd() and no added newline,
        # so the file is written exactly as it was committed.
        Write-Notes -Text $curatedText
        return
    }
}

# The previous version tag is optional: for the first release the whole history is the range.
$previous = Invoke-Git @('describe', '--tags', '--abbrev=0', '--match', 'v*', "$Tag^") -AllowFailure |
    Where-Object { $_ } | Select-Object -First 1
if ($previous -and $previous -eq $Tag) { $previous = $null }

# Only notes written for users are published. Commit subjects hold raw ticket titles and never get in here.
$notesPath = 'docs/releases/next/'
$files = if ($previous) {
    Invoke-Git @('diff', '--name-only', '--no-renames', '--diff-filter=A', $previous, $Tag, '--', $notesPath)
} else {
    Invoke-Git @('ls-tree', '-r', '--name-only', $Tag, '--', $notesPath)
}

$entries = New-Object System.Collections.Generic.List[string]
$seen = New-Object System.Collections.Generic.HashSet[string]
foreach ($file in ($files | Where-Object { $_ -like '*.md' })) {
    # Read from the tag, not from the working tree: that is what gets released.
    foreach ($raw in (Invoke-Git @('show', "${Tag}:$file"))) {
        $entry = ($raw.Trim([char]0xFEFF, ' ', "`t") -replace '^[-*]\s+', '').Trim()
        if (-not $entry) { continue }
        if ($seen.Add($entry.ToLowerInvariant())) { $entries.Add($entry) }
    }
}

if ($entries.Count -gt 0) {
    $text = ('## Changes' + "`n`n" + (($entries | ForEach-Object { "- $_" }) -join "`n") + "`n")
} else {
    Write-Warning "No release notes found in $notesPath for $Tag."
    $text = "Maintenance release.`n"
}
Write-Notes -Text $text
