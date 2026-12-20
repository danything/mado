# Talos のダッシュボード

Talos のノードを、つなぐ先の一覧に `"type": "talos"` の先として並べ、ノードの様子(ダッシュボード)を開ける。
mado が Talos API(gRPC、50000 番、mTLS)を直接読み、ダッシュボードの値(文は書いたもの)を WebSocket で送る。画面はそれを mado が書いたページの決まった所に入れるだけ(`talosctl` は使わない)。
SOL ではカーネルの文字しか見えないが、ダッシュボードなら CPU・メモリ・サービス・プロセス・ログが見られる。
鍵(talosconfig)は mado の側に置くので、AMT と違って画面で入れるものは無い。

```
ブラウザ ──wss /ws/talos(値を JSON で受け取るだけ)──> mado ──Talos API(gRPC over HTTP/2、mTLS、os:operator)──> ノード:50000
```

## 設定

```json
"targets": [
  { "name": "Z440(AMT)", "type": "amt", "host": "10.10.0.3" },
  {
    "name": "Z440(Talos)",
    "type": "talos",
    "talosconfig": "/secrets/talosconfig",
    "node": "10.0.0.2",
    "endpoints": ["10.0.0.2"]
  }
]
```

| 項目          | 内容                                                                                                                                                   |
| ------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `name`        | 一覧に出す名前。要る                                                                                                                                   |
| `type`        | `"talos"`                                                                                                                                              |
| `talosconfig` | talosconfig(下の「鍵の扱い」)。Windows では DPAPI で保護したもの、Linux では平文のファイル。相対なら mado.json の場所から。役割は `os:operator` にする |
| `node`        | 見るノード(talosctl の `--nodes` にあたる。頼みに gRPC のメタデータ `node` で付ける)。アドレスかホスト名                                               |
| `endpoints`   | Talos API の入口(`--endpoints`)。前から順につなぐ。既定は `[node]`                                                                                     |

`host`・`port`・`tls`・`cert_sha256` は書かない(行き先は `node` と `endpoints`)。値の形が違えば起動のときに止まる。
v0.18 までの `talosctl`(talosctl の場所)は読み飛ばし、起動のときに「使わなくなった」と知らせる(消してよい)。

### v0.13 の形から移す

v0.13 では AMT の先の中に `"talos": { … }` を書いていた。今の mado もこの形を読み、AMT の先とは別に「`<AMT の先の名前>` のダッシュボード」という talos の先を一覧に足す(起動のときに mado.log に「古い形」と書く)。
上の形に書き直すと、その名前は好きに付けられる。v0.13 までの mado は `"type": "talos"` を知らず、起動のときに止まる。mado.json を書き直すのは、mado を v0.14 以降に上げてからにする。

## 使い方

1. 一覧で種類が「Talos・ダッシュボード」の先を選ぶ。ユーザー名とパスワードの欄は消え、ボタンが「開く」になる
2. 「開く」を押すと、すぐ画面いっぱいにダッシュボードが出る。上の常に出ているバーに名前・種類・状態の文・「シャットダウン」「再起動」・「閉じる」
   - 上から、ホスト名(大きく)と Talos の版・稼働時間、CPU とメモリ(数字と主の色の線)・負荷・プロセスの数、サービス(困っているものが上。✕ は健康の確かめに落ちたか Failed、緑の点は健康)、CPU の多いプロセス 10 個、カーネルと machined のログ
   - 値は 2 秒ごとに入れ替わる。CPU とプロセスの CPU は前の回との差(プロセスは 1 コアで 100%)。ログはいちばん下を見ていれば付いていく(500 行まで)
   - ノードに届かなくなったら(止まった・再起動の途中など)、最後に読めた値を薄く残し、バーに理由を出す。mado は 5 秒ごとに読み直し、読めたら戻る(開き直さなくてよい)
