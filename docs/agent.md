# エージェント(WebRTC で家の外の PC に入る)

**状態: 設計(まだ作っていない)。**

mado から TCP で届かない PC(CGNAT の回線の先など)に、受けの口を開けずに入る。
PC には小さなエージェントだけを入れる。ログインとつなぎ始めは mado(今は Z440 のクラスタの `md.doany.io`)がする。
RDP のバイトは、ブラウザとエージェントが WebRTC の DataChannel で直接やりとりする。

```
ブラウザ ──https: ログイン・offer/answer──> mado ──wss(エージェントが張りっぱなし)── エージェント(PC)
   └════════ WebRTC の DataChannel(P2P。通らなければ TURN)════════┘                └─TCP + TLS─> 127.0.0.1:3389
```

## なぜ

- 最初に使うのは OD00。2026-12 に厚木の CGNAT の回線に移り、mado から届かなくなった
- 受けの口を作る方法(Cloudflare Tunnel、Azure の VM の 2 つめの公開 IP)と比べ、PC の側で外へ張るだけで済み、公開 IP も要らない
- RDP の中身は今と同じく、ブラウザの TS(`web/rdp/`)が話す。運び方を WebSocket / WebTransport から DataChannel に替えるだけ

## 流れ

1. エージェントは起動すると mado の `/agent` に WebSocket を張る。鍵(下の「エージェントの鍵」)で名乗る。切れたら張り直す
2. ブラウザはいつもどおりログインし、種類 `agent` の先を選ぶ。`GET /api/rtc/<先>` で TURN の資格情報(`iceServers`)を受け、
   それで `RTCPeerConnection` を作って offer を作り、ICE の候補が揃うのを待つ(trickle にしない)
3. ブラウザは offer を `POST /api/rtc/<先>` に送る。mado は offer と TURN の資格情報をエージェントに渡す。
   どちらの口も、今の `/ws` と同じく Origin・ログイン・先の種類(`agent`)を確かめる(呼ぶたびに Cloudflare の API とエージェントの PeerConnection を使うため)
4. エージェントは answer を作り、候補が揃ってから mado に返す。mado はそれをブラウザへの応答で返す。15 秒で諦める
5. DataChannel `rdp`(順序あり・再送あり)が開いたら、ブラウザはそこに RDCleanPath の要求を送り、エージェントは今の `Relay.Run` と同じことをする。
   RDP に TCP でつなぎ、X.224、TLS、証明書を RDCleanPath の応答で返し、そのまま流す。
   トークンは使わない。DataChannel は DTLS の指紋で offer を作ったブラウザに結びつくので、エージェントは answer した PeerConnection ごとに `rdp` を 1 本だけ受け、proxy_auth は見ない

- エージェントがつなぐのは自分の `127.0.0.1:3389` だけ(設定で port だけ変えられる)。ブラウザからは宛先を選べない
- RDP サーバーの証明書は今と同じくブラウザが覚えて比べる(trust on first use)。mado かエージェントが乗っ取られても、覚えた証明書と違う相手には CredSSP を渡さない
- DataChannel は 1 つのメッセージを 16 KiB までに切って送る(ブラウザの間で確実に通る大きさ)。受け手は `ChunkStream` で溜める。
  送る側は `bufferedAmount` が閾値を超えたら low の通知を待つ(エージェントは `rtcSetBufferedAmountLowCallback`)。待たないと溜まり続け、ブラウザは channel を閉じる

## エージェントの鍵

- エージェントごとに 32 バイトのでたらめな鍵を作る。エージェントの側は DPAPI で保護して置く(talosconfig と同じ扱い。e2e の Linux では平文のファイル)
- mado の設定の先には SHA-256 だけを書く: `{ "name": "OD00", "type": "agent", "key_sha256": "…" }`
- 同じ名前で 2 本目が来たら、古いほうを切る。鍵が漏れたら設定の `key_sha256` を替える
- 漏れると、その先になりすまして offer を受けられる(本物は切られる)。証明書を覚えた後の先なら上の確認で止まるが、はじめての先では止まらない

## NAT を越える(TURN)

厚木も木更津も楽天の CGNAT で、外から使う回線もさまざまなので、P2P が通らない組み合わせがある。TURN を必ず渡す。

