# AMT を中から扱う(エージェント経由)

**状態: 設計。** [amt.md](amt.md) の今の道(外から)に、その機械の中のエージェントを通る道(中から)を足す。

- 外から AMT のポートに届かない機械(別の網・CGNAT の先)の AMT を、OS が動いている間は扱える
- mado が動いている機械の AMT も、その機械のエージェントがこの mado につないでいれば扱える(自分の OS からは自分の AMT に届かない。下の「担当」)

```
外から  ブラウザ ─> mado ──LAN: 16992 / 16994(TLS は 16993 / 16995)──> AMT
中から  ブラウザ ─> mado <──wss /agent/relay/<id>── mado-agent(その機械の中。エージェントが張る)──> ME の WS-Man(16992)
                                                       Windows: LMS の 127.0.0.1:16992
                                                       Linux:   /dev/mei* の上の APF(エージェントが話す)
```

## 2 つの道でできること

|            | 外から                                     | 中から                                                                                |
| ---------- | ------------------------------------------ | ------------------------------------------------------------------------------------- |
| 使えるとき | AMT に LAN で届く。OS が止まっていてもよい | その機械の OS とエージェントが動いていて、mado につながっている                       |
| WS-Man     | すべて                                     | すべて(同じ Digest の利用者。電源オンは意味が無く、電源を切ると道も消える)            |
| SOL・IDE-R | できる                                     | できない(ME が中に出すのは 16992 か 16993 と 623 か 664 だけで、16994 / 16995 は無い) |
| 認証       | Digest(ブラウザが計算。今と同じ)           | 同じ。利用者の AccessPermission がネットワークだけなら中からは断られる                |

中からの URL は `http://localhost:16992/wsman` に決まり、`tls`・`cert_sha256` は外からの道だけに効く。

## 設定

AMT の先に 2 つ足す。`host` は外から届かない機械では書かない。

```json
{
  "name": "Z440(AMT)",
  "type": "amt",
  "host": "10.0.0.3",
  "machine": "main",
  "key_sha256": "…"
}
```

| 項目         | 内容                                                                                                                                                                 |
| ------------ | -------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `machine`    | AMT が載っている機械の名前。中のエージェントはこの名前で名乗る。mado が同じ機械で動いているかもこれで見る(`MADO_MACHINE` と比べるときだけ大文字と小文字を区別しない) |
| `key_sha256` | 中のエージェントの鍵の SHA-256。同じ名前の `type: "agent"` の先があれば書かない(その鍵を使う。両方に書けば設定の誤り)                                                |
| `host`       | 外からの道。無ければ中からだけで、`machine` と鍵が要る                                                                                                               |

mado は自分の機械の名前を環境変数 `MADO_MACHINE`(無ければ OS のホスト名)から取る。Kubernetes では `spec.nodeName` を入れる。
エージェントに `--name` を足す(agent.json の `name` より先に使う)。

## 担当(どちらの道を使うか)

`host` があり `machine` が自分の機械でなければ外から。ほかは中からで、`machine` のエージェントが `amt` の印(下)を付けてつながっていなければ WS-Man を 503 で断る(画面はその文を出す)。
道は設定と `MADO_MACHINE` で決まり(エージェントがつながっているかでは変えない)、画面は `data-inside` で受け取る。

画面は使う道をバーに出し、中からのときは「SOL に接続」「ISO から起動」と、電源を切る操作(切ると道が消え、入れ直せない)を出さず、開いても有効にしても SOL にはつながない(`/ws/amt` も断る)。「SOL・IDE-R を有効にする」は WS-Man なので中からでも使える。
同じ AMT を 2 つの mado が扱ってもよい(SOL は AMT が 1 本に絞る)。

| 機械と mado                                     | Z440 の AMT                                                 |
| ----------------------------------------------- | ----------------------------------------------------------- |
| 今: Z440 のクラスタの mado(`MADO_MACHINE=main`) | 中から(状態・再起動・SOL・IDE-R の有効化)                   |
| OD00 に mado を入れたら                         | 外から(電源・BIOS・SOL・IDE-R)。届くのは厚木の LAN からだけ |

## 中からの道

mado とエージェント(`server/AgentProtocol.cs`):