3. ページは `/talos/<名前>`。「閉じる」は一覧(`/`)へのリンク。mado が閉じたとき(鍵が読めない・開きすぎなど)はバーに理由と「もう一度開く」(ページの読み直し)が出る(焦点を置くので Enter でも開き直せる)
4. 「シャットダウン」「再起動」は Talos に止める準備(cordon・drain・サービスの停止)をさせてから電源を切る・再起動する(Talos API の `Shutdown` / `Reboot`。`talosctl shutdown` / `reboot --wait=false` と同じ)。AMT の強制電源オフ・強制再起動と違い、ノードの中を壊さない
   - AMT の電源のボタンと同じく 2 回押しで確定する。1 回目で文が「もう一度押すと再起動」に変わり(赤い字)、3 秒以内にもう一度押すと頼む。押さなければ戻る。ダブルクリック(0.4 秒以内)とキーの押しっぱなしは 2 回目とみなさない(`web/two-press.ts`。AMT と共通)
   - 結果はバーの状態の文に出る(「再起動を受け付けました」、失敗ならその理由。鍵に権限が無ければ talosconfig を作り直すよう出す)。止まり始めるとダッシュボードは薄くなり、戻ってくれば元に戻る
5. talosconfig の証明書の期限が 14 日を切ると、バーに「Talos の証明書はあと N 日で切れます」と出る(切れたら「期限が切れています」)

## しくみ

- `/ws/talos` の WebSocket。`/ws/amt` と同じく、Origin とログイン(Cookie)を確かめ、最初のテキストのメッセージ `{"token": "…"}` の `token` が `/api/token` の使い捨てのトークン(60 秒、1 度だけ、同じログインのもの)のときだけ続ける。
  トークンの中の先が talos の先のときだけ読む(RDP や AMT の先のトークンでは読まない)。ブラウザはこのほかに何も送れず、読む先と鍵は mado.json だけで決まる
- mado が流すのは値だけの JSON(`server/Slices/Pages.cs` の `DashMessage`)で、`stat`・`log`・`note` のどれか 1 つが入る: 中身(2 秒ごと)、ログの行(100 ms ごとにまとめる。つなぎ直したら `reset`)、バーの文(読めない理由・期限の知らせ・閉じる理由)。文も数の書き方も mado が決める(`server/TalosText.cs`)。画面(`web/pages/talos.ts`)は HTML を読まず、`Talos.cshtml` の `data-text`(字)・`data-set`(属性)・`data-meter`(メーターの線。前の長さから CSS の animation で動く)と、`data-list` の `<template>` の写しに値を入れるだけ
- 読むのは MachineService の `Version`・`Hostname`・`Memory`・`SystemStat`・`LoadAvg`・`Processes`・`ServiceList`(2 秒ごと、同じ HTTP/2 の接続に並べて)と、`Dmesg`(follow)・`Logs`(machined、follow、200 行遡る)。`talosctl dashboard` の Summary と Monitor にあたる。ネットワークの設定を変える画面は無い
- 同時に開くのは 4 つまで。開いている間は接続として数え、その間は自動更新しない
- 電源の操作は `POST /api/talos/<名前>/shutdown` と `/reboot`。WS-Man の中継と同じく、Origin(別のサイトのページからの POST を受けない)とログイン(Cookie)を確かめ、talos の先だけを受ける。操作の名前はこの 2 つのほかは 404。
  頼むのはいつも `Shutdown{force: false}` / `Reboot{mode: DEFAULT}`(止める準備をする)で、ブラウザは中身を選べない。Talos が受け付けたら返る(止まり終わるのは待たない)。
  同時には 1 つだけ(ほかが動いていれば 409)、60 秒で返らなければ失敗にする。誰がどの先に頼んだかと結果をログに残す
- 開け閉めと失敗の理由はログに残す。talosconfig の中身と証明書は、画面にもログにも出さない

### Talos API の話し方(`server/TalosApi.cs`・`server/TalosTls.cs`)

