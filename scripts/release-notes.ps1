#Requires -Version 5.1
<#
.SYNOPSIS
Writes the release notes for a version tag to a file, used as the GitHub release body.

.DESCRIPTION
If docs/releases/<Tag>.md exists and is not empty, its content is used as-is.
Otherwise the notes are built from the first-parent commit subjects since the previous
version tag: version bumps and hub iteration commits are dropped, the 'Merge <ticket>: '
prefix is removed, and blanks and duplicates are skipped. When no entry remains, a short
neutral line is written, so the notes are never empty.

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
$range = if ($previous) { "$previous..$Tag" } else { $Tag }

$entries = New-Object System.Collections.Generic.List[string]
$seen = New-Object System.Collections.Generic.HashSet[string]
foreach ($raw in (Invoke-Git @('log', '--first-parent', '--format=%s', $range))) {
    $subject = $raw.Trim()
    if (-not $subject) { continue }
    # A version bump carries no information for users, whatever it is worded like.
    if ($subject -match '^(?:Version\s+)?[Vv]?\d+(?:\.\d+)*$') { continue }
    # Hub iteration commits are steps of one ticket, already described by its merge.
    if ($subject -match '^\s*(?:hub:\s*)?.*\(iter(?:ation)?\s+\d+\)\s*$') { continue }
    # 'Merge MP-2D81EBC601C9: <ticket title>' keeps only the title.
    $subject = ($subject -replace '^\s*Merge\s+[A-Za-z0-9._/-]+:\s*', '').Trim()
    if (-not $subject) { continue }
    if ($seen.Add($subject.ToLowerInvariant())) { $entries.Add($subject) }
}

if ($entries.Count -gt 0) {
    $text = ('## Changes' + "`n`n" + (($entries | ForEach-Object { "- $_" }) -join "`n") + "`n")
} else {
    $text = "Maintenance release.`n"
}
Write-Notes -Text $text
