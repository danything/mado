# 使っているものと、比べた候補

mado が外から取って使っているものと、ほかの候補を並べる。足すとき・替えるときは、ここに表を足すか直す。

## 一覧

| もの                                         | 使うところ                       | 比べた表                                   |
| -------------------------------------------- | -------------------------------- | ------------------------------------------ |
| RazorSlices                                  | 画面の HTML                      | [下](#画面の-htmlrazorslices)              |
| htmx                                         | ページの移動                     | [下](#ページの移動htmx)                    |
| Blades CSS                                   | 画面の土台の CSS                 | [下](#土台の-cssblades)                    |
| xterm.js                                     | SOL の端末                       | [amt.md](amt.md#端末xtermjsを選んだ理由)   |
| msquic                                       | WebTransport(Windows)            | [下](#quicmsquic)                          |
| libdatachannel                               | エージェントの WebRTC            | [agent.md](agent.md#エージェントの-webrtc) |
| WiX                                          | MSI を作る                       | [下](#インストーラーwix)                   |
| Bun                                          | 型・束ね・lint・整形(ビルドだけ) | [下](#画面のビルドの道具bun)               |
| MSTest                                       | 試験                             | [下](#試験の枠mstest)                      |
| Playwright for .NET                          | 画面の試験と e2e                 | [下](#ブラウザの試験playwright)            |
| Microsoft.Extensions.Hosting.WindowsServices | Windows のサービスとして動かす   | なし(.NET の公式の部品)                    |

外のものを使わず、自分で書くか .NET の標準で済ませたもの:

| こと                            | 比べた表                                                    |
| ------------------------------- | ----------------------------------------------------------- |
| Talos API(gRPC・protobuf・mTLS) | [#158](https://github.com/danything/mado/pull/158) の本文   |
| AMT の ME への道                | [amt-local.md](amt-local.md#me-への道の比べlinux2026-12-20) |
| ping と Wake-on-LAN             | [ping-wol.md](ping-wol.md#使うものの比べ)                   |

## この下の表について

どれも 2027-01-01 に、**使い始めたあとで**並べた。当時の選定の記録ではない。「結論」は、今もそのまま使ってよいかを見たもの。
星・最新の版・ライセンスは GitHub・npm・NuGet の値。

## 画面の HTML(RazorSlices)

条件は、Native AOT で動くことと、HTML に入れる値が自動でエスケープされること。

| 候補                                                               | 星                | 最新               | ライセンス | 結論                                                                                                     |
| ------------------------------------------------------------------ | ----------------- | ------------------ | ---------- | -------------------------------------------------------------------------------------------------------- |
| **[RazorSlices](https://github.com/DamianEdwards/RazorSlices)**    | 0.6k              | 0.12.2(2026-10-20) | MIT        | 使う。.cshtml がビルドで C# になり、型も見てくれる。まだ 0.x で、書いているのはほぼ 1 人                 |
| Blazor・MVC(Razor Pages)                                           | 38.6k(aspnetcore) | .NET に付く        | MIT        | 公式だが、[Native AOT に対応していない](https://learn.microsoft.com/aspnet/core/fundamentals/native-aot) |
| [RazorLight](https://github.com/toddams/RazorLight)                | 1.7k              | 2.3.1(2023-01-16)  | Apache-2.0 | 動かしながらコンパイルするので AOT に合わない。3 年以上新しい版が無い                                    |
| [Scriban](https://github.com/scriban/scriban)                      | 4.0k              | 7.7.0(2026-12-20)  | BSD-2      | 独自の書き方のテンプレートを実行時に読む。書き間違いがビルドで見つからない                               |
| [Fluid](https://github.com/sebastienros/fluid)                     | 1.8k              | 3.0.2(2026-12-28)  | MIT        | 同じ(Liquid)                                                                                             |
| [Handlebars.Net](https://github.com/Handlebars-Net/Handlebars.Net) | 1.5k              | 2.5.0(2026-11-22)  | MIT        | 同じ(Handlebars)                                                                                         |

**見直すとき**: Blazor が Native AOT に対応したら([dotnet/aspnetcore#51598](https://github.com/dotnet/aspnetcore/issues/51598))。

## ページの移動(htmx)

条件は、サーバーの書いた HTML を入れ替えるだけで済み、任せるリンクを選べること。大きさは配られている最小のファイルを gzip した値。

| 候補                                                    | 星    | 最新               | ライセンス | 大きさ(gz)                 | 結論                                                                                    |
| ------------------------------------------------------- | ----- | ------------------ | ---------- | -------------------------- | --------------------------------------------------------------------------------------- |
| **[htmx](https://github.com/bigskysoftware/htmx)**      | 49.7k | 4.0.2(2026-11-18)  | 0BSD       | 17KB                       | 使う。`hx-boost` を付けたリンクだけに効かせられる。先読みと head の差し替えも公式の拡張 |
| [Turbo](https://github.com/hotwired/turbo)              | 7.4k  | 8.0.23(2026-01-29) | MIT        | 46KB(縮めたものの配布なし) | ページ全体のリンクとフォームを引き受けるのが既定で、外すほうを書くことになる            |
| [Unpoly](https://github.com/unpoly/unpoly)              | 2.8k  | 3.15.0(2026-12)    | MIT        | 61KB                       | 重ねる画面やフォームの確かめまで持つ。使うところが少ない                                |
| [Datastar](https://github.com/starfederation/datastar)  | 5.4k  | 1.0.5(2026-11-09)  | MIT        | 14KB                       | サーバーから流し込む画面に向く。ページの移動だけには合わない                            |
| [Alpine AJAX](https://github.com/imacrayon/alpine-ajax) | 1.1k  | 0.12.7(2026-03-17) | MIT        | 4KB + Alpine.js 20KB       | Alpine.js が要る。mado は使っていない                                                   |

## 土台の CSS(Blades)

条件は、HTML の要素にそのまま当たること(クラスをほとんど書かない)と、明るい・暗いの両方を持つこと。

| 候補                                                 | 星    | 最新               | ライセンス | 大きさ(gz) | 結論                                                                      |
| ---------------------------------------------------- | ----- | ------------------ | ---------- | ---------- | ------------------------------------------------------------------------- |
| **[Blades](https://github.com/open-sveti/blades)**   | 0.5k  | 3.1.6(2026-12-23)  | MIT        | 12KB       | 使う。Pico の fork で、変数の名前も同じ。星は少ないが、よく更新されている |
| [Pico CSS](https://github.com/picocss/pico)          | 16.8k | 2.1.1(2025-03-15)  | MIT        | 12KB       | 一番知られているが、リポジトリがアーカイブされた                          |
| [Simple.css](https://github.com/kevquirk/simple.css) | 5.0k  | 2.3.10(2026-12-27) | MIT        | 3KB        | 小さい。文章のページ向け                                                  |
| [MVP.css](https://github.com/andybrewer/mvp)         | 5.1k  | 1.18(2026-09-14)   | MIT        | 3KB        | 同じ。紹介のページ向け                                                    |
| [Water.css](https://github.com/kognise/water.css)    | 8.7k  | 2.1.1              | MIT        | 4KB        | 2024-02 から更新が無い                                                    |

## QUIC(msquic)

条件は、Windows の証明書の仕組み(SChannel)で動くこと、C# から呼べること、WebTransport を載せられること。HTTP/3 と WebTransport は自分で書いた(`server/Quic/`)。

| 候補                                                     | 星                | 最新                      | ライセンス | 結論                                                                                                                                                  |
| -------------------------------------------------------- | ----------------- | ------------------------- | ---------- | ----------------------------------------------------------------------------------------------------------------------------------------------------- |
| **[msquic](https://github.com/microsoft/msquic) を直接** | 4.8k              | 2.6.5(2026-12-08)         | MIT        | 使う。SChannel 版の DLL が公式の NuGet にある。輻輳制御(BBR)も選べる                                                                                  |
| Kestrel の WebTransport                                  | 38.6k(aspnetcore) | .NET に付く               | MIT        | 自分で書く量は一番少ないが、まだ試験の機能。終わった stream を放さない不具合([#70395](https://github.com/dotnet/aspnetcore/issues/70395))も開いたまま |
| [quiche](https://github.com/cloudflare/quiche)           | 12.9k             | 0.30.2(2026-12-18)        | BSD-2      | C の API はあるが、Windows の DLL は自分で作る。TLS は BoringSSL で、SChannel は使えない                                                              |
| [quinn](https://github.com/quinn-rs/quinn)               | 5.4k              | proto 0.11.19(2026-09-30) | Apache-2.0 | Rust。C の API が無い                                                                                                                                 |
| [ngtcp2](https://github.com/ngtcp2/ngtcp2)               | 1.6k              | 1.27.1(2026-12-27)        | MIT        | C。UDP の送り受けと TLS を自分でつなぐ                                                                                                                |
| [lsquic](https://github.com/litespeedtech/lsquic)        | 1.9k              | 4.14.0(2026-12-27)        | MIT        | C。BoringSSL ごと自分で作る                                                                                                                           |

**見直すとき**: Kestrel の WebTransport が正式な機能になったら。自分で書いた HTTP/3 を消せる。

## インストーラー(WiX)

条件は、サービス・ファイアウォール・フォルダの権限を 1 つの MSI で入れられること。自動更新も MSI を前提にしている。

| 候補                                                | 星   | 最新               | ライセンス       | 結論                                                                                |
| --------------------------------------------------- | ---- | ------------------ | ---------------- | ----------------------------------------------------------------------------------- |
| **[WiX](https://github.com/wixtoolset/wix) v5**     | 1.2k | 5.0.2(2024-10-05)  | MS-RL            | 使う。v5 の中では最後の版                                                           |
| WiX v7                                              | 1.2k | 7.0.1(2026-10-26)  | MS-RL + 維持費   | v6 から、収入につながる使い方に[維持費](https://opensourcemaintenancefee.org)が要る |
| [WixSharp](https://github.com/oleg-shilo/wixsharp)  | 1.3k | 2.15.1(2026-12-21) | MIT              | C# で書けるが、中で WiX を使う。維持費の話は同じ                                    |
| [Inno Setup](https://github.com/jrsoftware/issrc)   | 5.8k | 7.1.1(2026-10-28)  | 独自(BSD に近い) | よく更新されているが、できるのは exe。MSI ではない                                  |
| [NSIS](https://github.com/NSIS-Dev/nsis)            | 0.9k | 3.x                | zlib/libpng など | 同じく exe                                                                          |
| [MSIX](https://github.com/microsoft/msix-packaging) | 1.1k | OS に付く          | MIT              | アプリを囲って入れる形式。ProgramData の権限を決める使い方に合わない                |

**見直すとき**: v5 は 2 年以上新しい版が出ていない。v5 に脆弱性が出たとき、または新しい Windows で動かなくなったときは、維持費を払って上げるか、ほかへ移るかを決める。

## 画面のビルドの道具(Bun)

条件は、Node を入れずに 1 つの実行ファイルで動き、sha256 で確かめて取れること。型・束ね・lint・整形の 4 つが要る。

| 候補                                                                                      | 星           | 最新                  | ライセンス | 結論                                                                                              |
| ----------------------------------------------------------------------------------------- | ------------ | --------------------- | ---------- | ------------------------------------------------------------------------------------------------- |
| **[Bun](https://github.com/oven-sh/bun)**                                                 | 97.8k        | 1.5.0(2026-12-18)     | MIT        | 使う。4 つとも 1 つで済み、設定は `bunfig.toml` の 1 行だけ                                       |
| [Deno](https://github.com/denoland/deno)                                                  | 109.2k       | 2.9.10(2026-12-22)    | MIT        | これも 4 つを持つ。ただ[束ねる機能は試験中](https://docs.deno.com/runtime/reference/cli/bundle/)  |
| tsc + oxlint + oxfmt                                                                      | —            | —                     | —          | 前に使っていた形([#154](https://github.com/danything/mado/pull/154))。道具が 3 つで、束ねられない |
| [esbuild](https://github.com/evanw/esbuild)                                               | 40.4k        | 0.28.2(2026-08-08)    | MIT        | 束ねるだけ。型・lint・整形は別に要る                                                              |
| [Vite](https://github.com/vitejs/vite)・[Rspack](https://github.com/web-infra-dev/rspack) | 85.2k・13.0k | 8.4.6・2.4.0(2026-12) | MIT        | Node が要る                                                                                       |

## 試験の枠(MSTest)

条件は、`dotnet run` で動くこと(Microsoft.Testing.Platform)と、1 つの試験を並べて動かすかどうかを選べること。

| 候補                                              | 星   | 最新               | ライセンス | 結論                                                                                                                          |
| ------------------------------------------------- | ---- | ------------------ | ---------- | ----------------------------------------------------------------------------------------------------------------------------- |
| **[MSTest](https://github.com/microsoft/testfx)** | 1.1k | 4.5.3(2026-11-11)  | MIT        | 使う。Microsoft の公式で、ほかの .NET のリポジトリとも揃えている                                                              |
| [TUnit](https://github.com/thomhurst/TUnit)       | 4.0k | 1.97.0(2026-12-30) | MIT        | 前に使っていた([#178](https://github.com/danything/mado/pull/178) で替えた)。2026-12 だけで約 30 回と、版がとても頻繁に上がる |
| [xUnit v3](https://github.com/xunit/xunit)        | 4.6k | 4.0.4(2026-12-04)  | Apache-2.0 | 一番広く使われている枠の 1 つ。足りないところは無いが、替えるほどの差も無い                                                   |
| [NUnit](https://github.com/nunit/nunit)           | 2.6k | 5.1.0(2026-12-30)  | MIT        | 同じ                                                                                                                          |

## ブラウザの試験(Playwright)

条件は、.NET から動かせて、Chromium の版を試験の側で決められること。

| 候補                                                                      | 星    | 最新               | ライセンス | 結論                                                                         |
| ------------------------------------------------------------------------- | ----- | ------------------ | ---------- | ---------------------------------------------------------------------------- |
| **[Playwright for .NET](https://github.com/microsoft/playwright-dotnet)** | 3.0k  | 1.66.1(2026-12-18) | MIT        | 使う。版ごとに使うブラウザが決まっていて、一緒に入る。通信の差し替えもできる |
| [Selenium](https://github.com/SeleniumHQ/selenium)                        | 34.7k | 4.55.0(2026-12-10) | Apache-2.0 | 一番広く使われている。要素が出るのを待つところを自分で書くことが多い         |
| [Puppeteer Sharp](https://github.com/hardkoded/puppeteer-sharp)           | 3.9k  | 26.3.0(2026-12-17) | MIT        | 近いことができる。Microsoft ではなく有志が Puppeteer を移したもの            |
