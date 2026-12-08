# Installs or updates every skill in this folder for Claude Code on this machine.
# Copies each skills\<name>\ folder to $HOME\.claude\skills\<name>\ (only when the SKILL.md differs).
# Run from anywhere:  powershell -ExecutionPolicy Bypass -File skills\install-skills.ps1
$src = Split-Path -Parent $MyInvocation.MyCommand.Path
$dst = Join-Path $HOME ".claude\skills"
New-Item -ItemType Directory -Force -Path $dst | Out-Null
Get-ChildItem -Directory $src | Where-Object { Test-Path (Join-Path $_.FullName "SKILL.md") } | ForEach-Object {
    $skillName = $_.Name
    $target = Join-Path $dst $skillName
    $newFile = Join-Path $_.FullName "SKILL.md"
    $oldFile = Join-Path $target "SKILL.md"
    if ((Test-Path $oldFile) -and ((Get-FileHash $oldFile).Hash -eq (Get-FileHash $newFile).Hash)) {
        Write-Output "current   $skillName"
    } else {
        if (Test-Path $target) { Remove-Item -Recurse -Force $target }
        Copy-Item -Recurse $_.FullName $target
        Write-Output "installed $skillName"
    }
}
