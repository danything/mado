# mado-agent install / uninstall を本物の Windows で試す(CI の check.yml)。サービスとフォルダを作るので、手元の PC では動かさない
#   pwsh agent/install-test.ps1 <publish したフォルダ>
param([Parameter(Mandatory)][string]$Publish)
$ErrorActionPreference = 'Stop'
if (-not $env:CI) { throw 'CI の中だけで動かす' }
$new = Resolve-Path (Join-Path $Publish 'mado-agent.exe')
$dir = "$env:ProgramFiles\mado-agent"
$data = "$env:ProgramData\mado-agent"
$installed = "$dir\mado-agent.exe"

function Assert($ok, [string]$what) { if (-not $ok) { throw "だめ: $what" }; "ok: $what" }
function Invoke-Agent([string]$exe, [string[]]$arguments, [int]$expect = 0) {
  $out = & $exe @arguments 2>&1 | Out-String
  Write-Host $out
  if ($LASTEXITCODE -ne $expect) { throw "$arguments の終了コードが $LASTEXITCODE($expect のはず)" }
  $out
}
function Assert-Running([string]$what) {
  Assert ((Get-Service mado-agent).Status -eq 'Running') "$what 動いている"
  Assert ((Get-FileHash $installed).Hash -eq (Get-FileHash $new).Hash) "$what 新しい exe"
  Assert (-not (Get-ChildItem $dir -Filter *.old)) "$what 控えが残っていない"
}

# 名前と URL が無い・URL が違うときは、何も入れない
$null = Invoke-Agent $new @('install') 1
$null = Invoke-Agent $new @('install', '--server', 'http://mado.example.com', '--name', 'ci') 1
Assert (-not (Get-Service mado-agent -ErrorAction SilentlyContinue)) 'だめな引数ではサービスを作らない'
Assert (-not (Test-Path "$data\agent.json")) 'だめな引数では設定を残さない'

# MSI で入れた v0.25.1 からの移り。設定と鍵はそのまま使う
gh release download v0.25.1 -R danything/mado -p mado-agent.msi -D $env:RUNNER_TEMP
$p = Start-Process msiexec -ArgumentList '/i', "$env:RUNNER_TEMP\mado-agent.msi", '/qn', '/norestart' -Wait -PassThru
Assert ($p.ExitCode -eq 0) 'v0.25.1 の MSI が入る'
'{ "server": "https://mado.example.com", "name": "ci" }' | Set-Content "$data\agent.json"
$null = Invoke-Agent $installed @('keygen')
$key = (Get-FileHash "$data\agent.key.dpapi").Hash
Restart-Service mado-agent
$null = Invoke-Agent $new @('install')
Assert-Running 'MSI からの移りのあと'
Assert ((Get-FileHash "$data\agent.key.dpapi").Hash -eq $key) '鍵が変わっていない'
$msi = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' | Where-Object { $_.PSObject.Properties['DisplayName'] -and $_.DisplayName -eq 'mado-agent' }
Assert (-not $msi) 'MSI の登録が消えている'

# サービスの設定とフォルダの権限
$service = Get-CimInstance Win32_Service -Filter "Name='mado-agent'"
Assert ($service.StartMode -eq 'Auto' -and $service.StartName -eq 'LocalSystem') '自動起動で LocalSystem'
Assert ($service.PathName -eq "`"$installed`"") 'サービスの exe の道が引用符つき'
$failure = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Services\mado-agent').FailureActions
Assert ([BitConverter]::ToInt32($failure, 0) -eq 86400 -and [BitConverter]::ToInt32($failure, 12) -eq 3 -and [BitConverter]::ToInt32($failure, 20) -eq 1 -and [BitConverter]::ToInt32($failure, 24) -eq 5000) '落ちたら 5 秒後に起こし直す'
Assert ((Get-Acl $data).Sddl -eq 'O:BAG:SYD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)') 'ProgramData は SYSTEM と Administrators だけ'

# 途中で失敗したら、前のものに戻る。exe を置いたあとの DLL を掴んでおいて、写せなくする
$dll = (Get-FileHash "$dir\datachannel.dll").Hash
$bad = New-Item -ItemType Directory "$env:RUNNER_TEMP\bad"
Copy-Item (Join-Path $Publish '*') $bad
$lock = [IO.File]::Open("$bad\datachannel.dll", 'Open', 'Read', 'None')
try { $null = Invoke-Agent "$bad\mado-agent.exe" @('install') 1 } finally { $lock.Dispose() }
Assert-Running '戻したあと'
Assert ((Get-FileHash "$dir\datachannel.dll").Hash -eq $dll) 'DLL も戻っている'

# 入れ直し、外す
$null = Invoke-Agent $new @('install')
Assert-Running '入れ直したあと'
$null = Invoke-Agent $new @('uninstall')
Assert (-not (Get-Service mado-agent -ErrorAction SilentlyContinue)) 'サービスが消えている'
Assert (-not (Test-Path $installed)) 'exe が消えている'
Assert (Test-Path "$data\agent.json") '設定は残っている'

# 何も無いところへ
Remove-Item -Recurse -Force $data
$out = Invoke-Agent $new @('install', '--server', 'https://mado.example.com', '--name', 'ci')
Assert ($out -match '"key_sha256": "[0-9a-f]{64}"') 'mado.json に書く行を出す'
Assert-Running '初めて入れたあと'
# 入っている exe から外す(自分は再起動のときに消える)
$null = Invoke-Agent $installed @('uninstall')
Assert (-not (Get-Service mado-agent -ErrorAction SilentlyContinue)) '入っている exe からも外せる'
