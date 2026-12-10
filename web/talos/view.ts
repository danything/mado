// Talos のダッシュボードの画面。つなぐ先の一覧で talos の先を選んで「開く」と、画面いっぱいにノードの様子を出す。
// 上の常に出ているバーに名前・種類・状態の文・電源の操作(2 回押しで確定)・「閉じる」。下は mado が Talos API から読んだ値を並べるだけ。
// AMT と違ってこの画面で入れるものは無い(鍵は mado の側にあり、mado.json で決まる)。
// 見た目は docs/design.md: 塗らない。強弱は順位(大きさと並ぶ順)。主の色は線と淡い光だけ。動きは CSS の opacity と transform だけ。

import { TwoPress } from "../two-press.ts";
import {
  DashboardSession,
  expiryNote,
  explainDashboardError,
  explainPowerResult,
  explainTalosError,
  formatBytes,
  formatPercent,
  formatUptime,
  LogBuffer,
  rankServices,
  serviceTrouble,
  TALOS_POWER,
  type TalosMessage,
  type TalosPowerAction,
  type TalosPowerResult,
  type TalosStat,
} from "./dashboard.ts";

export type TalosTarget = {
  name: string;
  /** notAfter は talosconfig の証明書の期限 */
  talos?: { notAfter?: string };
};

export type TalosDeps = {
  /** /api/token を取る(使い捨ての中継のトークン) */
  newToken: (target: string) => Promise<string>;
  /** /ws の URL。ダッシュボードはその隣の /ws/talos */
  ws: string;
  /** 電源の操作を頼む(POST /api/talos/<名前>/<操作>) */
  power: (
    target: string,
    action: TalosPowerAction["key"],
  ) => Promise<TalosPowerResult>;
};

const $ = <T extends HTMLElement>(sel: string) =>
  document.querySelector(sel) as T;

/** 閉じた直後に「もう一度開く」を受けない時間 */
const REOPEN_GUARD_MS = 500;
/** ログを画面に書き出すまで溜める時間(Dmesg は最初に何千行も 1 行ずつ届く) */
const LOG_FLUSH_MS = 100;

/** 要素を作る小さな道具 */
function el<K extends keyof HTMLElementTagNameMap>(
  tag: K,
  text?: string,
  cls?: string,
): HTMLElementTagNameMap[K] {
  const e = document.createElement(tag);
  if (text !== undefined) e.textContent = text;
  if (cls) e.className = cls;
  return e;
}

export class TalosView {
  private readonly root = $<HTMLElement>("#talos");
  private readonly dashEl = $<HTMLElement>("#talos-dash");
  private readonly status = $<HTMLElement>("#talos-status");
  private readonly reopenButton = $<HTMLButtonElement>("#talos-reopen");
  private readonly actions = $<HTMLElement>("#talos-actions");
  /** 電源のボタン。open で作る */
  private power?: TwoPress<TalosPowerAction>;
  /** 電源の操作を頼んでいる間。その間は電源のボタンを受けない */
  private powerBusy = false;
  private dash?: DashboardSession;
  private connecting = false;
  private opened = false;
  /** 電源の操作を受け付けたあと。ノードが止まって読めなくなっても、バーの「受け付けました」を消さない */
  private powerAccepted = false;
  /** 最後にバーに出した読めない理由(同じ理由で 5 秒ごとにバーの文を書き換えない) */
  private lastError = "";
  private reopenTimer?: ReturnType<typeof setTimeout>;
  private logTimer?: ReturnType<typeof setTimeout>;
  private readonly logs = {
    kernel: new LogBuffer(),
    machined: new LogBuffer(),
  };
  /** 画面に書き出したログの版(LogBuffer.version) */
  private readonly logShown = { kernel: -1, machined: -1 };
  private closed?: () => void;

  constructor(
    private readonly target: TalosTarget,
    private readonly deps: TalosDeps,
  ) {}

  /** 画面を出して、すぐダッシュボードを開く */
  async open(): Promise<void> {
    $<HTMLElement>("#talos-name").textContent = this.target.name;
    this.showExpiry();
    this.reopenButton.hidden = true;
    const power = new TwoPress<TalosPowerAction>(
      this.actions,
      this.status,
      (text, kind) => this.note(text, kind),
      (a) => a.key,
      (a) => void this.changePower(a),
    );
    this.power = power;
    // 止める準備はするが、ノードは止まる(戻せない)ので、乗せたときと 2 回目を待つ間は赤い字
    this.actions.replaceChildren(
      ...TALOS_POWER.map((a) => power.button(a, a.description, true)),
    );
    this.clear();
    this.root.hidden = false;
    this.opened = true;
    this.root.addEventListener("click", this.onClick);
    void this.connect();
  }

  /** 閉じるまで待つ */
  wait(): Promise<void> {
    return new Promise((r) => {
      this.closed = r;
    });
  }

