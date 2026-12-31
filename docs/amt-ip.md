# AMT の IP の設定

AMT の画面から、有線の IPv4 の設定(DHCP か固定か、IP アドレス、サブネットマスク、ゲートウェイ、DNS)を見て変える。
主な使い道は、AMT の IP アドレスが古いサブネットのままで LAN から届かないのを、その機械の中から([amt-local.md](amt-local.md))直すこと。

## 使い方

1. AMT の先を開き、バーの「IP の設定」を押す。今の設定が欄に入って出る
2. DHCP か固定かを選び、固定なら IP アドレスとサブネットマスクを書く(ゲートウェイと DNS は空でもよい)
3. 「確認」で、変わる項目の前と後が出る。「変更する」で書き込む。変わる項目が無ければ何も送らない
4. AMT から読み直して、そのとおりになっていたら「変更しました」と出る

LAN から届かない AMT は、中からの道で開く。`host` を書いた先は、mado がその機械で動いていなければ外からの道になるので([amt-local.md](amt-local.md) の「担当」)、`host` を書かず `machine` だけの先を使う。

- LAN からの道で IP アドレスを変えると、その接続(SOL も)は切れる。新しい IP アドレスでつなぎ直すには、`mado.json` の `host` も直して mado を再起動する。確認の窓にもそう出す
- OS の IP アドレスとは別の設定で、OS の側は変わらない
- OS が固定 IP の機械では、AMT も固定にする。AMT だけ DHCP にする組み合わせは Intel が対応していない([Intel のコミュニティの回答](https://community.intel.com/t5/Intel-Business-Client-Software/AMT-configured-for-DHCP-and-Host-OS-configured-for-Static-IP/m-p/828594))。HP Z440(AMT 9.1)では IP アドレスを取れなかった。確認の窓にも出す
- OS も DHCP の機械で AMT を DHCP にしたら、OS の側でも IP アドレスを取り直す。取り直さないと AMT が別の IP アドレスを取ることがある(Intel の文書)。確認の窓にも出す
- AMT 12.0.55 より前は、固定 IP と 802.1X を一緒に使えない(Intel の文書)

## WS-Man

`AMT_EthernetPortSettings` の `InstanceID` が `Intel(r) AMT Ethernet Port Settings 0`(有線)のものを Get し、下の欄だけ変えて Put する。無線(`… 1`)は扱わない。
Put には AMT の管理者のユーザーが要る。

| 欄                                             | DHCP にする | 固定にする                                        |
| ---------------------------------------------- | ----------- | ------------------------------------------------- |
| `DHCPEnabled`                                  | `true`      | `false`                                           |
| `SharedStaticIp`(OS と同じ固定 IP を使う)      | `false`     | IP アドレスが前と同じなら変えない。違えば `false` |
| `IpSyncEnabled`(OS の IP に合わせる)           | 変えない    | `false`(`true` だと手で決められない)              |
| `IPAddress`・`SubnetMask`                      | 送らない    | 入れた値                                          |
| `DefaultGateway`・`PrimaryDNS`・`SecondaryDNS` | 送らない    | 入れた値。空なら `0.0.0.0`                        |

- DHCP で IP の欄を送ると AMT は `InvalidRepresentation` で断る
- ほかの欄は Get のまま送り返す。繰り返しの欄(`LinkPolicy`)も全部送る。読み取り専用の `MACAddress`・`LinkControl`・`SharedDynamicIP`・`WLANLinkProtectionLevel` は送らない
- `SharedMAC` は変えない(変えるのは AMT 4.0 より前だけ)
- 欄が無い・空・`0.0.0.0` は同じとみなし、画面では空にする
- 前と後を比べるのは画面に出す 6 つ(DHCP か固定か、IP アドレス、マスク、ゲートウェイ、DNS 2 つ)。上の表で `SharedStaticIp` か、固定の機械の `IpSyncEnabled` が `true` から `false` になるときは、確認の窓に「OS と同じ固定 IP を使う設定: あり → なし」と足す

出典は Intel の AMT Implementation and Reference Guide の [AMT_EthernetPortSettings](https://software.intel.com/sites/manageability/AMT_Implementation_and_Reference_Guide/HTMLDocuments/WS-Management_Class_Reference/AMT_EthernetPortSettings.htm)、[DHCP と固定 IP](https://software.intel.com/sites/manageability/AMT_Implementation_and_Reference_Guide/WordDocuments/setipv4dhcpandstaticipaddressmodes.htm)、[OS の IP に合わせる](https://software.intel.com/sites/manageability/AMT_Implementation_and_Reference_Guide/WordDocuments/setgetsynchronizedipsettings.htm)。送らない欄は Intel の [go-wsman-messages](https://github.com/device-management-toolkit/go-wsman-messages) に合わせた。
`SharedStaticIp` は、文書では OS と同じ固定 IP なら `true`、Intel の [rps](https://github.com/device-management-toolkit/rps) では手で決めた固定 IP ならいつも `false` と分かれている。mado は OS の IP アドレスを知らないので、新しい値には `false` を入れる。

## 確かめること

送る前(ブラウザ):

- IPv4 の形(4 つの 0〜255)。マスクは 1 が左から続くもので /1〜/30
- IP アドレスは 1〜223 で始まり 127 でないもの。そのサブネットのネットワークアドレスとブロードキャストアドレスは不可
- ゲートウェイは同じサブネットの中で、IP アドレスと違い、上の 2 つでないもの

送ったあと: 10 秒待ってから(固定にしたあとの待ち時間として Intel が勧めている)5 秒おきに、頼んだとおりに(DHCP なら IP アドレスも付いて)読めるまで読み直す。送ってから 45 秒たったら、最後の読み直しの結果で決める。

| 結果                     | 画面                                                                                                                                 |
| ------------------------ | ------------------------------------------------------------------------------------------------------------------------------------ |
| 頼んだとおりに読めた     | 「変更しました」と今の IP アドレス。DHCP で最後まで無ければ、そう出す。中からの道では「LAN から届くかは確かめていません」も足す      |
| 読めたが違う             | 「頼んだとおりになっていません」と違う項目                                                                                           |
| 最後の読み直しで読めない | 「変更できたかは確かめられませんでした」。LAN からで IP アドレスが変わるなら `host` のことも。電源の状態の読み直しも止めたままにする |

Put の返事が来ない(mado の 502 か、mado に届かない)ときは、切り替わって切れたのかもしれないので、同じように読み直して決める。Put へのほかの失敗は、AMT に断られたか送れていないので、理由を出して終わる。
読み直しの途中の 502 と 503(エージェントが切れている)は、読めなかったものとして続ける。ほかの失敗(ユーザー名かパスワードが違うなど)なら、「変更できたかは確かめられませんでした」と理由を出して終わる(パスワードを何度も試さない)。

変えている間は電源の状態の読み直しを止め、「IP の設定」を押せなくする。IDE-R の間も押せない(接続が切れると CD が抜ける)。

## 安全

- 通る道は今の WS-Man の中継(`POST /api/amt/<名前>/wsman`)のまま。ログインとロール、`Origin` の確かめも同じ。中継は本文の種類で絞っていないので、中からの道も広げるものは無い
- AMT のパスワードは今と同じでブラウザの中だけ。mado のログには、電源の操作と同じく、誰がどの先の IP の設定を変えようとしたかと AMT の返事の番号を残す。返事が無かったときも残す

## 試験

- 単体(`web/amt/amt.test.ts`): 値の確かめ、Put の中身(ほかの欄が残る・送らない欄)、結果の見分け
- e2e(`tests/e2e/AmtTests.cs`): 偽の AMT に、外からと中からの両方で変えて読み直す。画面で確認の窓と結果を見る

実機は HP Z440(AMT 9.1)で、中からの道で DHCP から固定に変え、LAN から届くことを確かめた。

## 足せるもの

OS と同じ固定 IP に合わせる(`IpSyncEnabled`。OS の側に LMS が要る)、ホスト名、無線。
