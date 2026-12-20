// Talos のダッシュボード(/talos/<名前>)。mado が Talos API(mTLS、talosconfig は mado の側)を読み、
// 画面の HTML を /ws/talos で送ってくる(server/Talos.cs の TalosRelay)。ここは同じ id の要素と差し替えるだけ。
// 送るのは最初の使い捨てのトークンだけ(読む先と鍵は mado.json で決まる)。電源の操作はバーのボタン(2 回押しで確定)

import { $, describe, newToken, toLogin } from "../page.ts";
import { TwoPress } from "../two-press.ts";

type PowerAction = {
  key: "shutdown" | "reboot";
  label: string;
  description: string;
};
const POWER: PowerAction[] = [
  {
    key: "shutdown",
    label: "シャットダウン",
    description: "Talos が止める準備をしてから電源を切ります",
  },
  {
    key: "reboot",
    label: "再起動",
    description: "Talos が止める準備をしてから再起動します",
  },
];

/** 閉じた直後に「もう一度開く」を受けない時間 */
const REOPEN_GUARD_MS = 500;
/** ログの行を残す数(ログごと。mado の TalosRelay.LogLines と同じ) */
const LOG_LINES = 500;

const root = $<HTMLElement>("#talos");
const target = root.dataset.target ?? "";
const status = $<HTMLElement>("#talos-status");
const reopen = $<HTMLButtonElement>("#talos-reopen");
/** 電源の操作を受け付けたあと。ノードが止まって読めなくなっても、バーの「受け付けました」を消さない */
let powerAccepted = false;
let powerBusy = false;

/** バーの状態の文。kind があれば頭にアイコン(style.css の .note) */
function note(text: string, kind?: string): void {
  status.textContent = text;
  if (kind) status.dataset.kind = kind;
  else delete status.dataset.kind;
}

const actions = $<HTMLElement>("#talos-actions");
const power = new TwoPress<PowerAction>(
  actions,
  status,
  note,
  (a) => a.key,
  (a) => void changePower(a),
);
// 止める準備はするが、ノードは止まる(戻せない)ので、乗せたときと 2 回目を待つ間は赤い字
actions.replaceChildren(
  ...POWER.map((a) => power.button(a, a.description, true)),
);
root.addEventListener("click", (e) => {
  const b = (e.target as HTMLElement).closest("button");
  if (!b) return;
  const action = POWER.find((a) => a.key === b.dataset.power);
  if (action) {
    if (!powerBusy) power.press(action);
    return;
  }
  // 別のボタンを押したら、電源の 2 回目の待ちは取り消す
  power.disarm(true);
  if (b === reopen) location.reload();
});

/** 2 回目で頼む。結果(受け付けた・失敗とその理由。文は mado が書く)をバーに出す */
async function changePower(action: PowerAction): Promise<void> {
  powerBusy = true;
  note(`${action.label}…`);
  try {
    const res = await fetch(
      `/api/talos/${encodeURIComponent(target)}/${action.key}`,
      { method: "POST", cache: "no-store" },
    );
    if (res.status === 401) toLogin();
    // 409(ほかの操作が動いている)も同じ形で返る
    if (!res.ok && res.status !== 409)
      throw new Error(`${await res.text()} (${res.status})`);
    const r = (await res.json()) as { ok: boolean; message: string };
    powerAccepted = r.ok;
    note(r.message, r.ok ? "ok" : "error");
  } catch (e) {
    note(`${action.label}できませんでした: ${describe(e)}`, "error");
  } finally {
    powerBusy = false;
  }
}

/** mado が書いた HTML を、同じ id の要素と差し替える。data-note はバーの文、data-append はログの行を足す */
function swap(html: string): void {
  const t = document.createElement("template");
  t.innerHTML = html;
  for (const el of [...t.content.children] as HTMLElement[]) {
    const old = document.getElementById(el.id);
    if (!old) continue;
    if (el.hasAttribute("data-note")) {
      if (!powerAccepted) note(el.textContent ?? "", el.dataset.kind);
    } else if (el.hasAttribute("data-append")) {
      // いちばん下を見ていたら、下に付いていく
      const atBottom = old.scrollHeight - old.scrollTop - old.clientHeight < 24;
      if (el.hasAttribute("data-reset")) old.replaceChildren();
      old.append(...el.children);
      while (old.childElementCount > LOG_LINES) old.firstElementChild?.remove();
      if (atBottom) old.scrollTop = old.scrollHeight;
    } else old.replaceWith(el);
  }
}

/**
 * 閉じたら「もう一度開く」(ページを読み直す)を出す。焦点を置くので、Enter でも開き直せる。
 * 閉じた直後は押せなくしておき、焦点も REOPEN_GUARD_MS あとに移す
 */
function ended(): void {
  $<HTMLElement>("#talos-stat").dataset.state = "stale";
  reopen.hidden = false;
  reopen.disabled = true;
  setTimeout(() => {
    reopen.disabled = false;
    reopen.focus();
  }, REOPEN_GUARD_MS);
}

try {
  const token = await newToken(target);
  const ws = new WebSocket(
    (root.dataset.ws ?? "").replace(/\/ws$/, "/ws/talos"),
  );
  await new Promise((resolve, reject) => {
    ws.addEventListener("open", resolve, { once: true });
    ws.addEventListener("error", () => reject(new Error("cannot open")), {
      once: true,
    });
  });
  ws.send(JSON.stringify({ token }));
  ws.addEventListener("message", (e) => {
    if (typeof e.data === "string") swap(e.data);
  });
  ws.addEventListener("close", (e) => {
    // 始められなかったときは、mado が閉じる前に理由の文を送ってくる
    if (/^(closed)?$/.test(e.reason) && !powerAccepted)
      note("ダッシュボードを閉じました");
    ended();
  });
} catch (e) {
  note(`ダッシュボードを開けませんでした: ${describe(e)}`, "error");
  ended();
}
