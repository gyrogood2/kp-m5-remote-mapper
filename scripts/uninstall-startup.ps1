<#
  remote-mapper 자동 시작 해제 (+ 실행 중 프로세스 종료)
  Interception 드라이버는 건드리지 않습니다.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Continue'

$startup = [Environment]::GetFolderPath('Startup')
$lnk = Join-Path $startup 'RemoteMapper.lnk'

if (Test-Path $lnk) {
    Remove-Item $lnk -Force
    Write-Host "바로가기 삭제: $lnk"
} else {
    Write-Host "바로가기 없음: $lnk"
}

$proc = Get-Process remote-mapper -ErrorAction SilentlyContinue
if ($proc) {
    $proc | Stop-Process -Force
    Write-Host "프로세스 종료: remote-mapper ($($proc.Id -join ', '))"
} else {
    Write-Host "실행 중인 remote-mapper 없음"
}

Write-Host ""
Write-Host "Interception 까지 제거하려면 (관리자):"
Write-Host '  "...\command line installer\install-interception.exe" /uninstall'
Write-Host "  그 다음 재부팅"
