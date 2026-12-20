# 試験用の小さな mado(ホストで動かす)。画面(server のビルドが書き出した web/)を配り、/ws で本物の中継(server/Relay.cs をそのままコンパイル)を通して
# Hyper-V の試験用 VM の RDP へつなぐ。OIDC のログインは無い(localhost だけで待つ)。ブラウザで http://localhost:<Port>/ を開く。
#   pwsh -File tools/hyperv-test/mini-mado.ps1 -Target 172.22.x.x
# 先に `dotnet build server` で server/obj/Debug/net11.0/web を作っておく(wslc の mcr.microsoft.com/dotnet/sdk:11.0 でよい)
param([Parameter(Mandatory)][string]$Target, [int]$TargetPort = 3389, [int]$Port = 8790)
$ErrorActionPreference = 'Stop'
$repo = Split-Path (Split-Path $PSScriptRoot)
$web = Join-Path $repo 'server/obj/Debug/net11.0/web'
if (-not (Test-Path (Join-Path $web 'rdp.js'))) { throw "$web が無い(先に dotnet build server)" }

# 中継は本物のコードを使う。internal なので、同じアセンブリに公開の入口を足す
$tmp = Join-Path ([IO.Path]::GetTempPath()) "mini-mado-$PID"
New-Item -ItemType Directory -Force $tmp | Out-Null
@'
#nullable enable
global using System;
global using System.IO;
global using System.Linq;
global using System.Collections.Generic;
global using System.Threading;
global using System.Threading.Tasks;
namespace Mado
{
    internal sealed record Target(string Name, string Host, int Port);
    public static class MiniRelay
    {
        public static Task Run(System.Net.WebSockets.WebSocket ws, string host, int port) =>
            Relay.Run(new WebSocketChannel(ws), _ => new Target("vm", host, port), m => Console.WriteLine($"{DateTime.Now:HH:mm:ss} relay: {m}"), CancellationToken.None);
    }
}
'@ | Set-Content (Join-Path $tmp 'mini.cs') -Encoding utf8
$files = @((Join-Path $tmp 'mini.cs')) + ('Der.cs', 'RdCleanPath.cs', 'Relay.cs' | ForEach-Object { Join-Path $repo "server/$_" })
# サーバーの csproj と同じく、nullable の注釈を有効にしてコンパイルする
Add-Type -Path $files -CompilerOptions "-nullable:enable"
Remove-Item -Recurse -Force $tmp

