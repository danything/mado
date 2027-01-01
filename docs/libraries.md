# 使っているものと、比べた候補

mado が外から取って使っているものと、ほかの候補を並べる。足すとき・替えるときは、ここに表を足すか直す。

## 一覧

| もの                                         | 使うところ                                    | 比べた表                                   |
| -------------------------------------------- | --------------------------------------------- | ------------------------------------------ |
| RazorSlices                                  | 画面の HTML                                   | [下](#画面の-htmlrazorslices)              |
| htmx                                         | ページの移動                                  | [下](#ページの移動htmx)                    |
| Blades CSS                                   | 画面の土台の CSS                              | [下](#土台の-cssblades)                    |
| xterm.js                                     | SOL の端末                                    | [amt.md](amt.md#端末xtermjsを選んだ理由)   |
| libdatachannel                               | エージェントの WebRTC                         | [agent.md](agent.md#エージェントの-webrtc) |
| Bun                                          | 型・束ね・lint・整形(ビルドだけ)              | [下](#画面のビルドの道具bun)               |
| MSTest                                       | 試験                                          | [下](#試験の枠mstest)                      |
| Playwright for .NET                          | 画面の試験と e2e                              | [下](#ブラウザの試験playwright)            |
| Microsoft.Extensions.Hosting.WindowsServices | エージェントを Windows のサービスとして動かす | なし(.NET の公式の部品)                    |

外のものを使わず、自分で書くか .NET の標準で済ませたもの:

| こと                            | 比べた表                                                    |
| ------------------------------- | ----------------------------------------------------------- |
| Talos API(gRPC・protobuf・mTLS) | [#158](https://github.com/danything/mado/pull/158) の本文   |
| AMT の ME への道                | [amt-local.md](amt-local.md#me-への道の比べlinux2026-12-20) |
| m=>m                            |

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

## エージェントのインストーラー(自作)

条件は、サービス(落ちたら起こし直す)と、鍵を置くフォルダの権限を入れられ、失敗したら前のものに戻ること。v0.25 までは WiX の MSI だった。Windows で動かす mado をやめて、残るのがエージェントだけになったので替えた(2027-01-01)。

| 候補                                                      | 星           | 最新                | ライセンス       | 結論                                                                                                                                                       |
| --------------------------------------------------------- | ------------ | ------------------- | ---------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **自作(`mado-agent install`)**                            | —            | —                   | AGPL             | 使う。入れるのは exe と DLL とサービス 1 つなので小さく済む(`agent/Installer.cs`)。設定と鍵もこの 1 回で作れる。「インストールされているアプリ」には出ない |
| [WiX](https://github.com/wixtoolset/wix) v5               | 1.2k         | 5.0.2(2024-10-05)   | MS-RL            | 2024 年から更新が無い。設定と鍵は別に作ることになる                                                                                                        |
| WiX v7                                                    | 1.2k         | 7.0.1(2026-10-26)   | MS-RL            | 売上が年 1 万ドル以上の組織は[維持費](https://github.com/wixtoolset/wix/blob/main/OSMFEULA.txt)が要る。要らない人も同意の印が要る                          |
| [msitools](https://gitlab.gnome.org/GNOME/msitools)(wixl) | 0.1k(ミラー) | 0.107(2026-12-30)   | LGPL・GPL        | Linux で MSI を作れるが、フォルダの権限に対応していない                                                                                                    |
| [Velopack](https://github.com/velopack/velopack)          | 2.6k         | 1.2.161(2026-09-29) | MIT              | 人が開くアプリ向け。サービスや権限を書くところが見当たらない                                                                                               |
| [Inno Setup](https://github.com/jrsoftware/issrc)         | 5.8k         | 7.1.1(2026-10-28)   | 独自(BSD に近い) | サービスは外のコマンドを呼んで入れ、戻すところも自分で書く。それなら exe の中に書くのと変わらない                                                          |
| [NSIS](https://github.com/NSIS-Dev/nsis)                  | 0.9k         | 3.13(2026-09-27)    | zlib/libpng など | 同じ                                                                                                                                                       |
| [MSIX](https://github.com/microsoft/msix-packaging)       | 1.1k         | OS に付く           | MIT              | コード署名の証明書が必ず要る                                                                                                                               |

## 画面のビルドの道具(Bun)

条件は、Node を入れずに 1 つの実行ファイルで動き、sha256 で確かめて取れること。型・束ね・lint・整形の 4 つが要る。

| 候補                                                                                      | 星           | 最新                  | ライセンス | 結論                                                                                              |
| ----------------------------------------------------------------------------------------- | ------------ | --------------------- | ---------- | ------------------------------------------------------------------------------------------------- |
| **[Bun](https://github.com/oven-sh/bun)**                                                 | 97.8k        | 1.5.0(2026-12-18)     | MIT        | 使う。4 つとも 1 つで済み、設定ファイルは要らない                                                 |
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