- エージェントは `/agent` を張るときの `X-Mado-Agent-Features` に `amt`(この版は中継できる)を足す。ME に届くかは中継のたびに見て、届かなければ中継の WebSocket を理由つきで閉じる。mado は中継を読むときにその理由を例外にし、WS-Man の 502 の文に出す
- mado は WS-Man の HTTP の接続を 1 本張るたびに `{"amt":"<id>"}` を送る。エージェントは今の RDP の中継と同じく `/agent/relay/<id>` を張り、ME の 16992 とのあいだでバイトをそのまま流す。宛先はエージェントが決め、mado からは選べない
- mado の側は、中継の WebSocket だけを返す口を `AgentHub` に足し(今の `Divert` は RDCleanPath を送る)、`AmtWsman` の `ConnectCallback` でストリームにして渡す。中からは先ごとに同時に 1 本(エージェントは LME に 1 本ずつつなぐ)。待つのは `RelayWait` の 10 秒だけ

エージェントと ME(Linux):

- /dev/mei0〜3 を順に開き、LME のクライアント(`6733a4db-0476-4e7b-b3af-bcfc29bee7a7`)につなぎ、APF(SSH の port forwarding を元にした Intel の形)を話す。
  手順は rpc-go と同じ(`tcpip-forward` が出揃うか ME が黙るまで待ってから `forwarded-tcpip` を 1 つ開く)。ME から開くチャンネルは断る。
  ME はチャンネルを閉じると APF の session を捨てる(rpc-go の注記)ので、中継 1 本ごとに APF からやり直す
