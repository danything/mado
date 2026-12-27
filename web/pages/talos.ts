// Talos のダッシュボード(/talos/<名前>)。mado が Talos API(mTLS、talosconfig は mado の側)を読み、
// 値(文は書いたもの)を /ws/talos で送ってくる(server/Talos.cs の TalosRelay)。ここはページの決まった所に入れるだけ(bind)。
// 送るのは最初の使い捨てのトークンだけ(読む先と鍵は mado.json で決まる)。電源の操作はバーのボタン(2 回押しで確定)

import { bind, type Values } from "../bind.ts";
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

/** /ws/talos で来るもの(server/Slices/Pages.cs の DashMessage)。どれか 1 つが入る */
type DashMessage = {
  note?: { text: string; kind?: string };
  stat?: Values;
  log?: { source: string; lines: string[]; reset: boolean };
};

export default async (signal: AbortSignal) => {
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
  root.addEventListener(
    "click",
    (e) => {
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
    },
    { signal },
  );

  /** 2 回目で頼む。結果(受け付けた・失敗とその理由。文は mado が書く)をバーに出す */
  async function changePower(action: PowerAction): Promise<void> {
    powerBusy = true;
    note(`${action.label}…`);
    try {
      const res = await fetch(
        `/api/talos/${encodeURIComponent(target)}/${action.key}`,
        { method: "POST", cache: "no-store" },
      );
      if (signal.aborted) return;
      if (res.status === 401) toLogin();
      // 409(ほかの操作が動いている)も同じ形で返る
      if (!res.ok && res.status !== 409)
        throw new Error(`${await res.text()} (${res.status})`);
      const r = (await res.json()) as { ok: boolean; message: string };
      if (signal.aborted) return;
      powerAccepted = r.ok;
      note(r.message, r.ok ? "ok" : "error");
    } catch (e) {
      if (signal.aborted) return;
      note(`${action.label}できませんでした: ${describe(e)}`, "error");
    } finally {
      powerBusy = false;
    }
  }

  /** ログの行を足す。いちばん下を見ていたら、下に付いていく */
  function append(log: NonNullable<DashMessage["log"]>): void {
    const pre = document.getElementById(`talos-log-${log.source}`);
    if (!pre) return;
    const atBottom = pre.scrollHeight - pre.scrollTop - pre.clientHeight < 24;
    if (log.reset) pre.replaceChildren();
    for (const line of log.lines) {
      const s = document.createElement("span");
      s.textContent = line;
      pre.append(s);
    }
    while (pre.childElementCount > LOG_LINES) pre.firstElementChild?.remove();
    if (atBottom) pre.scrollTop = pre.scrollHeight;
  }

  function receive(m: DashMessage): void {
    if (m.note && !powerAccepted) note(m.note.text, m.note.kind);
    if (m.stat) bind($<HTMLElement>("#talos-stat"), m.stat);
    if (m.log) append(m.log);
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
      if (signal.aborted) return;
      reopen.disabled = false;
      reopen.focus();
    }, REOPEN_GUARD_MS);
  }

  // 離れたら、その場で閉じて、開いたときの画面に戻す
  const first = { text: status.textContent ?? "", kind: status.dataset.kind };
  let ws: WebSocket | undefined;
  signal.addEventListener("abort", () => {
    ws?.close();
    power.dispose();
    actions.replaceChildren();
    reopen.hidden = true;
    note(first.text, first.kind);
    $<HTMLElement>("#talos-stat").dataset.state = "loading";
    for (const pre of root.querySelectorAll(".talos-logs pre"))
      pre.replaceChildren();
  });

  try {
    const token = await newToken(target, signal);
    if (signal.aborted) return;
    const socket = new WebSocket(
      (root.dataset.ws ?? "").replace(/\/ws$/, "/ws/talos"),
    );
    ws = socket;
    await new Promise((resolve, reject) => {
      socket.addEventListener("open", resolve, { once: true });
      socket.addEventListener("error", () => reject(new Error("cannot open")), {
        once: true,
      });
    });
    if (signal.aborted) return;
    socket.send(JSON.stringify({ token }));
    socket.addEventListener("message", (e) => {
      if (typeof e.data === "string" && !signal.aborted)
        receive(JSON.parse(e.data) as DashMessage);
    });
    socket.addEventListener("close", (e) => {
      if (signal.aborted) return;
      // 始められなかったときは、mado が閉じる前に理由の文を送ってくる
      if (/^(closed)?$/.test(e.reason) && !powerAccepted)
        note("ダッシュボードを閉じました");
      ended();
    });
  } catch (e) {
    if (signal.aborted) return;
    note(`ダッシュボードを開けませんでした: ${describe(e)}`, "error");
    ended();
  }
};
