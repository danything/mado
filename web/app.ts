// 画面。web/rdp の RDP クライアントで、mado の /ws(RDCleanPath)を通して PC につなぐ。
// Windows のユーザー名とパスワードはブラウザの中の CredSSP で使う。mado のサーバーには届かない。
// 「この端末に保存する」を選んでつながったときだけ、ユーザー名とパスワードをこのブラウザの中に暗号化して置く(saved-login.ts)。
// 保存したものも mado のサーバーには送らない。

import { AmtAuthError } from "./amt/client.ts";
import { AmtView } from "./amt/view.ts";
import { autoHide } from "./autohide.ts";
import {
  CERT_PINS,
  decide,
  fingerprint,
  parsePins,
  pin,
  serializePins,
  type Verdict,
} from "./certpin.ts";
import { holdTab } from "./hold-tab.ts";
import { attachChannels, type Channels } from "./rdp/channels.ts";
import { RdpClient } from "./rdp/client.ts";
import { connect } from "./rdp/connect.ts";
import { LogonError } from "./rdp/credssp.ts";
import { type CertInfo, certInfo } from "./rdp/der.ts";
import { bindInput, Display, watchSize } from "./rdp/display.ts";
import { UPDATE } from "./rdp/fastpath.ts";
import { CanvasGfxOps, WebCodecsAvc } from "./rdp/gfx-canvas.ts";
import { avcSupport, GfxClient } from "./rdp/gfx.ts";
import * as input from "./rdp/input.ts";
import { createPool } from "./rdp/rfxpool.ts";
import {
  parseRemembered,
  remember,
  type Remembered,
  usernameFor,
} from "./remember.ts";
import { type LoginKind, LoginVault } from "./saved-login.ts";
import { watchStale } from "./stale.ts";
import { TalosView } from "./talos/view.ts";

/**
 * つなぐ先。rdp は Windows の PC、amt は Intel AMT(電源と SOL)、talos は Talos のダッシュボード(Talos API を mado が読む)。
 * talos は talos の先だけにある(notAfter は talosconfig の証明書の期限)。
 * agent はエージェントを入れた PC(type は rdp)。先に WebRTC で直接つなぐのを試す(docs/agent.md)
 */
type TargetInfo = {
  name: string;
  type: "rdp" | "amt" | "talos";
  talos?: { notAfter?: string };
  agent?: boolean;
};

type SessionInfo = {
  name: string;
  version: string;
  targets: TargetInfo[];
  ws: string;
  /** WebTransport の URL。サーバーが UDP で待っているときだけある */
  wt?: string;
  /** エージェントの先の WebRTC に使う STUN。エージェントの先があるときだけある */
  stun?: string[];
};

const $ = <T extends HTMLElement>(sel: string) =>
  document.querySelector(sel) as T;
const home = $<HTMLElement>("#home");
const form = $<HTMLFormElement>("#login");
const status = $<HTMLElement>("#status");
const toolbar = $<HTMLElement>("#toolbar");
const screen = $<HTMLElement>("#screen");
const field = (name: string) =>
  form.elements.namedItem(name) as HTMLInputElement | HTMLSelectElement;

/** 前回のつなぐ先と、つなぐ先ごとのユーザー名(remember.ts)。パスワードはここには置かない(保存するときは saved-login.ts) */
const REMEMBER = "mado:last";

async function getJson<T>(url: string): Promise<T> {
  const res = await fetch(url, { cache: "no-store" });
  if (res.status === 401) {
    location.href = `/login?to=${encodeURIComponent(location.pathname)}`;
    throw new Error("login required");
  }
  if (!res.ok) throw new Error(`${url} (${res.status})`);
  return res.json();
}

