# mado

OIDC でログインして、ブラウザから RDP するゲートウェイ。Windows のサービスとして動き、MSI で入れる。Linux のコンテナでリバースプロキシの後ろにも置ける(下の「コンテナで動かす」)。
Intel AMT の機械も並べられ、電源の操作、SOL(シリアルの端末)、IDE-R(手元の ISO を CD として見せて起動する)、IP の設定の変更が使える([docs/amt.md](docs/amt.md))。
Talos のノードも並べられ、ノードの様子(CPU・メモリ・サービス・プロセス・ログ)を mado が Talos API から読んで画面に並べる(AMT の認証は要らない。[docs/talos.md](docs/talos.md))。
つなぐ先の一覧には、応答があるか(ping)と、止まっている PC の「起動」(Wake-on-LAN)が出る([docs/ping-wol.md](docs/ping-wol.md))。

| つなぐ前                                                           | つないだ画面                                                       |
| ------------------------------------------------------------------ | ------------------------------------------------------------------ |
| <img src="docs/images/login.png" alt="つなぐ前の画面" width="300"> | <img src="docs/images/session.jpg" alt="つないだ画面" width="560"> |

画像は試験用の Windows 11(Hyper-V)につないだところ。

RDP はブラウザの中の TypeScript 実装(`web/rdp/`)が話す。Guacamole と違って、サーバーでは画面を描かない。
mado はログインの確認と、ブラウザと RDP サーバーの間の中継(RDCleanPath)をする。

```
ブラウザ ──https──> mado ──OIDC──> Entra ID などの IdP
   │  RDP クライアント(TS)
   ├──WebTransport /wt(UDP 443、RDCleanPath)──┐
   └──wss /ws(TCP 443、RDCleanPath)──────────┴─> mado ──TCP + TLS──> RDP(既定 127.0.0.1:3389)
```