- 形は Intel の [rpc-go](https://github.com/device-management-toolkit/rpc-go) の `internal/lm`・`pkg/heci`、[go-wsman-messages](https://github.com/device-management-toolkit/go-wsman-messages) の `pkg/apf` と [LMS](https://github.com/intel/lms) の `UNS/PortForwardingService` に合わせて自分で書く(どれも Apache-2.0。写さない)
- 先に 127.0.0.1:16992(LMS)に TCP でつなぎ、断られたら /dev/mei\* を使う(Windows は LMS だけ)
- ローカルの TLS を強制した AMT(16993 しか出さない)は扱わない。つなげなければ理由を返す

### ME への道の比べ(Linux、2026-12-20)

| 候補                                                          | 星  | 最新のリリース        | ライセンス | 大きさ・依存                                                                  | 結論                                                             |
| ------------------------------------------------------------- | --- | --------------------- | ---------- | ----------------------------------------------------------------------------- | ---------------------------------------------------------------- |
| **自作(エージェントで APF を話す)**                           | -   | -                     | AGPL       | ioctl 1 つと APF の 10 種ほどのメッセージ。依存なし                           | 採る。Windows と同じ「127.0.0.1:16992 のバイト」を出すだけで済む |
| [intel/lms](https://github.com/intel/lms)                     | 40  | v2625.0.0.0(2026-06)  | Apache-2.0 | C++。ACE・glib・libcurl・xerces・libnl・libxml2。イメージは自分で作る         | distroless にならず、使うのは port forwarding の一部だけ         |
| [rpc-go](https://github.com/device-management-toolkit/rpc-go) | 27  | v3.1.4(2026-12)       | Apache-2.0 | Go。ライブラリ(librpc.so)は CLI と同じ入口だけで、待ち受けも中継の API も無い | 有効化の道具。中継には使えない                                   |
| [MeshAgent](https://github.com/Ylianst/MeshAgent)(amt-lme)    | 422 | legacy-1.2.6(2026-10) | Apache-2.0 | JS。MeshAgent の JS の実行環境の上でだけ動く                                  | 切り出せない                                                     |
| [metee](https://github.com/intel/metee)                       | 29  | 6.2.6(2026-09)        | Apache-2.0 | C。MEI につなぐだけ(APF は無い)                                               | ioctl 1 つのために足すほどでない                                 |

## Talos(Z440)

- mei_me は schematic の拡張 `mei`(Arc の HuC のために入れてある)が読み込む。Talos の設定は変えない
- Arc の GSC にも MEI ができるので、mei0 がどちらかは決まらない。[generic-device-plugin](https://github.com/squat/generic-device-plugin) の 1 つの group に /dev/mei0〜3 を並べ(どれも `optional: true`)、まとめて渡す。
  エージェントの Pod は特権もホストの網も使わず、`devic.es/mei: 1` を求めるだけ。プラグインはノードの /dev を hostPath で見るので、専用の namespace(PSA は privileged を明示)に置く
- /dev/mei\* は root の 0600(devtmpfs の既定。Z440 で確かめる)なので uid 0 で動かし、capabilities は全部落とす(読み取りだけのルート)。mado の namespace は PSA が restricted なので、別の namespace `mado-agent`(baseline を明示)に置く。網は CiliumNetworkPolicy で DNS とノード(`toEntities: host`。Gateway は hostNetwork)の 443 だけ
- エージェントは mado と同じイメージ(`/app/mado-agent` を足す)を DaemonSet で動かす。名前は `--name $(NODE_NAME)`、agent.json は ConfigMap、鍵は Secret(ノードで共通)。
  つなぐ先は `https://md.doany.io`(AdGuard の書き換えでノードの Gateway に直に入る。外の回線は通らない)
- 有効化(プロビジョニング)は要らない(Z440 は MEBx で済んでいる)。済んでいない機械は rpc-go を手で一度動かす。mado には入れない

| /dev/mei\* の渡し方                                                                                 | 星   | 最新のリリース   | ライセンス | 結論                                                                       |
| --------------------------------------------------------------------------------------------------- | ---- | ---------------- | ---------- | -------------------------------------------------------------------------- |
| **[generic-device-plugin](https://github.com/squat/generic-device-plugin)**                         | 423  | 0.3.0(2026-12)   | Apache-2.0 | 採る。パスを書くだけ。プラグインは hostPath を使う DaemonSet(特権ではない) |
| [smarter-device-manager](https://github.com/smarter-project/smarter-device-manager)                 | 55   | 0.0.10(2025-03)  | Apache-2.0 | 1 年半止まっている                                                         |
| [Akri](https://github.com/project-akri/akri)                                                        | 1.3k | v0.14.0(2026-09) | Apache-2.0 | 網の機器を見つける仕組みが主で、ノードの 1 つの device には重い            |
| [intel-device-plugins-for-kubernetes](https://github.com/intel/intel-device-plugins-for-kubernetes) | 152  | v0.37.3(2026-12) | Apache-2.0 | GPU・QAT など。MEI のプラグインは無い                                      |
| エージェントを特権で動かす                                                                          | -    | -                | -          | ホストの全部の device とカーネルに触れる。採らない                         |

## セキュリティ

- 中からの WS-Man を叩けるのは今と同じ: mado のログイン(`required_role`)・Origin、その上で AMT の Digest。中から専用の口は足さない
- エージェントがつなぐのは自分の 127.0.0.1:16992(LMS)か ME だけ(Pod の外では、同じ機械の利用者が先に 16992 で待てるので、その利用者を信頼する前提)
- /dev/mei\* を開けるのは root と同じ重さ(PTHI で OS 用の管理者の資格が取れ、AMT のパスワード無しで中から WS-Man を通せる。CCM なら AMT を外せる)。エージェントの Pod に `exec` できる人を絞る
- エージェントの鍵が漏れると、その名前で中からの道を受けられる(偽の AMT を見せられる。本物の AMT に LAN で届く相手なら、通った要求の本文も差し替えられる。Digest は本文を守らない)。パスワードはそのままは漏れないが、Digest(MD5)の応答から総当たりはできるので、AMT のパスワードは長くする。鍵はノードで共通なので、どのノードのエージェントもほかのノードを名乗れる

## 試験

- 単体: `amt` の印、`{"amt":"<id>"}` の中継、宛先を選べないこと、つながっていないときの理由。APF(`agent/Apf.cs` を tests から Compile Include)は偽の ME(メモリの上で APF を話す)と、手順(rpc-go と同じ)・窓の調整・ME からの切断
- 担当の選び方: `machine` と `MADO_MACHINE`、`host` の有無、エージェントの有無の組み合わせ
- e2e: amt-e2e で、エージェントを試験(偽の AMT が 16992 で待つ)と同じコンテナで動かし、その 127.0.0.1:16992 を LMS の位置にする。エージェントは https にしかつながないので、そのコンテナの socat が自前の CA の TLS を受けて mado の http へ流す。mado から外の道を切った先(`host` 無し)で、本物の `web/amt` のクライアントが電源の状態を読み、SOL のボタンが出ないことを見る
- 本物の Z440 では、エージェントの Pod が /dev/mei\* を開けることと、読むこと(電源の状態)だけを確かめる。書き込む操作はしない

## しないこと

- 設定を変える画面(今回は道だけ。今は「SOL・IDE-R を有効にする」だけで、変えたい設定が決まってから足す)
- 2 台目のクラスタの変更(mado を移す仕組み・ほかのノードの AMT への出口・MEI の無いノードの除外・ノードごとの鍵)。2 台目の設計で
- mado どうしの話し合い(生死の確かめ・担当の受け渡し)。どの mado を開くかは人が選ぶ