  private onClick = (e: Event) => {
    const b = (e.target as HTMLElement).closest("button");
    if (!b) return;
    if (b.dataset.power) {
      const action = TALOS_POWER.find((a) => a.key === b.dataset.power);
      if (action && !this.powerBusy) this.power?.press(action);
      return;
    }
    // 別のボタンを押したら、電源の 2 回目の待ちは取り消す
    this.power?.disarm(true);
    if (b.dataset.talos === "reopen") void this.connect();
    else if (b.dataset.talos === "close") this.close();
  };

  /** 2 回目で頼む。結果(受け付けた・失敗とその理由)をバーの状態の文に出す */
  private async changePower(action: TalosPowerAction): Promise<void> {
    this.powerBusy = true;
    this.note(`${action.label}…`);
    try {
      const r = await this.deps.power(this.target.name, action.key);
      const { text, kind } = explainPowerResult(action, r);
      this.powerAccepted = r.ok;
      this.note(text, kind);
    } catch (e) {
      this.note(
        `${action.label}できませんでした: ${e instanceof Error ? e.message : String(e)}`,
        "error",
      );
    } finally {
      this.powerBusy = false;
    }
  }

  /** /ws/talos につなぐ。mado が Talos API を読んで流してくる */
  private async connect(): Promise<void> {
    if (!this.opened || this.dash || this.connecting) return;
    this.connecting = true;
    clearTimeout(this.reopenTimer);
    this.reopenButton.hidden = true;
    this.reopenButton.disabled = false;
    // 開き直したら、前の電源の操作の結果は消す
    this.powerAccepted = false;
    this.showExpiry();
    this.dashEl.dataset.state = "loading";
    try {
      const token = await this.deps.newToken(this.target.name);
      const dash = await DashboardSession.open(
        this.deps.ws.replace(/\/ws$/, "/ws/talos"),
        token,
      );
      if (!this.opened) {
        // 開いている間に閉じられた
        dash.close();
        return;
      }
      this.dash = dash;
      dash.onMessage = (m) => this.receive(m);
      void dash.done.then((reason) => {
        if (this.dash !== dash) return;
        this.dash = undefined;
        this.dashEl.dataset.state = "stale";
        if (!this.powerAccepted) {
          const text = explainDashboardError(reason);
          if (/^closed$|^$/.test(reason)) this.note(text);
          else this.note(text, "error");
        }
        this.ended();
      });
    } catch (e) {
      if (!this.opened) return;
      this.note(
        `ダッシュボードを開けませんでした: ${e instanceof Error ? e.message : String(e)}`,
        "error",
      );
      this.dashEl.dataset.state = "stale";
      this.ended();
    } finally {
      this.connecting = false;
    }
  }

  private receive(m: TalosMessage): void {
    if (m.t === "stat") {
      // 読めるようになったときだけバーの文を戻す(2 回押しの途中の文などを 2 秒ごとに消さない)
      const was = this.dashEl.dataset.state;
      this.dashEl.dataset.state = "live";
      this.render(m);
      if (was !== "live" && !this.powerAccepted) this.showExpiry();
      return;
    }
    if (m.t === "log") {
      this.logs[m.source].push(m);
      this.logTimer ??= setTimeout(() => this.flushLogs(), LOG_FLUSH_MS);
      return;
    }
    // 読めない間は、最後に読めた値を薄く残す。mado は読み直し続ける
    const was = this.dashEl.dataset.state;
    this.dashEl.dataset.state = "stale";
    const text = explainTalosError(m.reason, m.detail);
    if (!this.powerAccepted && (was !== "stale" || text !== this.lastError)) {
      this.lastError = text;
      this.note(text, "error");
    }
  }

  /** 中身を書き換える。値は textContent でだけ入れる(Talos から来た文を HTML として読まない) */
  private render(s: TalosStat): void {
    $<HTMLElement>("#talos-host").textContent = s.hostname ?? "—";
    $<HTMLElement>("#talos-version").textContent = s.version
      ? `Talos ${s.version}`
      : "";
    $<HTMLElement>("#talos-uptime").textContent =
      s.boot !== undefined ? `稼働 ${formatUptime(s.now - s.boot)}` : "";

    const cpu = s.cpu;
    this.meter(
      "#talos-cpu",
      cpu?.usage,
      formatPercent(cpu?.usage),
      cpu
        ? `${cpu.cores} コア・ユーザー ${formatPercent(cpu.user)}・システム ${formatPercent(cpu.system)}・I/O 待ち ${formatPercent(cpu.iowait)}`
        : "",
    );
    const mem = s.memory;
    this.meter(
      "#talos-mem",
      mem ? (mem.used / mem.total) * 100 : undefined,
      mem ? `${formatBytes(mem.used)} / ${formatBytes(mem.total)}` : "—",
      mem
        ? `空き ${formatBytes(mem.available)}・キャッシュ ${formatBytes(mem.cached)}`
        : "",
    );
    $<HTMLElement>("#talos-load").textContent = s.load
      ? s.load.map((v) => v.toFixed(2)).join("  ")
      : "—";
    $<HTMLElement>("#talos-procs").textContent = s.procs
      ? `${s.procs.total ?? "—"}(実行中 ${s.procs.running})`
      : "—";

    const services = $<HTMLElement>("#talos-services");
    services.replaceChildren(
      ...rankServices(s.services ?? []).map((sv) => {
        const li = el("li");
        if (serviceTrouble(sv)) li.dataset.trouble = "";
        else if (sv.health === "ok") li.dataset.ok = "";
        li.append(
          el("span", sv.id, "id"),
          el("span", sv.state, "state"),
          el("span", sv.message ?? "", "message"),
        );
        return li;
      }),
    );

    const rows = (s.top ?? []).map((p) => {
      const tr = el("tr");
      tr.append(
        el("td", p.name),
        el("td", String(p.pid), "num"),
        el("td", formatPercent(p.cpu), "num"),
        el("td", formatBytes(p.rss), "num"),
      );
      return tr;
    });
    $<HTMLElement>("#talos-top tbody").replaceChildren(...rows);

    const errors = $<HTMLElement>("#talos-errors");
    errors.textContent = s.errors?.length
      ? `読めなかったもの: ${s.errors.join("、")}`
      : "";
  }