| 置き場所 | 費用 | よいところ | 困るところ |
| --- | --- | --- | --- |
| **Cloudflare Realtime の TURN(採る)** | Cloudflare から出る分が月 1,000 GB まで無料(SFU と共有)、超えた分 $0.05/GB | anycast で近い所に当たる。ブラウザは TURN over TLS の 443 も使えるので、UDP を止める網からも通る。置くものが無い | Cloudflare に頼る(DNS と同じ相手)。資格情報は mado が API で都度作る(鍵は mado の秘密) |
| coturn を Azure の中継 VM に置く | VM から出る分が 100 GB を超えたら $0.12/GB | 自分で持てる | VM の設定(cloud-init)を変えると VM の作り直し。443 は家へ流しているので別の port |
| coturn をクラスタに置き、VM で DNAT | 同上 + 家の回線を往復 | 同上 | 中継が木更津を回るので遅い。クラスタが落ちると TURN も止まる |
| LiveKit の TURN | 無料 | 既に動いている | LiveKit の部屋のためのもので、ほかの用途の資格情報を出せない |
| eturnal / Pion の TURN | coturn と同じ | coturn より小さい | 置き場所の問題は coturn と同じ |

TURN の資格情報は mado が Cloudflare の API(`POST https://rtc.live.cloudflare.com/v1/turn/keys/<key id>/credentials/generate-ice-servers`)で、
つなぐたびに 1 日の期限で作る。TURN の鍵の secret は mado の秘密に置く。ブラウザには返った `iceServers` をそのまま渡し、
エージェントには stun と `?transport=udp` の turn だけを渡す(libdatachannel の ICE の libjuice は TURN の TCP / TLS を扱えない)。
エージェントの側の回線は UDP が出られる前提にする(楽天の回線は出られる)。

## エージェントの WebRTC

ブラウザは自分の `RTCPeerConnection` を使う。エージェント(.NET 11 の Native AOT、Windows のサービス)が使う実装:

| 候補 | 言語 | スター | 最新(2026-12-12) | ライセンス | 合うか |
| --- | --- | --- | --- | --- | --- |
| **libdatachannel(採る)** | C++(C の API) | 2.8k | v0.25.0(2026-11-29) | MPL-2.0 | C の API を P/Invoke で呼べる(msquic と同じ形)。Windows の DLL がリリースにある。DataChannel だけ使える |
| SIPSorcery | C# | 2.0k | 10.0.22(NuGet) | BSD-3 に利用の制限の条項を足したもの | 条項が AGPL(追加の制限を禁じる)と両立しない |
| Pion | Go | 17k | v4.2.29(v5 は rc) | MIT | 一番使われている。エージェントだけ Go になり、mado の「.NET だけ」が崩れる |
| webrtc-rs | Rust | 5.2k | v0.21.3(2026-12-07) | Apache-2.0 | C の API が無く、包むのに Rust の層が要る |
| str0m | Rust | 0.7k | 0.26.0 | MIT | sans-IO で軽いが、同じく Rust の層が要る |

libdatachannel はリリースの `datachannel.dll`(x64 で 1 つ、約 7 MB)を MSI に入れる。版は Renovate が上げ、取るときは sha256 を確かめる(`web/web.targets` と同じ形)。

## 作るもの

| | |
| --- | --- |
| `server/` | 先の種類 `agent`、`/agent`(エージェントの WebSocket)、`GET` / `POST /api/rtc/<先>`、TURN の資格情報 |
| `agent/` | エージェント(Native AOT の exe)。`/agent` を張り、offer に答え、DataChannel を `Relay.Run` に渡す。server と共有するのは `Relay.Run`・`Splice`・`IRelayChannel` と `RdCleanPath.cs`、`Run` が受ける `Target` の record(`Relay.Serve` は QUIC の型に頼るので server に残す) |
| `installer/` | エージェントの MSI(サービス、libdatachannel の DLL、`C:\ProgramData\mado-agent` の権限)。更新は mado と同じ署名つきの自動更新 |
| `web/rdp/` | `openTransport` に DataChannel の道を足す(種類 `agent` の先ではこれだけ使う) |
| `tests/` | e2e: Linux のコンテナで mado・エージェント・xrdp を動かし、Chromium から DataChannel でつなぐ(TURN 無し、同じ網の host の候補で)。リリースに Linux の libdatachannel は無いので、e2e のイメージでソースから作る |

## しないこと

- 画面を動画にして送ること(RDP をそのまま運ぶ。描くのは今どおりブラウザ)
- エージェントから mado への中継(WebSocket で RDP を運ぶ予備の道)。TURN で足りる
- AMT・Talos の先をエージェントの向こうに置くこと(要るなら別に考える)
