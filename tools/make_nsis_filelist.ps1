# Writes an NSIS include listing every file of the publish folder, so the
# installer can copy them and the uninstaller can delete exactly those (and
# nothing else in a folder the user may have chosen).
#   powershell -File tools\make_nsis_filelist.ps1 -SourceDir dist\app\win-x64 -Out dist\installer-files.nsh
param(
    [Parameter(Mandatory)][string]$SourceDir,
    [Parameter(Mandatory)][string]$Out
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path $SourceDir).Path.TrimEnd('\')
$files = Get-ChildItem -Path $root -Recurse -File | Where-Object { $_.Extension -ne '.pdb' } | Sort-Object FullName
$dirs = @{}
$install = New-Object System.Collections.Generic.List[string]
$delete = New-Object System.Collections.Generic.List[string]
foreach ($f in $files) {
    $rel = $f.FullName.Substring($root.Length + 1)
    $sub = Split-Path $rel -Parent
    $target = if ($sub) { '$INSTDIR\' + $sub } else { '$INSTDIR' }
    $install.Add("  SetOutPath `"$target`"")
    $install.Add("  File `"$($f.FullName)`"")
    $delete.Add("  Delete `"$target\$($f.Name)`"")
    $p = $sub
    while ($p) { $dirs[$p] = $true; $p = Split-Path $p -Parent }
}
$rmdirs = $dirs.Keys | Sort-Object { $_.Length } -Descending | ForEach-Object { "  RMDir `"`$INSTDIR\$_`"" }
$lines = @('!macro INSTALL_FILES') + $install + @('!macroend', '!macro UNINSTALL_FILES') + $delete + $rmdirs + @('!macroend')
# NSIS reads UTF-8 only with a BOM; paths here are ASCII in practice but keep it safe.
[System.IO.File]::WriteAllLines($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Out), $lines, (New-Object System.Text.UTF8Encoding($true)))
Write-Host "Wrote $Out ($($files.Count) files)"