  /** メーター。値は文字で、線の長さは transform の scaleX で(CSS が滑らかに動かす) */
  private meter(
    sel: string,
    percent: number | undefined,
    value: string,
    sub: string,
  ): void {
    const m = $<HTMLElement>(sel);
    (m.querySelector(".value") as HTMLElement).textContent = value;
    (m.querySelector(".sub") as HTMLElement).textContent = sub;
    const v = percent === undefined ? 0 : Math.min(100, Math.max(0, percent));
    (m.querySelector(".fill") as HTMLElement).style.transform =
      `scaleX(${(v / 100).toFixed(3)})`;
  }

  /**
   * ログを書き出す。1 行を 1 つの span にする(長い行は折り返し、続きを字下げして次の行と見分ける。style.css)。
   * いちばん下を見ていたら、下に付いていく
   */
  private flushLogs(): void {
    this.logTimer = undefined;
    for (const source of ["kernel", "machined"] as const) {
      const buffer = this.logs[source];
      if (this.logShown[source] === buffer.version) continue;
      this.logShown[source] = buffer.version;
      const pre = $<HTMLElement>(`#talos-log-${source}`);
      const atBottom = pre.scrollHeight - pre.scrollTop - pre.clientHeight < 24;
      pre.replaceChildren(...buffer.rows.map((line) => el("span", line)));
      if (atBottom) pre.scrollTop = pre.scrollHeight;
    }
  }

  /** 前に開いた先の値を消す */
  private clear(): void {
    this.logs.kernel = new LogBuffer();
    this.logs.machined = new LogBuffer();
    this.logShown.kernel = this.logShown.machined = -1;
    for (const id of [
      "#talos-host",
      "#talos-version",
      "#talos-uptime",
      "#talos-load",
      "#talos-procs",
      "#talos-errors",
      "#talos-log-kernel",
      "#talos-log-machined",
    ])
      $<HTMLElement>(id).textContent = "";
    $<HTMLElement>("#talos-services").replaceChildren();
    $<HTMLElement>("#talos-top tbody").replaceChildren();
    this.meter("#talos-cpu", undefined, "—", "");
    this.meter("#talos-mem", undefined, "—", "");
  }

  /**
   * 閉じたら「もう一度開く」を出す。焦点を置くので、Enter でも開き直せる。
   * 閉じた直後は押せなくしておき、焦点も REOPEN_GUARD_MS あとに移す
   */
  private ended(): void {
    if (this.root.hidden) return;
    const b = this.reopenButton;
    b.hidden = false;
    b.disabled = true;
    clearTimeout(this.reopenTimer);
    this.reopenTimer = setTimeout(() => {
      b.disabled = false;
      if (!b.hidden) b.focus();
    }, REOPEN_GUARD_MS);
  }

  /** talosconfig の期限が近ければバーに出す */
  private showExpiry(): void {
    const expiry = expiryNote(this.target.talos?.notAfter, new Date());
    this.note(expiry?.text ?? "", expiry?.kind);
  }

  /** バーの状態の文。kind があれば頭にアイコン(style.css の .note) */
  private note(text: string, kind?: "error" | "ok" | "warn"): void {
    this.status.textContent = text;
    if (kind) this.status.dataset.kind = kind;
    else delete this.status.dataset.kind;
  }

  close(): void {
    this.opened = false;
    clearTimeout(this.reopenTimer);
    clearTimeout(this.logTimer);
    this.logTimer = undefined;
    this.reopenButton.disabled = false;
    this.power?.dispose();
    this.power = undefined;
    this.actions.replaceChildren();
    const dash = this.dash;
    this.dash = undefined;
    dash?.close();
    this.reopenButton.hidden = true;
    this.note("");
    this.root.removeEventListener("click", this.onClick);
    this.root.hidden = true;
    this.closed?.();
  }
}
