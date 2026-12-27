// RDP の先のページ(/rdp/<名前>)。web/rdp の RDP クライアントで、mado の /wt・/ws(RDCleanPath)を通して PC につなぐ。
// Windows のユーザー名とパスワードはブラウザの中の CredSSP で使う。mado のサーバーには届かない(欄と保存は login.ts)。
// つなぐと画面いっぱいの RDP の画面になり、切れたら欄に戻る。

import { autoHide } from "../autohide.ts";
import {
  CERT_PINS,
  decide,
  fingerprint,
  parsePins,
  pin,
  serializePins,
  type Verdict,
} from "../certpin.ts";
import { holdTab } from "../hold-tab.ts";
import { type Login, type Keeper, loginForm } from "../login.ts";
import { $, describe, newToken, setNote } from "../page.ts";
import { attachChannels, type Channels } from "../rdp/channels.ts";
import { RdpClient } from "../rdp/client.ts";
import { connect } from "../rdp/connect.ts";
import { LogonError } from "../rdp/credssp.ts";
import { type CertInfo, certInfo } from "../rdp/der.ts";
import { bindInput, Display, watchSize } from "../rdp/display.ts";
import { UPDATE } from "../rdp/fastpath.ts";
import { CanvasGfxOps, WebCodecsAvc } from "../rdp/gfx-canvas.ts";
import { avcSupport, GfxClient } from "../rdp/gfx.ts";
import * as input from "../rdp/input.ts";
import { createPool } from "../rdp/rfxpool.ts";

/** つながるまで待つ時間。CredSSP、ライセンス、同期までを含む */
const CONNECT_TIMEOUT_MS = 30_000;

/**
 * 画面の送り方。上ほど遅延が小さく、送る量も少ない。
 * - avc: GFX + H.264。ブラウザが H.264 を復号できるときに使う
 * - gfx: H.264 なしの GFX。ClearCodec や Progressive を使う
 * - bitmap: 旧来の描画。RemoteFX とビットマップ
 * GFX を使えないサーバーは GFX のチャネルを開かないので、そのまま旧来の描画になる。
 * つないだあとで壊れたら、一つ下の方式で裏からつなぎ直す
 */
type Mode = "avc" | "gfx" | "bitmap";
const MODE_NAMES: Record<Mode, string> = {
  avc: "GFX + H.264",
  gfx: "GFX",
  bitmap: "ビットマップ / RemoteFX",
};

/** 1 回のつなぎの終わり方。fallback があれば、その方式でつなぎ直す */
type SessionEnd = {
  message: string;
  fallback?: Mode;
  error?: boolean;
  /** 認証を断られた(rdp/credssp.ts の LogonError) */
  rejected?: boolean;
};

function loadPins() {
  try {
    return parsePins(localStorage.getItem(CERT_PINS));
  } catch {
    return {};
  }
}

/** Fast-Path の更新の種類の名前(fastpath.ts の UPDATE から) */
const UPDATE_NAMES: Record<number, string> = Object.fromEntries(
  Object.entries(UPDATE).map(([name, code]) => [code, name.toLowerCase()]),
);

/** バルク圧縮で伸長した量。I/O チャネルと静的チャネルを合わせる */
function bulkText(client: RdpClient): string {
  const { bulk, channelBulk } = client.session;
  if (!bulk) return "圧縮: 使わない";
  const sum = (k: "packets" | "compressed" | "decompressed") =>
    bulk.stats[k] + (channelBulk?.stats[k] ?? 0);
  const kb = (n: number) => `${Math.round(n / 1024)}KB`;
  return `圧縮: ${sum("packets")} 個  ${kb(sum("compressed"))} → ${kb(sum("decompressed"))}`;
}

/** 回線の自動検出でサーバーが測った値と、こちらが応答した回数 */
function networkText(n: RdpClient["network"]): string {
  const ms = (v?: number) => (v === undefined ? "-" : `${v}ms`);
  const info = n.info
    ? `rtt=${ms(n.info.averageRtt)}(最小 ${ms(n.info.baseRtt)}) 帯域=${n.info.bandwidth === undefined ? "-" : `${n.info.bandwidth}kbps`}`
    : "-";
  return `回線: ${info}  応答: rtt=${n.answered.rtt} 帯域=${n.answered.bandwidth}`;
}

/** 幅は偶数でないと DisplayControl に断られる */
const even = (n: number) => n - (n % 2);

/**
 * キーボード配列。OS の配列がはっきり US の形なら米国(0x0409)、それ以外は日本語(0x0411)。
 * 配列を調べられないブラウザ(Chromium 以外)では日本語にする
 */