const session = await getJson<SessionInfo>("/api/session");
$<HTMLElement>("#who").textContent = `${session.name} でログイン中`;
$<HTMLElement>("#version").textContent = `mado ${session.version}`;
/** 種類は事実なので、札にせず控えた字で添える */
const KIND_NAMES = {
  rdp: "RDP",
  amt: "AMT・電源と SOL",
  talos: "Talos・ダッシュボード",
} as const;
const targetList = $<HTMLElement>("#target-field");
targetList.replaceChildren(
  ...session.targets.map((t) => {
    const label = document.createElement("label");
    label.className = "target";
    const radio = document.createElement("input");
    radio.type = "radio";
    radio.name = "target";
    radio.value = t.name;
    const name = document.createElement("span");
    name.className = "name";
    name.textContent = t.name;
    const kind = document.createElement("span");
    kind.className = "kind";
    kind.textContent = KIND_NAMES[t.type] ?? t.type;
    label.append(radio, name, kind);
    return label;
  }),
);
// つなぐ先が 1 つなら選ぶ欄は出さない
targetList.hidden = session.targets.length < 2;
const targetRadios = () =>
  [...targetList.querySelectorAll("input[name=target]")] as HTMLInputElement[];
const selected = (): TargetInfo =>
  session.targets.find(
    (t) => t.name === targetRadios().find((r) => r.checked)?.value,
  ) ?? (session.targets[0] as TargetInfo);
let remembered: Remembered = { usernames: {} };
try {
  remembered = parseRemembered(localStorage.getItem(REMEMBER));
} catch {}
{
  const start =
    session.targets.find((t) => t.name === remembered.target) ??
    session.targets[0];
  for (const r of targetRadios()) r.checked = r.value === start?.name;
}

// ---- ユーザー名とパスワードの保存(saved-login.ts) ----
// 「この端末に保存する」を選んでつながったときだけ、つなぐ先と種類(AMT / RDP)ごとに、このブラウザの中に暗号化して置く。
// 保存があれば欄に入れておく。つなぐのは今までどおりボタンを押したときだけ(自動ではつながない。AMT は続けて間違えると締め出すため)。

const saveField = $<HTMLElement>("#save-field");
const saveBox = field("save") as HTMLInputElement;
const forget = $<HTMLButtonElement>("#forget");
const saveNote = $<HTMLElement>("#save-note");
/** 保存の場所。IndexedDB か WebCrypto が使えないブラウザでは undefined で、チェックを出さない(つなぐのは今までどおり) */
const vault = await LoginVault.open();
/** 保存するときの種類。入れるものが無い先(Talos)には無い */
const kindOf = (t: TargetInfo): LoginKind | undefined =>
  t.type === "talos" ? undefined : t.type;
// 一覧に無くなった先の保存は残さない
void vault
  ?.prune(
    session.targets.flatMap((t): [LoginKind, string][] => {
      const kind = kindOf(t);
      return kind ? [[kind, t.name]] : [];
    }),
  )
  .catch(() => {});
/** 欄に入れた保存の中身。そのまま送ったか(保存したもので断られたか)と、ほかの先に持ち越さないために覚える */
let filled: { username: string; password: string } | undefined;
let showSeq = 0;

/**
 * 選んでいる先の保存を読んで、欄とチェックに映す。保存があればチェックを入れ、「保存を消去」を出す。
 * withPassword が false なら欄には入れない(保存したもので断られた直後。同じものをもう一度送らせない)
 */
async function showSaved(withPassword = true): Promise<void> {
  const t = selected();
  const kind = kindOf(t);
  const seq = ++showSeq;
  // 前の先の保存を入れたままなら、ほかの先に持ち越さない
  if (filled && field("password").value === filled.password)
    field("password").value = "";
  filled = undefined;
  saveField.hidden = !vault || !kind;
  saveBox.checked = false;
  forget.hidden = true;
  if (!vault || !kind) return;
  const saved = await vault.load(kind, t.name).catch(() => undefined);
  // 読んでいる間に選び直していたら、そちらに任せる
  if (seq !== showSeq || !saved) return;
  saveBox.checked = true;
  forget.hidden = false;
  // 読んでいる間に打ち始めていたら、上書きしない
  if (!withPassword || field("password").value !== "") return;
  field("username").value = saved.username;
  field("password").value = saved.password;
  filled = saved;
}

