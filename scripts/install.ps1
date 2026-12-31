& {
    $ErrorActionPreference = 'Stop'
    $base = 'https://github.com/TerraScale/terrascale/releases/download'
    $arch = if ($env:PROCESSOR_ARCHITEW6432) { $env:PROCESSOR_ARCHITEW6432 } else { $env:PROCESSOR_ARCHITECTURE }
    $name = switch ($arch) {
        'AMD64' { 'ts-win-x64.exe' }
        'ARM64' { 'ts-win-arm64.exe' }
        default { throw 'Use 64-bit Windows on Intel or Arm.' }
    }
    $bin = Join-Path $HOME '.terrascale\bin'
    New-Item -ItemType Directory -Force -Path $bin | Out-Null
    $target = Join-Path $bin 'ts.exe'
    $temp = Join-Path $bin ([IO.Path]::GetRandomFileName())
    try {
        Invoke-WebRequest -UseBasicParsing "$base/cli-latest/$name.manifest" -OutFile $temp
        $manifest = [IO.File]::ReadAllText($temp).Trim().Split(' ')
        if ($manifest[0] -cnotmatch '\A(0|[1-9][0-9]*)[.](0|[1-9][0-9]*)[.](0|[1-9][0-9]*)\z') {
            throw 'Invalid release version. Run the installer again.'
        }
        Invoke-WebRequest -UseBasicParsing "$base/cli-v$($manifest[0])/$name" -OutFile $temp
        if ($manifest[1] -ne $name -or (Get-FileHash $temp -Algorithm SHA256).Hash -ne $manifest[2]) {
            throw 'Checksum failed. Run the installer again.'
        }
        if (Test-Path $target) {
            [IO.File]::Replace($temp, $target, $null)
        } else {
            [IO.File]::Move($temp, $target)
        }
    } finally {
        Remove-Item -Force $temp -ErrorAction SilentlyContinue
    }
    $path = [Environment]::GetEnvironmentVariable('Path', 'User')
    if ($path -split ';' -notcontains $bin) {
        [Environment]::SetEnvironmentVariable('Path', "$bin;$path", 'User')
    }
    if ($env:Path -split ';' -notcontains $bin) { $env:Path = "$bin;$env:Path" }
    Write-Host "Installed ts $($manifest[0]). Run`n`nts deploy"
}
