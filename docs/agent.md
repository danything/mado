# エージェント(WebRTC で家の外の PC に入る)

**状態: WebRTC(2 段目)まで作った。エージェントの自動更新はまだ。**

mado から TCP で届かない PC(CGNAT の回線の先など)に、受けの口を開けずに入る。
PC には小さなエージェントだけを入れる。ログインとつなぎ始めは mado(今は Z440 のクラスタの `md.doany.io`)がする。
RDP のバイトは、ブラウザとエージェントが WebRTC の DataChannel で直接やりとりする。直接つながらなければ mado が中継する。

```
ブラウザ ──https: ログイン・offer/answer──> mado ──wss(エージェントが張りっぱなし)── エージェント(PC)
   ├════════ WebRTC の DataChannel(P2P)══════════════════════════════════════┤    └─TCP + TLS─> 127.0.0.1:3389
   └──wt / ws(今の中継の道)──> mado ──wss(中継のたびに張る)─────────────────┘
```

## なぜ

- 最初に使うのは OD00。2026-12 に厚木の CGNAT の回線に移り、mado から届かなくなった
- 受けの口を作る方法(Cloudflare Tunnel、Azure の VM の 2 つめの公開 IP)と比べ、PC の側で外へ張るだけで済み、公開 IP も要らない
- RDP の中身は今と同じく、ブラウザの TS(`web/rdp/`)が話す。運び方に DataChannel と「mado の先のエージェント」を足すだけ

## 流れ

1. エージェントは起動すると mado の `/agent` に WebSocket を張る。鍵(下の「エージェントの鍵」)で名乗る。切れたら張り直す。
   30 秒ごとに ping を送る(`md.doany.io` は Cloudflare を通るので、黙った WebSocket は 100 秒で切られる)
2. ブラウザはいつもどおりログインし、種類 `agent` の先を選ぶ。設定の STUN(既定 `stun:stun.cloudflare.com:3478`。アカウントは要らず、RDP のバイトは通らない)で
   `RTCPeerConnection` を作って offer を作り、ICE の候補が揃うのを待つ(trickle にしない)
3. ブラウザは offer を `POST /api/rtc/<先>` に送る。mado は今の `/ws` と同じく Origin・ログイン・先の種類(`agent`)を確かめ、offer と設定の STUN をエージェントに渡す(エージェントも CGNAT の内側なので、自分の外の住所の候補が要る)
   mado は offer の候補のうち loopback・link-local・multicast・未指定の住所を落とし、20 までにする(エージェントの PC の中や同じリンクへ ICE の確かめを打たせない。家の網の住所は、同じ網からつなぐときに要るので残す)。
   offer と answer は `/agent` の同じ WebSocket で `{"rtc":{"id","sdp","stun"}}` と `{"answer":{"id","sdp"}}`(作れなければ `"error"`)。answer の id は offer を送ったエージェントからのものだけ受ける。
   エージェントは `/agent` を張るときに `X-Mado-Agent-Features: rtc` を付ける(libdatachannel を読めたときだけ)。無ければ mado は offer を送らずに 501 を返し、ブラウザはすぐ中継に移る
4. エージェントは answer を作り、候補が揃ってから mado に返す。mado はそれをブラウザへの応答で返す。15 秒で諦める(候補を集めるのはどちらも 5 秒で切り、揃わなくても集まった分で送る。エージェントは STUN の候補が来たら 0.3 秒後に送る)
5. DataChannel `rdp`(順序あり・再送あり)が開いたら、ブラウザはそこに RDCleanPath の要求を送り、エージェントは今の `Relay.Run` と同じことをする。
   RDP に TCP でつなぎ、X.224、TLS、証明書を RDCleanPath の応答で返し、そのまま流す。
   DataChannel は DTLS の指紋で offer を作ったブラウザに結びつくので、エージェントは answer した PeerConnection ごとに `rdp` を 1 本だけ受け、proxy_auth は見ない