# 画面は mado では Slices/Home.cshtml が書く。ここでは RDP の先 1 つのページを同じ形で置く(ログインと一覧は無い)
$page = [Text.Encoding]::UTF8.GetBytes(@"
<!doctype html>
<html lang="ja">
<head>
<meta charset="utf-8" /><meta name="viewport" content="width=device-width, initial-scale=1" /><meta name="color-scheme" content="light dark" />
<title>vm - mini-mado</title>
<link rel="stylesheet" href="/assets/vendor/blades.min.css" /><link rel="stylesheet" href="/assets/style.css" />
</head>
<body>
<main id="home" data-version="mini-mado" data-ws="ws://localhost:$Port/ws" data-target="mado-test" data-logins="[]">
<div class="column">
<header class="brand"><div><h1>mini-mado</h1><p id="who">$Target`:$TargetPort</p></div></header>
<form id="login" hidden>
<label><input name="username" autocomplete="username" placeholder=" " required /><span>Windows のユーザー名</span></label>
<label><input name="password" type="password" autocomplete="current-password" placeholder=" " required /><span>パスワード</span></label>
<div id="save-field" hidden><label><input type="checkbox" name="save" />パスワードをこの端末に保存する</label><button type="button" class="secondary small" id="forget" hidden>保存を消去</button></div>
<p id="save-note" class="note" role="status"></p>
<button type="submit">接続</button>
<p id="status" class="note" role="status"></p>
</form>
<footer><a href="/logout" id="logout">ログアウト</a> · <span id="version">mini-mado</span></footer>
</div>
</main>
<nav id="toolbar" class="bar overlay" hidden>
<ul><li><strong id="current" class="live">mado-test</strong></li></ul>
<ul>
<li><button type="button" class="secondary" data-action="ctrl-alt-del">Ctrl+Alt+Del</button></li>
<li><button type="button" class="secondary" data-action="meta">Windows キー</button></li>
<li><button type="button" class="secondary" data-action="diag">診断</button></li>
<li><button type="button" class="secondary" data-action="fullscreen">全画面</button></li>
<li><button type="button" class="secondary" data-action="disconnect">切断</button></li>
</ul>
</nav>
<dialog id="cert" aria-labelledby="cert-title" aria-describedby="cert-lead"><article><header><h2 id="cert-title"></h2></header><p id="cert-lead"></p><dl id="cert-info"></dl>
<footer><form method="dialog"><button class="secondary" value="cancel">取消</button><button value="trust"></button></form></footer></article></dialog>
<div id="screen" class="idle"></div>
<pre id="diag" hidden></pre>
<script type="module" src="/assets/rdp.js"></script>
</body>
</html>
"@)

$types = @{ '.html' = 'text/html; charset=utf-8'; '.js' = 'text/javascript; charset=utf-8'; '.mjs' = 'text/javascript; charset=utf-8'; '.css' = 'text/css; charset=utf-8'; '.svg' = 'image/svg+xml'; '.woff2' = 'font/woff2' }
$listener = [Net.HttpListener]::new()
$listener.Prefixes.Add("http://localhost:$Port/")
$listener.Start()
Write-Host "mini-mado: http://localhost:$Port/ -> ${Target}:$TargetPort"
while ($listener.IsListening) {
	$ctx = $listener.GetContext()
	$path = $ctx.Request.Url.AbsolutePath
	$res = $ctx.Response
	try {
		# ほかのサイト(ブラウザで開いた別のページ)から中継や試験用の口を使わせない
		$origin = $ctx.Request.Headers['Origin']
		if ($origin -and $origin -ne "http://localhost:$Port") { $res.StatusCode = 403; $res.Close(); continue }
		if ($path -eq '/ws' -and $ctx.Request.IsWebSocketRequest) {
			$wsctx = $ctx.AcceptWebSocketAsync([NullString]::Value).GetAwaiter().GetResult()
			$null = [Mado.MiniRelay]::Run($wsctx.WebSocket, $Target, $TargetPort)
			continue
		}
		$body = $null; $type = 'application/json'
		if ($path -eq '/api/session') {
			$body = [Text.Encoding]::UTF8.GetBytes((@{ name = 'test'; version = 'mini-mado'; targets = @('mado-test'); ws = "ws://localhost:$Port/ws" } | ConvertTo-Json -Compress))
		} elseif ($path -eq '/test/password') {
			# 試験の自動化用(localhost だけ)。new-test-vm.ps1 が作った rdptest のパスワード
			$body = [IO.File]::ReadAllBytes((Join-Path $env:USERPROFILE '.mado-test/rdptest.txt')); $type = 'text/plain'
		} elseif ($path -eq '/test/upload' -and $ctx.Request.HttpMethod -eq 'POST') {
			# 試験用: ブラウザが記録した受信データ(WebSocket)を ~/.mado-test/capture.bin に置く
			$f = [IO.File]::Create((Join-Path $env:USERPROFILE '.mado-test/capture.bin'))
			$ctx.Request.InputStream.CopyTo($f); $f.Close()
			$body = [Text.Encoding]::UTF8.GetBytes('{"ok":true}')
		} elseif ($path -eq '/api/token') {
			$body = [Text.Encoding]::UTF8.GetBytes('{"token":"test"}')
		} elseif ($path -eq '/') {
			$body = $page; $type = 'text/html; charset=utf-8'
		} elseif ($path.StartsWith('/assets/')) {
			$file = Join-Path $web $path.Substring('/assets/'.Length)
			$full = [IO.Path]::GetFullPath($file)
			if ($full.StartsWith([IO.Path]::GetFullPath($web)) -and (Test-Path $full -PathType Leaf)) {
				$body = [IO.File]::ReadAllBytes($full)
				$type = $types[[IO.Path]::GetExtension($full)] ?? 'application/octet-stream'
			}
		}
		if ($null -eq $body) { $res.StatusCode = 404; $body = [byte[]]@() }
		$res.ContentType = $type
		$res.Headers['Cache-Control'] = 'no-store'
		$res.OutputStream.Write($body, 0, $body.Length)
		$res.Close()
	} catch {
		Write-Host "error: $_"
		try { $res.Abort() } catch {}
	}
}