forget.addEventListener("click", async () => {
  const t = selected();
  const kind = kindOf(t);
  if (!vault || !kind) return;
  try {
    await vault.remove(kind, t.name);
  } catch {
    setNote(saveNote, "保存を消去できませんでした", "error");
    return;
  }
  await showSaved();
  setNote(saveNote, "保存を消去しました", "ok");
});

/**
 * つながったあとに 1 度だけ、チェックに合わせて保存する(入っていなければ、前の保存を消す)。
 * つながる前には保存しない(違うパスワードを保存しない)。settled は、保存が終わるのを待つ
 */
function keeper(kind: LoginKind, login: Login, save: boolean) {
  let done: Promise<void> | undefined;
  const run = async () => {
    if (!vault) return;
    try {
      if (save)
        await vault.save(kind, login.target, {
          username: login.username,
          password: login.password,
        });
      else await vault.remove(kind, login.target);
    } catch {
      if (save) setNote(saveNote, "パスワードを保存できませんでした", "warn");
    }
  };
  return {
    connected: () => void (done ??= run()),
    settled: () => done ?? Promise.resolve(),
  };
}
type Keeper = ReturnType<typeof keeper>;

/**
 * つなぎ終わって(またはつなげずに)つなぐ前の画面に戻るとき。パスワードの欄を空にして、保存があれば入れ直す。
 * 保存したものをそのまま送って認証を断られたときは入れ直さず、入力し直すか保存を消せるようにする
 */
async function backToLogin(keep: Keeper, rejected: boolean): Promise<void> {
  await keep.settled();
  field("password").value = "";
  if (rejected)
    setNote(
      saveNote,
      "保存したパスワードでは認証できませんでした。入力し直すか、保存を消去してください",
      "warn",
    );
  await showSaved(!rejected);
  if (rejected) field("password").focus();
}

// ログアウト(/logout)は mado のセッションを消す。この端末を使い終えるときなので、保存したパスワードと鍵も消してから移る。
// 消せなくても(2 秒待って)ログアウトはする
$<HTMLAnchorElement>("#logout").addEventListener("click", (e) => {
  if (!vault) return;
  e.preventDefault();
  void Promise.race([
    vault.clear().catch(() => {}),
    new Promise((r) => setTimeout(r, 2000)),
  ]).then(() => {
    location.href = "/logout";
  });
});

// つなぐ先を選び直したら、欄の名前と、その先で前に使ったユーザー名にする。
// AMT のユーザー名は Windows のものと別なので、使ったことのない AMT の先では admin にする。
// Talos のダッシュボードは入れるものが無い(鍵は mado の PC にある)ので、欄を隠す
const onTarget = () => {
  const t = selected();
  const amt = t.type === "amt";
  const talos = t.type === "talos";
  for (const name of ["username", "password"]) {
    $<HTMLElement>(`#${name}-field`).hidden = talos;
    // 隠した欄は required でも送れるように、使わないことにする
    field(name).disabled = talos;
  }
  $<HTMLElement>("#username-label").textContent = amt
    ? "AMT のユーザー名"
    : "Windows のユーザー名";
  $<HTMLElement>("#password-label").textContent = amt
    ? "AMT のパスワード"
    : "パスワード";
  (form.querySelector("button[type=submit]") as HTMLElement).textContent =
    amt || talos ? "開く" : "接続";
  setNote(saveNote, "");
  // 保存があれば、下で入れたユーザー名のあとから、保存したユーザー名とパスワードを入れる
  void showSaved();
  if (talos) return;
  const u = amt
    ? (remembered.usernames[t.name] ?? "admin")
    : usernameFor(remembered, t.name);
  if (u !== undefined) field("username").value = u;
};
onTarget();
targetList.addEventListener("change", onTarget);
home.hidden = false;

const display = new Display(screen);

/** つながるまで待つ時間。CredSSP、ライセンス、同期までを含む */
const CONNECT_TIMEOUT_MS = 30_000;

let current: { client: RdpClient; channels: Channels } | undefined;
/** 窓の大きさが変わって、解像度の変更をサーバーへ送った回数(診断用) */
let sentResizes = 0;