- 外に開けるのは TCP 443 と 80、UDP 443。80 は Let's Encrypt の確認と https への転送に使う。3389 は開けない
- 中継はまず WebTransport(HTTP/3、UDP)で試し、1.5 秒で開かなければ WebSocket(TCP)に移る。UDP 443 を開けない(ルーターで UDP 443 を転送しない)ときも、WebSocket で使える。WebTransport は輻輳制御に BBR を使い、損失のある回線で TCP より速度を保ちやすい
- WebTransport の CONNECT には Cookie が付かない。そのため /wt は Origin と、/api/token の出した使い捨てのトークン(60 秒、1 度だけ)で確かめる。トークンは CONNECT の URL(`/wt?token=`)に入るが、mado はパスをログに書かない。正しい CONNECT の来ない接続、要求を送らない口は 10 秒で閉じ、確かめる前の接続の数も絞る
- つなぐ先は設定の `targets` に書いたものに限る。ブラウザが選んだ先はサーバーが発行するトークンに入れて渡すので、ブラウザから任意の宛先は指定できない
- Windows のユーザー名とパスワードはブラウザの中で CredSSP に使う。mado には送らない
- AMT のパスワードも同じで、ブラウザが HTTP Digest の応答を計算する。mado は決まった AMT の WS-Man(`/wsman`)とリダイレクト(SOL)の port にだけ中継する。AMT の port は外に開けない([docs/amt.md](docs/amt.md#ネットワークとセキュリティ))
- AMT と RDP のユーザー名とパスワードは、つなぐ前の画面で「パスワードをこの端末に保存する」を選んでつながったときだけ、ブラウザの中に保存できる(つなぐ先と種類ごと)。取り出せない AES-GCM の鍵(WebCrypto)で暗号化して IndexedDB に置き、mado には送らない。守れるのは「プロファイルのファイルを読まれても平文は出ない」までで、同じブラウザでページを開ける人と、ページに入り込んだスクリプトからは使える。「保存を消去」と、画面のログアウトで消える([docs/amt.md](docs/amt.md#ユーザー名とパスワードの保存))
- Talos のダッシュボードは、mado が Talos API(gRPC、50000 番、mTLS)を直接読み、値を JSON で `/ws/talos` に流す(`talosctl` は使わない)。読む先と鍵は mado.json で決まり、ブラウザは選べない。バーの「シャットダウン」「再起動」は Talos API の `Shutdown` / `Reboot` を決まった中身で頼む(2 回押しで確定)。talosconfig は `os:operator`(設定は変えられない)のもの。Windows では DPAPI で保護して置き、復号した中身はメモリにだけ置く。コンテナでは読み取りだけで置いたファイル(Kubernetes の Secret)の場所を渡す([docs/talos.md](docs/talos.md#鍵の扱い))
- mado は RDP サーバーの証明書を検証しない(自己署名なので)。代わりにブラウザが、つなぐ先ごとに証明書の SHA-256 の指紋を覚えて比べる(trust on first use)。はじめての先では証明書を見せて信頼するかを聞き、前と違えば強く警告する。断ればユーザー名もパスワードも使わない。mado と RDP サーバーの間に割り込まれても、気づかずに認証を渡さないため。詳しくは [docs/rdp-client.md](docs/rdp-client.md#rdp-サーバーの証明書)
- 証明書は Let's Encrypt から取り、残り 30 日を切ったら取り直す(HTTP-01)

## 構成

| ディレクトリ     | 内容                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                  |
| ---------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `server/`        | .NET 11 の Native AOT。Kestrel(`CreateSlimBuilder`)を `UseWindowsService` でサービスにしている。ASP.NET Core の OIDC は AOT で使えないので、OIDC・ACME・DER・RDCleanPath は自前で書いた。WebTransport(HTTP/3、QPACK)も自前で、msquic を直接呼ぶ(`server/Quic/`)。Talos API の gRPC・protobuf も自前で、Linux の mTLS は libssl を直接呼ぶ(Ed25519 の鍵のため。`server/TalosTls.cs`)。画面の HTML は RazorSlices(`server/Slices/`)。外部パッケージは `Microsoft.Extensions.Hosting.WindowsServices`・msquic(`Microsoft.Native.Quic.MsQuic.Schannel`)・RazorSlices だけ |
| `web/`           | 画面。TypeScript と [Blades CSS](https://blades.dev/)。見た目と言葉の決まりは [docs/design.md](docs/design.md)。RDP クライアントは `web/rdp/`(詳しくは [docs/rdp-client.md](docs/rdp-client.md))、AMT は `web/amt/`(SOL の端末は xterm.js。[docs/amt.md](docs/amt.md))、Talos のダッシュボードは mado が書くページに、mado が送る値を `web/pages/talos.ts` が入れる([docs/talos.md](docs/talos.md))。bun で型を確かめ、ページごとに束ねて縮めて exe に埋め込む(`web/web.targets`)                                                                                     |
| `agent/`         | エージェント(`mado-agent.exe`、Native AOT、Windows のサービス)。mado から届かない PC に入れ、mado へ外向きにつないで RDP を中継する(下の「エージェント」、[docs/agent.md](docs/agent.md))。中継は server の `Relay.cs` を使う                                                                                                                                                                                                                                                                                                                                         |
| `tray/`          | タスクトレイ(`mado-tray.exe`、Native AOT)。WinForms は AOT で使えないので `Shell_NotifyIcon` を直接呼ぶ。サインイン時に起動する                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| `installer/`     | MSI(WiX v5)。サービスの登録、`msquic.dll`、トレイの自動起動、ファイアウォール(TCP 80 / 443、UDP 443)、`C:\ProgramData\mado` の権限                                                                                                                                                                                                                                                                                                                                                                                                                                    |
| `Dockerfile`     | Linux のコンテナのイメージ(`ghcr.io/danything/mado`。下の「コンテナで動かす」)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                        |
| `tools/wt-e2e/`  | WebTransport とエージェントの試験。Linux のコンテナで mado・エージェント・xrdp を動かし、headless の Chromium でつなぐ(試験は `tests/e2e`)                                                                                                                                                                                                                                                                                                                                                                                                                            |
| `tools/amt-e2e/` | AMT の試験。Linux のコンテナで mado と偽の AMT を動かし、電源と SOL を試す。Talos のダッシュボードと電源の操作は、試験の側が立てる偽の Talos API(gRPC、mTLS)を読む(試験は `tests/e2e`)                                                                                                                                                                                                                                                                                                                                                                                |
| `tests/`         | 試験(MSTest)。`tests/` は server、`tests/web` は画面(Chromium)、`tests/e2e` は上の 2 つのコンテナの試験(Playwright for .NET)                                                                                                                                                                                                                                                                                                                                                                                                                                          |

RDP サーバーとの TLS は `SslStream`(SChannel)なので、RDP の自己署名証明書でもつながる(証明書はブラウザが確かめる)。TLS はブラウザ側も RDP 側も 1.2 以上だけを使う(WebTransport の QUIC は 1.3)。

## 使い方

1. `C:\ProgramData\mado\mado.json` に設定を書き、client secret を同じフォルダの `client-secret.txt` に置く
2. [リリース](https://github.com/danything/mado/releases)の `mado.msi` を入れる(`msiexec /i mado.msi`)。サービス `mado` が起動する

MSI を先に入れてもいい。設定が無いとサービスの起動に失敗するので、設定を置いてから `Restart-Service mado` する。
フォルダは MSI が作り、SYSTEM と Administrators だけが読める(client secret とセッションの鍵を置くため)。
更新は mado が自分でする(下の「自動更新」)。手で更新するときは新しい `mado.msi` を入れる。設定と証明書は残る。

```json
{
  "host": "md.example.com",
  "acme": { "email": "admin@example.com" },
  "oidc": {
    "issuer": "https://login.microsoftonline.com/<テナント ID>/v2.0",
    "client_id": "<アプリ登録のクライアント ID>",
    "client_secret_file": "client-secret.txt",
    "required_role": "admin"
  },
  "targets": [
    { "name": "この PC", "host": "127.0.0.1" },
    { "name": "書斎の PC", "host": "10.0.0.20", "port": 3389 },
    { "name": "サーバー(AMT)", "type": "amt", "host": "10.0.0.30" },
    {
      "name": "サーバー(Talos)",
      "type": "talos",
      "talosconfig": "talosconfig.dpapi",
      "node": "10.0.0.31"
    }
  ]
}
```

| 項目           | 内容                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| -------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `host`         | 外から開くホスト名。証明書と OIDC の戻り先に使う                                                                                                                                                                                                                                                                                                                                                                                                                                                                                           |
| `data_dir`     | 証明書、ACME のアカウント、セッションの鍵を置く場所。既定は設定ファイルと同じ場所の `data`                                                                                                                                                                                                                                                                                                                                                                                                                                                 |
| `acme.email`   | Let's Encrypt の連絡先。`acme.staging: true` で試験用の環境を使う                                                                                                                                                                                                                                                                                                                                                                                                                                                                          |
| `oidc`         | `issuer`、`client_id`、`client_secret`(または `client_secret_file`。1 行目を読む)。`required_role` を書くと、ID トークンの `roles` にその値が無いユーザーは入れない                                                                                                                                                                                                                                                                                                                                                                        |
| `targets`      | つなぐ先。`name`、`host`、`port`(既定 3389)。1 つだけで `mac` も無ければ一覧は出ない。省略するとこのマシン(127.0.0.1:3389)。`"type": "amt"` で Intel AMT の先(`tls`、`cert_sha256`。[docs/amt.md](docs/amt.md#設定))。`"type": "talos"` で Talos のダッシュボードの先(`talosconfig`、`node`。[docs/talos.md](docs/talos.md#設定))。`"type": "agent"` でエージェントを入れた PC(`key_sha256`。下の「エージェント」)。`mac` で Wake-on-LAN の「起動」を出し、`wake_via` でそれを送るエージェントを選ぶ([docs/ping-wol.md](docs/ping-wol.md)) |
| `listen`       | 待ち受け。既定は `{ "https": 443, "http": 80, "hostname": "::" }`(IPv4 も受ける)。MSI が開けるファイアウォールは TCP 80 / 443 と UDP 443 だけなので、port を変えたら自分で開ける                                                                                                                                                                                                                                                                                                                                                           |
| `status.port`  | ローカルからだけ使える状態の API(既定 8788、`0` で無効)。`GET /status` で版、外向きの origin、起動した時刻、接続数、証明書の残り日数、更新の有無を返す。`POST /update`(ヘッダー `x-mado: 1`)で更新をすぐ確認する。タスクトレイが使う                                                                                                                                                                                                                                                                                                       |
| `update`       | 自動更新。既定は `{ "enabled": true, "check_hours": 6, "repo": "danything/mado" }`                                                                                                                                                                                                                                                                                                                                                                                                                                                         |
| `tls`          | `"proxy"` は前に置いたリバースプロキシが https を受けるとき。ACME を使わず `listen.http` の http だけで待ち受け、外向きの origin は `https://<host>`(Cookie は Secure)。`"off"` は TLS も ACME も使わず http(localhost で試すとき用)                                                                                                                                                                                                                                                                                                       |
| `webtransport` | WebTransport の UDP の port。既定は `tls` が `acme` のとき https と同じ port(443)。`{ "port": 8443 }` で変え、`false` か port `0` で使わない。msquic が読めないときや UDP で待ち受けられないときは、ログに書いて WebSocket だけで動く                                                                                                                                                                                                                                                                                                      |
| `stun`         | エージェントの先の WebRTC に使う STUN。ブラウザとエージェントの両方に渡す。既定は `"stun:stun.cloudflare.com:3478"`。配列で複数、`""` か `[]` で使わない(同じ網の中の候補だけ)。TURN は使わない                                                                                                                                                                                                                                                                                                                                            |

IdP には戻り先として `https://<host>/callback` を登録する。Entra ID ならアプリロールを作ってユーザーに割り当て、その値を `required_role` に書く。
`/logout` は mado のセッションの Cookie を消すだけで、IdP からはログアウトしない。画面の「ログアウト」は、`/logout` に移る前に、その端末に保存したパスワードと鍵を消す([docs/amt.md](docs/amt.md#ユーザー名とパスワードの保存))。

ログは `C:\ProgramData\mado\logs\mado.log`。10 MB を超えると `.1` に移す。Linux では標準出力だけに書く。

## エージェント

mado から TCP で届かない PC(CGNAT の回線の先など)は、PC に `mado-agent` を入れる。受けの口は開けず、PC から mado の `/agent` に WebSocket を張りっぱなしにする。
ブラウザが先を選ぶと、まず WebRTC の DataChannel でエージェントと直接つなぐ(mado は offer と answer を回すだけ。設定の `stun`)。5 秒で開かなければ、mado が今の `/ws`・`/wt` の中継をエージェントへ回す。
どちらもエージェントが自分の `127.0.0.1` の RDP へつなぎ、画面からは RDP の先と同じに見える(診断の「中継:」に `WebRTC` か `WebTransport`・`WebSocket` と出る)。
エージェントがつながっていなければ「エージェントが mado につながっていない」と出る。仕組みは [docs/agent.md](docs/agent.md)。

1. [リリース](https://github.com/danything/mado/releases)の `mado-agent.zip` を展開し、管理者で動かす:
   `.\mado-agent.exe install --server https://md.example.com --name OD00`
2. 最後に出る行(`{ "name": "OD00", "type": "agent", "key_sha256": "…" }`)を mado.json の `targets` に足して、mado を起動し直す

サービス `mado-agent` ができ、`C:\ProgramData\mado-agent`(SYSTEM と Administrators だけが読める)に設定 `agent.json` と、DPAPI で保護した鍵を置く。RDP の port が 3389 でなければ `agent.json` に `"rdp_port"` を足して `Restart-Service mado-agent` する。

版を上げるときは、新しい zip の `.\mado-agent.exe install` を動かす。設定と鍵はそのまま使い、新しいほうが起動しなければ前のものに戻る。v0.25 までの MSI で入れたものも、これで置き換わる。
外すときは `mado-agent.exe uninstall`(設定と鍵は残る)。「インストールされているアプリ」には出ない。

鍵は SHA-256 だけを mado に書く。漏れたら `& "C:\Program Files\mado-agent\mado-agent.exe" keygen --force` で作り直し、`key_sha256` を替える。同じ名前で 2 本目がつながると古いほうを切る。
ログは `C:\ProgramData\mado-agent\logs\mado-agent.log`。
WebRTC には zip に入っている `datachannel.dll`([libdatachannel](https://github.com/paullouisageneau/libdatachannel)、MPL-2.0)を使う。読めなければログに書き、mado の中継だけで動く。

## コンテナで動かす

Linux のコンテナで、TLS を受けるリバースプロキシ(Kubernetes の Gateway など)の後ろに置ける。生存確認は `/healthz`(ログイン不要)を見る。イメージはリリースごとに
`ghcr.io/danything/mado:<タグ>`(linux/amd64、Native AOT、distroless(`mcr.microsoft.com/dotnet/runtime-deps:*-chiseled`)、利用者は uid 1654)。
出どころは `gh attestation verify oci://ghcr.io/danything/mado:<タグ> --repo danything/mado` で確かめられる。

- 設定は `/etc/mado/mado.json` を読む(ConfigMap を置く)。`"tls": "proxy"` と `"listen": { "http": 8080 }` にする。
  外向きの origin(OIDC の戻り先、Origin の確かめ)は `https://<host>` で、設定だけで決まる(`X-Forwarded-*` は見ない)
- `"webtransport": false` にする。UDP はリバースプロキシを通らないので、中継は WebSocket だけになる(イメージに msquic も入れていない)
- `data_dir` はセッションの鍵を置く書ける場所(`emptyDir` でよい。Pod が作り直されるとログインし直しになる)。ルートのファイルシステムは読み取りだけでよい
- client secret は `client_secret_file` に、Secret を置いた場所を書く
- Talos の先は `talosconfig` に Secret を置いた平文のファイルを書く(mado が Talos API を直接読むので、イメージに talosctl は入れていない。docs/talos.md)
- Wake-on-LAN は、コンテナからは LAN に届かない。同じ LAN の PC のエージェントに送らせる(`wake_via`。[docs/ping-wol.md](docs/ping-wol.md#wol))
- 自動更新はしない(Windows のサービスのときだけ)。版はイメージのタグで上げる。ログは標準出力
- 状態の API(`status.port`)は要らないので `0` にしてよい。生きているかは `GET /` で見る

## 画面

- 解像度は窓の大きさに合わせ、窓を変えると追従する。回線や端末が追いつかないときも解像度は変えず、サーバーが画質とコマ数を落とす
- 画面の転送方式は自動で選ぶ。GFX を使い、ブラウザが H.264 を復号できれば H.264 も使う。接続先が GFX に対応していなければ旧来のビットマップ / RemoteFX になる。途中で復号に失敗したら、一段下の方式でつなぎ直す
- 送る量を減らすため、壁紙、ウィンドウをドラッグ中の中身、メニューのアニメーション、テーマ、カーソルの影を切ってもらう。GFX を使えない相手では、RDP の一括圧縮(MPPC)も使う
- キーボードは OS の配列から JIS か US かを判定して接続先に伝える
- つなぐと全画面になり、Ctrl+W・Ctrl+T・Alt+Tab などのキーも接続先へ送る(Chromium)。全画面を抜けるには Esc を長押しする。切断すると全画面も抜ける。全画面を抜けている間に Ctrl+W などでタブを閉じそうになったら、ブラウザが確かめる
- つなぐ先ごとに、前に使った Windows のユーザー名を覚えておく。まだ使っていない先では、最後に使ったユーザー名を入れておく
- はじめてつなぐ先では、RDP サーバーの証明書(名前、有効期間、SHA-256)を見せて信頼するかを聞く。前と違う証明書なら警告して、既定ではつながない
- ツールバー: Ctrl+Alt+Del、Windows キー、診断、全画面、切断。診断は方式や負荷、直近のエラーを左下に出す。クリップボードはテキストだけ共有する

## タスクトレイ

`mado-tray.exe` はサインイン時に起動し、5 秒ごとに状態の API を見る。サービスが止まったときと戻ったときに通知を出す。
ツールチップには版、接続数、証明書の残り日数、新しい版の有無を出す。
右クリックのメニュー: 画面を開く、更新を確認、サービスを再起動(UAC)、ログを開く(UAC)、終了。
自動更新で `mado-tray.exe` が入れ替わると、トレイも起動し直す。トレイのログは `%LOCALAPPDATA%\mado\tray.log`。

## 自動更新

サービスは `update.check_hours` ごとに GitHub のリリースを確認し、新しい版があれば入れる。

- 入れる前に署名を確認する。リリースの `mado.msi.sig` は、CI が `mado <タグ> <MSI の SHA-256>` に ECDSA P-256 で付けた署名で、
  秘密鍵は GitHub の secret `MADO_SIGNING_KEY`、公開鍵は exe に入っている(`server/Updater.cs` の `PublicKey`)。
  タグも署名に含むので、古い版を最新と偽って入れさせることはできない。今より新しい版しか受け付けない
- 誰もつないでいないときに入れる。`msiexec` でメジャー アップグレードし、サービスを止めて入れ替え、起動し直す。
  MSI は `C:\ProgramData\mado\data\updates\`、ログは mado.log と同じ `logs` に `msi-<タグ>.log` として置く
- 署名の鍵を作り直したときは、新しい公開鍵を `PublicKey` に入れてリリースし、その版だけは手で入れる。古い mado は新しい鍵の署名を受け付けない
- 開いたままの画面は、裏から戻ったとき・回線が戻ったとき・5 分ごとにサーバーの版を聞き、変わっていれば読み直して新しいスクリプトにする(`web/stale.ts`)。
  つないでいる間と、パスワードを入れかけている間は読み直さず、下の版の表示に新しい版が出ていると書く

## 開発

要るのは .NET だけ(Bun はビルドが取ってきて使う。手で入れなくてよい)。

```sh
dotnet run --project tests/Mado.Tests.csproj   # テスト(MSTest)。server のビルドで画面も書き出す(型が合わなければ落ちる)
dotnet run --project tests/web/Mado.Web.Tests.csproj   # 画面の試験(web/**/*.test.ts)を Chromium で
dotnet run --project server/Mado.csproj -- --config mado.dev.json   # "tls": "off" なら http で試せる
dotnet run tray/make-icon.cs tray/mado.ico   # アイコンを作り直す
dotnet msbuild server/Mado.csproj -t:Lint     # bun lint と bun fmt --check。直すのは -t:Format
```

- 画面の HTML は mado が書く(`server/Slices/` の RazorSlices。.cshtml はビルドで C# になるので Native AOT で動く)。ページは `/`(つなぐ先の一覧)・`/rdp/<名前>`・`/amt/<名前>`・`/talos/<名前>`。
- 画面の動き(RDP と AMT のクライアント・パスワードの保存・証明書の確かめ・Talos の電源の 2 回押し)は TypeScript で、ページごとに `web/pages/` の入口を `<script type="module">` 1 つで読む。
  server のビルドのときに `bun check` で型を確かめ、`bun build --minify` で入口ごとに束ねて縮め(共有の部分は `chunk-<hash>.js`)、CSS も縮めて exe に埋め込む(`web/web.targets` の `CompileWeb`)。
  配るのは `/assets/` の下。xterm.js はページの import map で `vendor/` を指す。入口の名前に内容のハッシュが入らないので、`server/WebAssets.cs` は ETag で毎回確かめさせ(`no-cache`)、ビルドで縮めた Brotli と gzip を返す。共有の chunk はページが `modulepreload` で先に取らせる

  ページの移動は [htmx](https://htmx.org/) がサーバーの HTML に入れ替える(`hx-boost` を付けたつなぐ先のリンクと Talos の「閉じる」だけ。設定は `server/Slices/Layout.cshtml`)。ページのスクリプト(`web/pages/`)は `export default (signal) => {…}` で、`start.ts` が来るたびに呼び、離れると `signal` が中止になる。中止になったら、接続・キーとマウス・タイマー・全画面・入れかけのパスワードを、その場で全部片付ける(`await` の後は `signal.aborted` を見る)。開いているページのスクリプトの版(`HX-Version`)が古いときとログインが切れたときは、mado が `HX-Redirect` で開き直させる。ページは接続の状態や先の一覧が出るので `no-store`

- 画面の試験は `web/testing.ts`(`bun:test` と同じ形の小さな枠)で書き、`tests/web` が試験ごと書き出して Playwright の Chromium で開く。試験 1 つが MSTest の試験 1 つになる。
  初めて動かす前に Chromium を入れる: `pwsh tests/web/bin/Debug/net11.0/playwright.ps1 install chromium`(Linux で足りないライブラリも入れるなら `install --with-deps chromium`)。
  入れずに試すなら `MADO_BROWSER_CHANNEL=msedge` で入っている Edge を使う
- 書き方は bun fmt、lint は bun lint(どちらも Bun の既定。設定は `bunfig.toml` の整形しないものだけ)

リリースは `v1.2.3` の形のタグを push すると自動で行う(`git tag v1.2.3 && git push origin v1.2.3`)。版の数字はタグから取るので、csproj は書き換えない。main に入っているコミットに打ったタグだけを出す(`release.yml`)。

.NET が手元に無ければ、`mcr.microsoft.com/dotnet/sdk:11.0` のコンテナで同じことができる。
exe(Native AOT)と MSI は Windows でしか作れないので、CI(`windows-latest`)で作る。

### 外から取るもの

使っているものと、比べた候補の表は [docs/libraries.md](docs/libraries.md)。

ビルドと lint は、使う道具と画面が読むものをそのときに 1 回だけ取り、`web/web.targets` に書いた値と合うのを確かめてから使う(合わなければ展開する前に止まる)。
取ったものはリポジトリの直下の `obj/vendor/` に置き、確かめた印があれば 2 回目からは通信しない。

| もの                | 取る先                                    | 確かめる値                  | 使うところ                                               |
| ------------------- | ----------------------------------------- | --------------------------- | -------------------------------------------------------- |
| Bun                 | GitHub の `oven-sh/bun` のリリース        | リリースの `digest`(sha256) | 型・束ね・lint・整形(ビルドの道具だけ。exe には入らない) |
| xterm.js・addon-fit | npm の `@xterm/xterm`・`@xterm/addon-fit` | `dist.integrity`(sha512)    | SOL の端末(`vendor/`)                                    |
| Blades CSS          | npm の `@sveti/blades`                    | `dist.integrity`(sha512)    | 画面の土台の CSS(`vendor/blades.min.css`)                |
| htmx                | npm の `htmx.org`                         | `dist.integrity`(sha512)    | ページの移動(`vendor/htmx.min.js` と拡張 2 つ)           |

#### 版上げ

版は Renovate が上げ、同じ PR の中で `scripts/renovate-post-upgrade.mjs` が `web/web.targets` と `agent/libdatachannel.targets` のハッシュを新しい版の公式の値
(npm の `dist.integrity`、GitHub のリリースの `digest`)に書き換える(renovate.json の postUpgradeTasks。Renovate 側の許可は danything/gitops の
`deploy/renovate/renovate.yaml` の `RENOVATE_ALLOWED_COMMANDS`)。ビルドと lint はその値と取ったファイルを照らす。手で直すときも同じスクリプトを動かす(`node scripts/renovate-post-upgrade.mjs`)。
libdatachannel は CI で Windows の DataChannel を動かさないので自動ではマージしない(e2e を手元で通してから入れる)。

- 使うのは x64 と aarch64 の Linux・Windows・macOS(`bun-<os>-<arch>.zip`)

## ライセンス

AGPL-3.0。Blades CSS と xterm.js は MIT、htmx は 0BSD。エージェントの zip に入れる libdatachannel(`datachannel.dll`)は MPL-2.0(ソースは https://github.com/paullouisageneau/libdatachannel 、中の OpenSSL は Apache-2.0)。`web/amt/ider.ts` は Intel の UI Toolkit(Apache-2.0)を元にしている(出典はファイルの頭)。`server/talos/proto/` は siderolabs/talos の `api/` から使う分だけを写したもの(MPL-2.0。各ファイルの頭に元の場所)。