6. **answer から 5 秒で DataChannel が開かなければ、mado の中継に切り替える**(下の「mado の中継」)。3〜4 で失敗したときも同じ。トークンは WebRTC では使わないので、取り直さずに中継に使う

- エージェントがつなぐのは自分の `127.0.0.1:3389` だけ(設定で port だけ変えられる)。ブラウザからは宛先を選べない
- RDP サーバーの証明書は今と同じくブラウザが覚えて比べる(trust on first use)。mado かエージェントが乗っ取られても、覚えた証明書と違う相手には CredSSP を渡さない
- DataChannel は 1 つのメッセージを 16 KiB までに切って送る(ブラウザの間で確実に通る大きさ)。受け手は `ChunkStream` で溜める。
  送る側は `bufferedAmount` が閾値を超えたら low の通知を待つ(エージェントは `rtcSetBufferedAmountLowCallback`)。待たないと溜まり続け、ブラウザは channel を閉じる。閾値は 1 MiB、low は 256 KiB

## mado の中継

厚木も木更津も楽天の CGNAT で、外から使う回線もさまざまなので、P2P が通らない組み合わせがある。そのときは mado が中継する。

1. ブラウザは今の RDP の先と同じく `/api/token` でトークンを取り、`/wt` か `/ws` を開いて RDCleanPath の要求を送る(proxy_auth はトークン)
2. mado は今どおりトークンを確かめる。先の種類が `agent` なら、RDP に TCP でつなぐ代わりに、`/agent` でエージェントに中継の id を送る
3. エージェントは `/agent/relay/<id>` に WebSocket をもう 1 本張る(鍵で名乗る。id は 1 度だけ、10 秒で切れる)。エージェントがいなければ 503、来なければ 504 を RDCleanPath で返す
4. mado は受けた RDCleanPath の要求をそのままエージェントに送り、あとは両側をつなぐ。エージェントは 5 と同じく `Relay.Run` をする

| 中継の置き場所                   | 費用                                                            | よいところ                                                                                        | 困るところ                                                                            |
| -------------------------------- | --------------------------------------------------------------- | ------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------- |
| **mado(採る)**                   | 無し(Azure の中継 VM から出る分が月 100 GB を超えたら $0.12/GB) | 置くものも鍵も増えない。中継の道は今の `/ws` と同じ(クラスタの mado は WebTransport を切っている) | 通り道が「ブラウザ → VM → Z440 → VM → PC」と木更津を回る。Z440 が落ちると中継も止まる |
| Cloudflare Realtime の TURN      | 月 1,000 GB まで無料(SFU と共有)、超えた分 $0.05/GB             | anycast で近い所に当たる                                                                          | Cloudflare の API の鍵が要る。libdatachannel(libjuice)は TURN の TCP / TLS を扱えない |
| coturn を Azure の中継 VM に置く | mado と同じ                                                     | 木更津を回らない                                                                                  | VM の設定(cloud-init)を変えると VM の作り直し。443 は家へ流しているので別の port      |

## エージェントの鍵

- エージェントごとに 32 バイトのでたらめな鍵を作る。エージェントの側は DPAPI で保護して置く(talosconfig と同じ扱い。e2e の Linux では平文のファイル)
- mado の設定の先には SHA-256 だけを書く: `{ "name": "OD00", "type": "agent", "key_sha256": "…" }`
- 同じ名前で `/agent` の 2 本目が来たら、古いほうを切る(`/agent/relay/<id>` は数えない)。鍵が漏れたら設定の `key_sha256` を替える
- 漏れると、その先になりすまして offer と中継を受けられる(本物は切られる)。証明書を覚えた後の先なら上の確認で止まるが、はじめての先では止まらない

## エージェントの WebRTC

ブラウザは自分の `RTCPeerConnection` を使う。エージェント(.NET 11 の Native AOT、Windows のサービス)が使う実装:

| 候補                     | 言語          | スター | 最新(2026-12-12)    | ライセンス                           | 合うか                                                                                                  |
| ------------------------ | ------------- | ------ | ------------------- | ------------------------------------ | ------------------------------------------------------------------------------------------------------- |
| **libdatachannel(採る)** | C++(C の API) | 2.8k   | v0.25.0(2026-11-29) | MPL-2.0                              | C の API を P/Invoke で呼べる(msquic と同じ形)。Windows の DLL がリリースにある。DataChannel だけ使える |
| SIPSorcery               | C#            | 2.0k   | 10.0.22(NuGet)      | BSD-3 に利用の制限の条項を足したもの | 条項が AGPL(追加の制限を禁じる)と両立しない                                                             |
| Pion                     | Go            | 17k    | v4.2.29(v5 は rc)   | MIT                                  | 一番使われている。エージェントだけ Go になり、mado の「.NET だけ」が崩れる                              |
| webrtc-rs                | Rust          | 5.2k   | v0.21.3(2026-12-07) | Apache-2.0                           | C の API が無く、包むのに Rust の層が要る                                                               |
| str0m                    | Rust          | 0.7k   | 0.26.0              | MIT                                  | sans-IO で軽いが、同じく Rust の層が要る                                                                |

libdatachannel はリリースの `datachannel.dll`(x64 で 1 つ、約 7 MB)を、exe と一緒にリリースの zip に入れる。版は Renovate が上げ、取るときは sha256 を確かめる(`agent/libdatachannel.targets`。`web/web.targets` と同じ形)。

## 作るもの

|                      |                                                                                                                                                                                                                                                                                                                                                                                                                                             |
| -------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `server/`            | 先の種類 `agent`、`/agent`・`/agent/relay/<id>`(エージェントの WebSocket)、`POST /api/rtc/<先>`、`/ws`・`/wt` で先が `agent` のときの中継、設定の `stun`                                                                                                                                                                                                                                                                                    |
| `agent/`             | エージェント(Native AOT の exe)。`/agent` を張り、offer と中継の依頼に答え、DataChannel か中継の WebSocket を `Relay.Run` に渡す。server と共有するのは `Relay.cs`(`Run`・`Splice`・`IRelayChannel`)・`RdCleanPath.cs`・`AgentProtocol.cs`。`Run` が受ける `Target` は、エージェントでは名前・ホスト・port だけの record を置く(server のものは Talos の設定を持つ)。`Relay.Serve` は QUIC の型に頼るので server の `Relay.Serve.cs` に置く |
| `agent/Installer.cs` | `mado-agent install`。サービスの登録、`C:\ProgramData\mado-agent` の権限、版上げと失敗したときの戻し                                                                                                                                                                                                                                                                                                                                        |
| `web/rdp/`           | `openTransport` に DataChannel の道を足し、開かなければ今の `/wt`・`/ws` に移る                                                                                                                                                                                                                                                                                                                                                             |
| `tests/`             | e2e: Linux のコンテナで mado・エージェント・xrdp を動かし、Chromium からつなぐ。DataChannel(同じ網の host の候補)と、WebRTC を切ったときの mado の中継の両方。リリースに Linux の libdatachannel は無いので、e2e のイメージでソースから作る                                                                                                                                                                                                 |

## しないこと

- 画面を動画にして送ること(RDP をそのまま運ぶ。描くのは今どおりブラウザ)
- TURN(mado の中継で足りる)
- Talos の先をエージェントの向こうに置くこと(AMT は [amt-local.md](amt-local.md))

## 試験で分かったこと

- Chromium は host の候補を mDNS の名前(`.local`)で隠す。libdatachannel はそれを OS の名前解決で引くので、e2e の Linux のコンテナ(mDNS を引く仕組みが無い)では Chromium の `WebRtcHideLocalIpsWithMdns` を切る。本番は STUN の候補(外から見た住所)でつながる
- エージェントは同時に 8 つまでの PeerConnection を持つ(1 つごとに UDP の口とスレッドを使う)。answer から 20 秒で DataChannel が来なければ捨てる