// mado が更新されたら、開いたままのページも新しいスクリプトに読み直す(stale.ts)。
// 読み直してよいのは、一覧を出していて、入れかけたパスワードが無いとき(保存したものは読み直しても入る)
watchStale({
  loaded: session.version,
  fetchVersion: async () => {
    const res = await fetch("/api/session", { cache: "no-store" });
    return res.ok ? ((await res.json()) as SessionInfo).version : undefined;
  },
  idle: () => {
    const password = field("password").value;
    return (
      current === undefined &&
      !home.hidden &&
      form.querySelector("button[type=submit]")?.getAttribute("aria-busy") !==
        "true" &&
      (password === "" || password === filled?.password)
    );
  },
  reload: () => location.reload(),
  notify: (latest) => {
    $<HTMLElement>("#version").textContent =
      `mado ${session.version}(${latest} が出ています。ページを読み直すと切り替わります)`;
  },
});
/** つないでいる最中の取り消し用 */
let connecting: AbortController | undefined;
/** ブラウザのクリップボードとリモートの間で最後にやりとりした文字列。同じ文字列が行き来しないように覚えておく */
let lastClipboard: string | undefined;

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

/** つないだ相手と認証の情報。つなぎ直しに使う。保存するのは「この端末に保存する」を選んだときだけ(keeper) */
type Login = {
  target: string;
  username: string;
  password: string;
};

/** 1 回のつなぎの終わり方。fallback があれば、その方式でつなぎ直す */
type SessionEnd = {
  message: string;
  fallback?: Mode;
  error?: boolean;
  /** 認証を断られた(rdp/credssp.ts の LogonError) */
  rejected?: boolean;
};

/** 方式を切り替えた記録(診断用) */
const switches: string[] = [];