- gRPC は HTTP/2 の POST で、本文は「圧縮の印 1 バイト + 長さ 4 バイト + protobuf」、結果は trailers の `grpc-status`。HTTP/2 は .NET の `SocketsHttpHandler` に任せ(TLS は ConnectCallback で済ませ、h2c の事前の取り決めで話す)、protobuf は使う型だけを手で読み書きする。依存のパッケージは足していない
- メッセージの形は `server/talos/proto/`(siderolabs/talos v1.15.0-rc.0 の `api/` から、使う RPC とフィールドだけを残した写し。**MPL-2.0**。各ファイルの頭にその旨と元の場所)。mado はこれをコンパイルせず、使う番号を `TalosProto.Fields` に書き、試験(`tests/TalosApiTests.cs`)が .proto と突き合わせる。使うものを足すときは、元の .proto から写してから番号を書く
- mTLS: Talos 1.15 より前に作ったクラスタの鍵は **Ed25519** で、.NET の `SslStream` は Ed25519 の鍵を扱えない(.NET 11 でも `X509Certificate2` に付けられない。dotnet/runtime#63174)。そこで Linux では OpenSSL(libssl。.NET 自身も Linux の TLS に使っていて、chiseled のイメージにも入っている)を `LibraryImport` で直接呼び、メモリの BIO で非同期の流れにする。
  Windows では `SslStream`(SChannel)で、ECDSA(Talos 1.15 からの形)と RSA の鍵だけ扱える。Ed25519 の鍵なら `key not supported` で閉じる
- 信じるのは talosconfig の `ca` だけ(OS の信じる CA は使わない)。相手の証明書のアドレス(IP の SAN)か名前も確かめる。TLS 1.2 以上、ALPN は `h2`
- 鍵は TLS の道具(OpenSSL の `SSL_CTX`、Windows は `X509Certificate2`)にだけ残し、読んだ talosconfig と鍵は文字列にせず、使ったら 0 で消す。開くたびにファイルを読むので、作り直しても mado の再起動は要らない

## 鍵の扱い

### 役割は os:operator

talosconfig は Talos の `os:operator` の役割で作る(`talosctl config new --roles os:operator --crt-ttl 2160h`、90 日)。
ダッシュボードに要るのは読むこと(`os:reader`)だけだが、バーの「シャットダウン」「再起動」には `os:operator` が要る。

- `os:operator` で足されるのは、Talos の文書(RBAC)の言うところで、ノードの再起動・シャットダウン、etcd のバックアップと警報の扱いなど。ノードの設定(machine config)の書き換え、リセット、アップグレードは `os:admin` が要り、mado が乗っ取られてもできない
- **etcd のスナップショットも取れる**。Kubernetes の Secret は Talos の secretbox で暗号化して etcd に入っていて、その鍵はマシンの設定の秘密の部分(`os:operator` では読めない)にあるので、スナップショットからそのままは読めない。ただし ConfigMap などほかのリソースは平文で読める。鍵が漏れたときの影響は `os:reader` より大きい
- それでも `os:operator` にするのは、AMT で既に強制電源オフ・強制再起動ができ(OS を止めずに切るので、etcd やディスクを壊すおそれがある)、Talos に止める準備をさせてから止める道を足すほうが、普段の操作が安全側になるから。決めたことは gitops の `docs/decisions.md`
- `os:reader` の鍵のままでもダッシュボードは使えるが、電源の操作は Talos に断られる(PermissionDenied。画面は talosconfig を作り直すよう出す)

### Linux(コンテナ)では Secret のファイル

コンテナでは talosconfig を平文のファイルとして渡す。Kubernetes の Secret をボリュームで読み取りだけに置き(Secret のボリュームは tmpfs で、ノードのディスクには書かれない)、
その場所を `talosconfig` に書く。読めるのは mado のコンテナ(uid 1654)だけにする(`defaultMode` と `fsGroup`)。中にシェルは無い。

### Windows では DPAPI(LocalMachine)で保護して置く

talosconfig は Windows の DPAPI で保護した形(`talosconfig.dpapi`)で `C:\ProgramData\mado\` に置く。

- 保護の範囲は **LocalMachine**(サービスは LocalSystem で動くので)。LocalMachine はその PC のどのアカウントでも開けるので、**誰が読めるかはファイルの ACL で絞る**(`C:\ProgramData\mado` は SYSTEM と Administrators だけ)
- DPAPI が守るのは、ファイルだけが外に出たとき(バックアップや、ディスクを別の PC で読まれたとき)。その PC の管理者からは守れない
- mado は復号した talosconfig をディスクに書かない(v0.18 までは talosctl に名前付きパイプで渡していた)。ただし SChannel は保存していない鍵をクライアント証明書に使えないので、つないでいる間は鍵だけ Windows のキーコンテナ(CNG)に置き、閉じるときに消す。mado が落ちると残ることがある
- Windows の mado は Ed25519 の鍵を扱えない(上の「Talos API の話し方」)。Talos 1.15 より前に作ったクラスタでは、Linux のコンテナの mado を使う

## 期限が切れたとき・切れそうなとき

証明書は 90 日で切れる(切れると Talos が鍵を受け付けず、画面に理由が出る)。
14 日を切るとバーに出る。管理者の talosconfig で `talosctl config new --roles os:operator --crt-ttl 2160h` して作り直し、
コンテナなら Secret を入れ替え、Windows なら DPAPI で保護して置き直す。mado の再起動は要らない(開くたびにファイルを読む)。
作者の環境(Kubernetes)での手順は gitops の `deploy/mado/README.md`。
古い証明書は期限まで有効のまま(Talos のクライアント証明書は取り消せない)。漏れたときは Talos の CA ごと作り直すことになるので、`os:operator`(設定は変えられない)にとどめ、期限を短くしている。

## 試験

- `dotnet run --project tests/Mado.Tests.csproj`
  - `tests/TalosTests.cs`: 設定の読み込みと間違い(古い `talosctl` は知らせるだけ)、証明書の期限(使う context の crt)、ダッシュボードの中身(CPU とプロセスの割合は前の回との差、一部だけ読めないとき・全部読めないとき)、ログの行の切り方、失敗の理由、
    `/ws/talos` の中継(偽の Talos API で、トークンと先の種類、中身とログの値が流れること(Talos から来た字はそのまま字として)、読めない間の理由と薄くすること、閉じたら止まること、同時の数)、電源の操作(Shutdown / Reboot を頼む、PermissionDenied の理由)。Windows では DPAPI も
  - `tests/TalosApiTests.cs`: 使う番号が `server/talos/proto/` と同じこと、手で書いたバイトを読めること、偽の gRPC のサーバー(Kestrel の HTTP/2)と話して返事を型にすること・ログの流れ・`grpc-status` の失敗・届かないとき、
    mTLS(Kestrel の https を相手に、Linux は OpenSSL、Windows は SslStream で。知らない CA とアドレスの違う証明書にはつながない)、Linux では openssl のコマンドで作った Ed25519 の鍵で OpenSSL どうしの mTLS(20 万バイトを同時に読み書き)、talosconfig から鍵を読むこと
  - `tests/PageTests.cs`: ページの HTML(名前は HTML として読ませない)、ダッシュボードの値の書き方、閉じた理由と読めない理由の文、期限の知らせ、電源の操作の結果の文、数の書き方、サービスの並べ方
- e2e(`tests/e2e/AmtTests.cs`、[amt.md](amt.md#試験)): Linux のコンテナの mado に talos の先を並べ、試験の側が偽の Talos API(Kestrel の https と HTTP/2、ECDSA P-384 の鍵、クライアント証明書を確かめる)を立てる。
  `Api` は `/ws/talos` が talos の先のトークンだけを受け、mado が OpenSSL の mTLS で偽の Talos API を読んで中身とログを JSON で流すこと、`Ui` は headless の Chromium で一覧から talos の先のページに移り(欄もボタンも無く、すぐ開く)、ダッシュボードにホスト名・サービス(困っているものが上)・CPU・ログが出ること、鍵の無い先(`z440-talos-nokey`)では閉じた理由と「もう一度開く」(焦点、Enter で開き直す)が出ることを確かめる。
  電源の操作は、`Api` が API の確かめ(Origin・ログイン・先の種類・操作の名前)と偽の Talos API が Reboot を受けることを、`Ui` がバーの 2 回押し(1 回目で文が変わり赤い字、3 秒で戻る、キーボードで 2 回押すと `POST /api/talos/<名前>/reboot` を 1 度だけ送り、結果がバーに出る)を見る
- 本物のノードには、この版ではつないで確かめていない(手元から 10.0.0.2:50000 に届かず、鍵も手元に無いため)。gitops で入れ替えたあとに確かめる
