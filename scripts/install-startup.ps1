<#
  remote-mapper 자동 시작 등록 (사용자 시작프로그램 폴더에 바로가기 생성)
  관리자 권한 불필요.
#>
[CmdletBinding()]
param(
    [string]$ExePath = ""
)

$ErrorActionPreference = 'Stop'

if (-not $ExePath) {
    $ExePath = Join-Path $PSScriptRoot '..\bin\Release\net8.0-windows\remote-mapper.exe'
}

if (-not (Test-Path $ExePath)) {
    throw "exe 를 찾을 수 없습니다: $ExePath (먼저 dotnet build -c Release)"
}

$ExePath = (Resolve-Path $ExePath).Path
$startup = [Environment]::GetFolderPath('Startup')
$lnk = Join-Path $startup 'RemoteMapper.lnk'

$ws = New-Object -ComObject WScript.Shell
$s = $ws.CreateShortcut($lnk)
$s.TargetPath = $ExePath
$s.WorkingDirectory = Split-Path $ExePath
$s.Description = 'Remote Mapper (620A:0407 air mouse remapper)'
$s.Save()

Write-Host "등록됨: $lnk"
Write-Host "대상: $ExePath"