form.addEventListener("submit", async (e) => {
  e.preventDefault();
  const target = selected();
  const submit = form.querySelector("button[type=submit]") as HTMLButtonElement;
  if (target.type === "talos") {
    if (submit.getAttribute("aria-busy") === "true") return;
    remembered = { ...remembered, target: target.name };
    try {
      localStorage.setItem(REMEMBER, JSON.stringify(remembered));
    } catch {}
    submit.setAttribute("aria-busy", "true");
    await openTalos(target);
    submit.removeAttribute("aria-busy");
    return;
  }
  const login: Login = {
    target: target.name,
    username: field("username").value,
    password: field("password").value,
  };
  // AMT のユーザー名は、RDP の先の既定(最後に使ったユーザー名)にはしない
  remembered =
    target.type === "amt"
      ? {
          ...remembered,
          target: login.target,
          usernames: {
            ...remembered.usernames,
            [login.target]: login.username,
          },
        }
      : remember(remembered, login.target, login.username);
  try {
    localStorage.setItem(REMEMBER, JSON.stringify(remembered));
  } catch {}
  // つないでいる途中に Enter でもう一度送られても、二つ目はつながない
  if (submit.getAttribute("aria-busy") === "true") return;
  submit.setAttribute("aria-busy", "true");
  setNote(saveNote, "");
  const keep = keeper(target.type, login, saveBox.checked);
  // 保存したものをそのまま送るのか。断られたら入れ直さない(backToLogin)
  const usedSaved =
    filled?.username === login.username && filled.password === login.password;
  if (target.type === "amt") {
    const rejected = (await openAmt(login, keep)) === "rejected";
    submit.removeAttribute("aria-busy");
    await backToLogin(keep, rejected && usedSaved);
    return;
  }
  // 全画面にすると Ctrl+T・Ctrl+W なども接続先へ送れる(hold-tab.ts)。押した直後でないと断られるので、つなぐ前に入る
  void document.documentElement.requestFullscreen?.().catch(() => {});
  setNote(status, "接続しています…");
  switches.length = 0;
  // H.264 は、ブラウザが復号できるときだけ頼む
  const avc = await avcSupport();
  let mode: Mode = avc ? "avc" : "gfx";
  let rejected = false;
  for (;;) {
    const end = await runSession(login, mode, avc?.hardware === true, keep);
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
  current = undefined;
  display.clear();
  if (document.fullscreenElement)
    void document.exitFullscreen().catch(() => {});
  submit.removeAttribute("aria-busy");
  toolbar.hidden = true;
  screen.classList.add("idle");
  home.hidden = false;
  await backToLogin(keep, rejected && usedSaved);
});

/** 中継の使い捨てのトークン。つなぐ直前に取る */
const newToken = async (target: string) =>
  (
    await getJson<{ token: string }>(
      `/api/token?target=${encodeURIComponent(target)}`,
    )
  ).token;

/** Talos のダッシュボードを開いて、閉じるまで待つ。入れるものは無いので、押したらすぐ開く */
async function openTalos(target: TargetInfo): Promise<void> {
  const view = new TalosView(target, {
    ws: session.ws,
    newToken,
    power: async (name, action) => {
      const res = await fetch(
        `/api/talos/${encodeURIComponent(name)}/${action}`,
        { method: "POST", cache: "no-store" },
      );
      if (res.status === 401) {
        location.href = `/login?to=${encodeURIComponent(location.pathname)}`;
        throw new Error("ログインし直してください");
      }
      // 409(ほかの操作が動いている)も同じ形で返る
      if (!res.ok && res.status !== 409)
        throw new Error(`${await res.text()} (${res.status})`);
      return res.json();
    },
  });
  // 押したらすぐ画面を入れ替える(端末の読み込みを待つ間も一覧を残さない)
  setNote(status, "");
  home.hidden = true;
  try {
    await view.open();
  } catch (err) {
    home.hidden = false;
    setNote(
      status,
      `ダッシュボードを開けませんでした: ${describe(err)}`,
      "error",
    );
    return;
  }
  await view.wait();
  home.hidden = false;
}

/**
 * AMT の画面を開いて、閉じるまで待つ。最初に電源の状態を読んで、ユーザー名とパスワードを確かめる。
 * AMT に断られたら "rejected"(AMT は続けて間違えると締め出すので、同じものをもう一度は試さない)
 */
async function openAmt(
  login: Login,
  keep: Keeper,
): Promise<"closed" | "rejected" | "failed"> {
  setNote(status, "AMT に接続しています…");
  const view = new AmtView(login, { ws: session.ws, newToken });
  try {
    await view.open();
  } catch (err) {
    setNote(
      status,
      err instanceof AmtAuthError
        ? "AMT のユーザー名かパスワードが違います。続けて間違えると、AMT がしばらく受け付けなくなります"
        : `AMT に接続できませんでした: ${describe(err)}`,
      "error",
    );
    return err instanceof AmtAuthError ? "rejected" : "failed";
  }
  // 電源の状態を読めた = ユーザー名とパスワードが合っていた
  keep.connected();
  setNote(status, "");
  home.hidden = true;
  await view.wait();
  home.hidden = false;
  return "closed";
}

async function runSession(
  login: Login,
  mode: Mode,
  hardware: boolean,
  keep: Keeper,
): Promise<SessionEnd> {
  const stops: (() => void)[] = [];
  try {
    // トークンは使い捨てで寿命が短いので、つなぐ直前に取る。つなぐ先はトークンに入っていて、サーバーが決める
    const token = await newToken(login.target);
    // 画面の場所を表示してから大きさを測る。clientHeight を読んだ時点でレイアウトが決まる。
    // RDP の解像度は窓の大きさそのまま。混んでいたら、つないだあとで下げる
    home.hidden = true;
    toolbar.hidden = false;
    stops.push(autoHide(toolbar).stop);
    $<HTMLElement>("#current").textContent = login.target;
    screen.classList.remove("idle");
    const width = screen.clientWidth || innerWidth;
    const height = screen.clientHeight || innerHeight;
    const abort = new AbortController();
    connecting = abort;
    let timer = setTimeout(() => abort.abort(), CONNECT_TIMEOUT_MS);
    const rdp = await connect({
      // 証明書を利用者に見せている間は時間切れにしない。確かめ終わったら、そこから数え直す
      checkCert: async (cert) => {
        clearTimeout(timer);
        await verifyCert(login.target, cert);
        timer = setTimeout(() => abort.abort(), CONNECT_TIMEOUT_MS);
      },
      url: session.ws,
      wt: session.wt,
      // エージェントの先は、先に WebRTC で直接つなぐのを試す。だめなら上の mado の中継
      rtc: session.targets.find((t) => t.name === login.target)?.agent
        ? {
            url: `/api/rtc/${encodeURIComponent(login.target)}`,
            stun: session.stun ?? [],
          }
        : undefined,
      token,
      newToken: () => newToken(login.target),
      destination: login.target,
      username: login.username,
      password: login.password,
      keyboardLayout: await detectKeyboardLayout(),
      width: even(width),
      height,
      signal: abort.signal,
      gfx: mode !== "bitmap",
    }).finally(() => {
      clearTimeout(timer);
      connecting = undefined;
    });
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
    for (const stop of stops) stop();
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
// 証明書の窓と、AMT の操作を確かめる窓。押したボタンの value で閉じる
for (const d of [certDialog, $<HTMLDialogElement>("#confirm")])
  d.addEventListener("click", (e) => {
    const b = (e.target as HTMLElement).closest("button");
    if (b) d.close(b.value);
  });

function loadPins() {
  try {
    return parsePins(localStorage.getItem(CERT_PINS));
  } catch {
    return {};
  }
}

/**
 * つなぐ先の証明書を確かめる。覚えた指紋と同じなら何も聞かない。はじめての先や、前と違うときは画面で聞き、
 * 信頼されたら覚える。断られたら例外にして、CredSSP に進まない(ユーザー名とパスワードは使わない)
 */
async function verifyCert(target: string, cert: Uint8Array): Promise<void> {
  const fp = await fingerprint(cert);
  const stored = loadPins()[target];
  const verdict = decide(stored, fp);
  if (verdict === "same") return;
  if (!(await askCert(target, verdict, fp, stored, certInfo(cert))))
    throw new Error("証明書を信頼しませんでした");
  try {
    localStorage.setItem(CERT_PINS, serializePins(pin(loadPins(), target, fp)));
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
    rows.push(["有効期間", `${day(info.notBefore)} 〜 ${day(info.notAfter)}`]);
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

window.addEventListener("error", (e) => noteError(e.message));
window.addEventListener("unhandledrejection", (e) =>
  noteError(describe(e.reason)),
);

/** Fast-Path の更新の種類の名前(fastpath.ts の UPDATE から) */
const UPDATE_NAMES: Record<number, string> = Object.fromEntries(
  Object.entries(UPDATE).map(([name, code]) => [code, name.toLowerCase()]),
);

function diagText(
  client: RdpClient,
  gfx: GfxClient | undefined,
  workers: boolean,
  transport: string | undefined,
): string {
  // GFX を頼んでも、サーバーがチャネルを開かなければ旧来の描画のまま
  const mode: Mode = gfx?.active ? (gfx.avcEnabled ? "avc" : "gfx") : "bitmap";
  const lines = [
    `mado ${session.version}  中継: ${transport ?? "-"}  方式: ${MODE_NAMES[mode]}  復号: ${workers ? "Worker" : "メインスレッド"}`,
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

toolbar.addEventListener("click", (e) => {
  const action = (e.target as HTMLElement).closest("button")?.dataset.action;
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
});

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
      if (text !== lastClipboard) {
        lastClipboard = text;
        channels.clipboard.setLocalText(text);
      }
    } catch {}
  };
  canvas.addEventListener("focus", sync);
  void sync();
  return () => canvas.removeEventListener("focus", sync);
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

/** 状態の文を出す。kind が error / ok / warn なら頭にアイコンを付ける(style.css の .note) */
function setNote(
  el: HTMLElement,
  text: string,
  kind?: "error" | "ok" | "warn",
): void {
  el.textContent = text;
  if (kind) el.dataset.kind = kind;
  else delete el.dataset.kind;
}

function describe(err: unknown): string {
  return err instanceof Error ? err.message : String(err);
}