async function detectKeyboardLayout(): Promise<number> {
  const kb = (
    navigator as Navigator & {
      keyboard?: { getLayoutMap(): Promise<Map<string, string>> };
    }
  ).keyboard;
  try {
    const map = await kb?.getLayoutMap();
    // ¥ や ろ のキーがある、[ の位置が @、' の位置が : になっている、のどれかなら JIS。
    // どれも無く、' と [ が US の位置にあれば米国
    if (map) {
      const jis =
        map.has("IntlYen") ||
        map.has("IntlRo") ||
        map.get("BracketLeft") === "@" ||
        map.get("Quote") === ":";
      const us = map.get("BracketLeft") === "[" && map.get("Quote") === "'";
      if (!jis && us) return 0x0409;
    }
  } catch {}
  return 0x0411;
}

/** open は試験で差し替える */
export const rdpPage = (signal: AbortSignal, open = connect) => {
  const home = $<HTMLElement>("#home");
  const status = $<HTMLElement>("#status");
  const toolbar = $<HTMLElement>("#toolbar");
  const screen = $<HTMLElement>("#screen");
  /** サーバーが書いた値。wt は WebTransport の URL(待ち受けているときだけ)、stun と agent はエージェントの先だけ */
  const page = home.dataset;
  const version = page.version ?? "";
  const display = new Display(screen);

  let current: { client: RdpClient; channels: Channels } | undefined;
  /** 窓の大きさが変わって、解像度の変更をサーバーへ送った回数(診断用) */
  let sentResizes = 0;
  /** つないでいる最中の取り消し用 */
  let connecting: AbortController | undefined;
  /** つないでいる間だけのもの(キーとマウス、タブの引き止め、タイマーなど)の片付け */
  const stops: (() => void)[] = [];
  const stopAll = () => {
    for (const stop of stops.splice(0)) stop();
  };
  /** 切れたあと、つなぐ前の画面に戻す */
  const toHome = () => {
    current = undefined;
    display.clear();
    if (document.fullscreenElement)
      void document.exitFullscreen().catch(() => {});
    toolbar.hidden = true;
    screen.classList.add("idle");
    home.hidden = false;
  };
  // ページを離れたら、その場で切って全部片付ける(前の PC につながったままにしない)。後から進む途中の手順は signal を見て止まる
  signal.addEventListener("abort", () => {
    connecting?.abort();
    current?.client.close();
    stopAll();
    toHome();
    display.dispose();
    // 証明書を見せている途中なら、信頼しなかったことにする
    certDialog.close();
    setNote(status, "");
  });
  /** ブラウザのクリップボードとリモートの間で最後にやりとりした文字列。同じ文字列が行き来しないように覚えておく */
  let lastClipboard: string | undefined;

  /** つなぐ。切れるまで待ち、方式が壊れたら一つ下の方式でつなぎ直す。認証を断られたら true */
  async function run(login: Login, keep: Keeper): Promise<boolean> {
    // 全画面にすると Ctrl+T・Ctrl+W なども接続先へ送れる(hold-tab.ts)。押した直後でないと断られるので、つなぐ前に入る
    void document.documentElement.requestFullscreen?.().then(
      () => {
        // 入る前にページを離れていたら戻す
        if (signal.aborted) void document.exitFullscreen().catch(() => {});
      },
      () => {},
    );
    setNote(status, "接続しています…");
    switches.length = 0;
    // H.264 は、ブラウザが復号できるときだけ頼む
    const avc = await avcSupport();
    if (signal.aborted) return false;
    let mode: Mode = avc ? "avc" : "gfx";
    let rejected = false;
    for (;;) {
      const end = await runSession(login, mode, avc?.hardware === true, keep);
      if (signal.aborted) return false;
      if (!end.fallback) {
        setNote(status, end.message, end.error ? "error" : undefined);
        rejected = end.rejected === true;
        break;
      }
      switches.push(
        `${new Date().toLocaleTimeString()} ${MODE_NAMES[mode]} → ${MODE_NAMES[end.fallback]}(${end.message})`,
      );
      mode = end.fallback;
    }
    toHome();
    return rejected;
  }

  /** 方式を切り替えた記録(診断用) */
  const switches: string[] = [];

  async function runSession(
    login: Login,
    mode: Mode,
    hardware: boolean,
    keep: Keeper,
  ): Promise<SessionEnd> {
    try {
      // トークンは使い捨てで寿命が短いので、つなぐ直前に取る。つなぐ先はトークンに入っていて、サーバーが決める
      const token = await newToken(login.target, signal);
      const keyboardLayout = await detectKeyboardLayout();
      signal.throwIfAborted();
      // 画面の場所を表示してから大きさを測る。clientHeight を読んだ時点でレイアウトが決まる。
      // RDP の解像度は窓の大きさそのまま。混んでいたら、つないだあとで下げる
      home.hidden = true;
      toolbar.hidden = false;
      stops.push(autoHide(toolbar).stop);
      screen.classList.remove("idle");
      const width = screen.clientWidth || innerWidth;
      const height = screen.clientHeight || innerHeight;
      const abort = new AbortController();
      connecting = abort;
      let timer = setTimeout(() => abort.abort(), CONNECT_TIMEOUT_MS);
      const rdp = await open({
        // 証明書を利用者に見せている間は時間切れにしない。確かめ終わったら、そこから数え直す
        checkCert: async (cert) => {
          clearTimeout(timer);
          await verifyCert(login.target, cert);
          timer = setTimeout(() => abort.abort(), CONNECT_TIMEOUT_MS);
        },
        url: page.ws ?? "",
        wt: page.wt || undefined,
        // エージェントの先は、先に WebRTC で直接つなぐのを試す。だめなら上の mado の中継
        rtc:
          page.agent !== undefined
            ? {
                url: `/api/rtc/${encodeURIComponent(login.target)}`,
                stun: page.stun?.split(" ") ?? [],
              }
            : undefined,
        token,
        newToken: () => newToken(login.target, signal),
        destination: login.target,
        username: login.username,
        password: login.password,
        keyboardLayout,
        width: even(width),
        height,
        signal: abort.signal,
        gfx: mode !== "bitmap",
      }).finally(() => {
        clearTimeout(timer);
        connecting = undefined;
      });
      if (signal.aborted) rdp.stream.close();
      signal.throwIfAborted();
      // CredSSP を通ってつながった = ユーザー名とパスワードが合っていた
      keep.connected();
      const pool = createPool();
      const client = new RdpClient(rdp, display, { pool });
      const gfxClient =
        mode === "bitmap"
          ? undefined
          : new GfxClient(
              new CanvasGfxOps(display),
              mode === "avc" ? new WebCodecsAvc(hardware) : undefined,
              pool,
            );
      /** 壊れて、一つ下の方式でつなぎ直すとき */
      let fallback: SessionEnd | undefined;
      if (gfxClient) {
        gfxClient.onError = (e) => {
          console.warn("GFX:", e);
          noteError(`GFX: ${describe(e)}`);
        };
        gfxClient.onFatal = (e) => {
          console.error("GFX:", e);
          fallback = {
            message: `GFX が使えなくなりました: ${describe(e)}`,
            fallback: "bitmap",
          };
          client.close();
        };
        gfxClient.onAvcBroken = () => {
          console.warn("GFX: H.264 を復号できない");
          fallback = { message: "H.264 をデコードできません", fallback: "gfx" };
          client.close();
        };
      }
      const channels = attachChannels(client, writeClipboard, {
        gfx: gfxClient,
        touch: navigator.maxTouchPoints,
      });
      current = { client, channels };
      if (gfxClient) stops.push(() => gfxClient.onClose());
      stops.push(
        watchDiag(() => diagText(client, gfxClient, pool.async, rdp.transport)),
      );
      stops.push(bindInput(display.canvas, client, display, channels.touch));
      // つないでいる間は Ctrl+W などでタブを失わない(hold-tab.ts)
      stops.push(holdTab());
      stops.push(watchClipboard(display.canvas, channels));
      // 窓の大きさが変わったら RDP の解像度も変える。混んでいても解像度は下げない(rdp/latency.ts)
      const resize = (w: number, h: number) => {
        const width = even(w);
        // いまと同じ大きさなら送らない。Windows は同じ大きさでも画面を作り直し、GPU があると数十秒絵が来なくなる
        if (width === display.width && h === display.height) return;
        sentResizes++;
        channels.displayControl.resize(width, h);
      };
      stops.push(watchSize(screen, resize));
      display.canvas.focus();
      setNote(status, "");
      const reason = await client.run();
      return fallback ?? { message: `切断されました: ${reason}` };
    } catch (err) {
      return {
        message: `接続できませんでした: ${describe(err)}`,
        error: true,
        rejected: err instanceof LogonError,
      };
    } finally {
      // 離れたときは、もう片付いている
      stopAll();
    }
  }

  // ---- RDP サーバーの証明書(certpin.ts) ----

  const certDialog = $<HTMLDialogElement>("#cert");
  const certCancel = certDialog.querySelector(
    "button[value=cancel]",
  ) as HTMLButtonElement;
  const certTrust = certDialog.querySelector(
    "button[value=trust]",
  ) as HTMLButtonElement;

  /**
   * つなぐ先の証明書を確かめる。覚えた指紋と同じなら何も聞かない。はじめての先や、前と違うときは画面で聞き、
   * 信頼されたら覚える。断られたら例外にして、CredSSP に進まない(ユーザー名とパスワードは使わない)
   */
  async function verifyCert(target: string, cert: Uint8Array): Promise<void> {
    const fp = await fingerprint(cert);
    signal.throwIfAborted();
    const stored = loadPins()[target];
    const verdict = decide(stored, fp);
    if (verdict === "same") return;
    if (!(await askCert(target, verdict, fp, stored, certInfo(cert))))
      throw new Error("証明書を信頼しませんでした");
    try {
      localStorage.setItem(
        CERT_PINS,
        serializePins(pin(loadPins(), target, fp)),
      );
    } catch {}
  }

  /** 証明書を見せて、つなぐかを聞く。Esc で閉じたときもつながない */
  function askCert(
    target: string,
    verdict: Exclude<Verdict, "same">,
    fp: string,
    stored: string | undefined,
    info: CertInfo,
  ): Promise<boolean> {
    const changed = verdict === "changed";
    certDialog.classList.toggle("danger", changed);
    $<HTMLElement>("#cert-title").textContent = changed
      ? "証明書が前と違います"
      : "初めて接続する先です";
    $<HTMLElement>("#cert-lead").textContent = changed
      ? `${target} の証明書が、前に信頼したものと違います。PC で証明書を作り直したのでなければ、途中で誰かが通信を横取りしている(中間者攻撃)おそれがあります。接続すると、Windows の認証のやりとりをその相手に渡すことになります。`
      : `${target} の証明書は、このブラウザではまだ信頼していません。PC の証明書の指紋と同じか確かめてから接続してください。信頼すると覚えておき、次からは聞きません。`;
    const day = (d?: Date) => d?.toLocaleDateString() ?? "?";
    const rows: [string, string, boolean?][] = [["接続先", target]];
    if (info.commonName) rows.push(["名前(CN)", info.commonName]);
    if (info.notBefore || info.notAfter)
      rows.push([
        "有効期間",
        `${day(info.notBefore)} 〜 ${day(info.notAfter)}`,
      ]);
    if (changed && stored) rows.push(["前の SHA-256", stored, true]);
    rows.push([changed ? "今の SHA-256" : "SHA-256", fp, true]);
    $<HTMLElement>("#cert-info").replaceChildren(
      ...rows.flatMap(([k, v, mono]) => {
        const dt = document.createElement("dt");
        dt.textContent = k;
        const dd = document.createElement("dd");
        dd.textContent = v;
        if (mono) dd.className = "fingerprint";
        return [dt, dd];
      }),
    );
    certTrust.textContent = changed ? "置き換えて接続" : "信頼して接続";
    // 前と違うときの「置き換えて接続」は戻せない操作なので赤い字
    certTrust.className = changed ? "danger" : "";
    certDialog.returnValue = "";
    return new Promise((resolve) => {
      certDialog.addEventListener(
        "close",
        () => resolve(certDialog.returnValue === "trust"),
        { once: true },
      );
      certDialog.showModal();
      // 前と違うときは、やめるほうを選んでおく。Enter を押しただけではつながない
      (changed ? certCancel : certTrust).focus();
    });
  }

  // ---- 診断表示(ツールバーの「診断」) ----

  const diag = $<HTMLPreElement>("#diag");
  /** 直近のエラー(新しい順に 5 つまで) */
  const recentErrors: string[] = [];
  function noteError(text: string): void {
    recentErrors.unshift(`${new Date().toLocaleTimeString()} ${text}`);
    recentErrors.length = Math.min(recentErrors.length, 5);
  }

  window.addEventListener("error", (e) => noteError(e.message), { signal });
  window.addEventListener(
    "unhandledrejection",
    (e) => noteError(describe(e.reason)),
    { signal },
  );

  function diagText(
    client: RdpClient,
    gfx: GfxClient | undefined,
    workers: boolean,
    transport: string | undefined,
  ): string {
    // GFX を頼んでも、サーバーがチャネルを開かなければ旧来の描画のまま
    const mode: Mode = gfx?.active
      ? gfx.avcEnabled
        ? "avc"
        : "gfx"
      : "bitmap";
    const lines = [
      `mado ${version}  中継: ${transport ?? "-"}  方式: ${MODE_NAMES[mode]}  復号: ${workers ? "Worker" : "メインスレッド"}`,
      `画面 ${display.canvas.width}x${display.canvas.height}  表示 ${display.canvas.clientWidth}x${display.canvas.clientHeight}  低遅延の描画: ${display.lowLatency ? "使う" : "使わない"}  作り直し=${display.resizes} 解像度の変更=${sentResizes}`,
      `指: ${current?.channels.touch?.available ? "タッチ(MS-RDPEI)" : "マウスとホイール"}  最大 ${navigator.maxTouchPoints} 本`,
      `更新: ${
        Object.entries(client.stats)
          .map(([k, v]) => `${UPDATE_NAMES[Number(k)] ?? k}=${v}`)
          .join(" ") || "-"
      }`,
      // 間引き・捨てたは、RemoteFX のタイルと旧ビットマップの両方を数える
      `旧ビットマップ: 間引き=${client.decodeStats.coalesced} 捨てた=${client.decodeStats.skipped}`,
      bulkText(client),
      networkText(client.network),
    ];
    if (switches.length) lines.push("切り替え:", ...switches);
    if (gfx?.active)
      lines.push(
        `負荷: 遅延+${Math.round(gfx.latency.queued ?? 0)}ms  未描画 ${gfx.backlog}`,
        `GFX: バージョン=${gfx.confirmedVersion ?? "-"} ${Object.entries(
          gfx.stats,
        )
          .map(([k, v]) => `${k}=${Math.round(v)}`)
          .join(" ")} clear未対応=${gfx.clearUnsupported}`,
      );
    if (recentErrors.length) lines.push("エラー:", ...recentErrors);
    return lines.join("\n");
  }

  /** 診断を開いた瞬間に書くためのもの(つないでいる間だけ) */
  let diagNow: (() => void) | undefined;

  /** 開いている間だけ 1 秒ごとに書き直す */
  function watchDiag(text: () => string): () => void {
    diagNow = () => {
      diag.textContent = text();
    };
    const t = setInterval(() => {
      if (!diag.hidden) diag.textContent = text();
    }, 1000);
    return () => {
      clearInterval(t);
      diagNow = undefined;
      diag.hidden = true;
    };
  }

  /** キーを押して離す(Ctrl+Alt+Del のような組み合わせ用) */
  function tap(codes: string[]): void {
    const events: Uint8Array[] = [];
    for (const c of codes) {
      const ev = input.keyEvent(c, true);
      if (ev) events.push(ev);
    }
    for (const c of [...codes].reverse()) {
      const ev = input.keyEvent(c, false);
      if (ev) events.push(ev);
    }
    current?.client.sendInput(events);
  }

  toolbar.addEventListener(
    "click",
    (e) => {
      const action = (e.target as HTMLElement).closest("button")?.dataset
        .action;
      if (action === "ctrl-alt-del") tap(["ControlLeft", "AltLeft", "Delete"]);
      else if (action === "meta") tap(["MetaLeft"]);
      else if (action === "diag") {
        diag.hidden = !diag.hidden;
        if (!diag.hidden) diagNow?.();
      } else if (action === "fullscreen") {
        // バーも一緒に全画面に入れる(画面だけにすると、バーを呼び出せない)
        if (document.fullscreenElement) void document.exitFullscreen();
        else void document.documentElement.requestFullscreen();
      } else if (action === "disconnect") {
        current?.client.close();
        connecting?.abort();
      }
    },
    { signal },
  );

  // ---- クリップボード ----

  /** リモートでコピーされた文字列をブラウザのクリップボードに入れる。権限が無ければ何もしない */
  function writeClipboard(text: string): void {
    lastClipboard = text;
    void navigator.clipboard?.writeText(text).catch(() => {});
  }

  /** 画面にフォーカスが来たら、ブラウザのクリップボードの文字列をリモートへ知らせる。前と同じなら知らせない */
  function watchClipboard(canvas: HTMLElement, channels: Channels): () => void {
    const sync = async () => {
      try {
        const text = await navigator.clipboard.readText();
        if (text !== lastClipboard && !signal.aborted) {
          lastClipboard = text;
          channels.clipboard.setLocalText(text);
        }
      } catch {}
    };
    canvas.addEventListener("focus", sync);
    void sync();
    return () => canvas.removeEventListener("focus", sync);
  }

  // つないでいる間(一覧を隠している間)は、新しい版でも読み直さない
  return loginForm("rdp", run, () => home.hidden === true, signal);
};

export default (signal: AbortSignal) => rdpPage(signal);
