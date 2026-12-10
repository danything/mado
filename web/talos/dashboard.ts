// Talos のダッシュボード。mado が Talos API(mTLS、talosconfig は mado の側)を読み、/ws/talos で JSON のテキストとして流してくる。
// 最初のテキストのメッセージで使い捨てのトークンを送るだけで、あとは受け取るだけ(読む先と鍵は mado.json で決まる)。
//   {"t":"stat", …}       2 秒ごとの中身(ホスト名・版・稼働時間・CPU・メモリ・負荷・プロセス・サービス)
//   {"t":"log", …}        ログの行(kernel と machined)。reset はつなぎ直したので前の行を消す
//   {"t":"error", …}      読めなかった(ノードが止まっているなど)。mado は読み直し続け、読めたら stat に戻る
// 画面(talos/view.ts)はこの値を並べるだけで、ここに文と並べ方の決まりを置く。

/** 最初のメッセージ */
export function helloMessage(token: string): string {
  return JSON.stringify({ token });
}

export type TalosCpu = {
  usage?: number;
  user?: number;
  system?: number;
  iowait?: number;
  cores: number;
};
export type TalosMemory = {
  total: number;
  used: number;
  available: number;
  cached: number;
  buffers: number;
};
export type TalosTop = {
  pid: number;
  name: string;
  cpu?: number;
  rss: number;
  threads: number;
  state: string;
};
export type TalosService = {
  id: string;
  state: string;
  health: "ok" | "fail" | "unknown";
  message?: string;
};
export type TalosStat = {
  t: "stat";
  hostname?: string;
  version?: string;
  boot?: number;
  now: number;
  cpu?: TalosCpu;
  memory?: TalosMemory;
  load?: number[];
  procs?: { total?: number; running: number; blocked: number };
  top?: TalosTop[];
  services?: TalosService[];
  errors?: string[];
};
export type TalosLog = {
  t: "log";
  source: "kernel" | "machined";
  lines: string[];
  reset?: boolean;
};
export type TalosError = { t: "error"; reason: string; detail?: string };
export type TalosMessage = TalosStat | TalosLog | TalosError;

/** mado のメッセージを読む。知らない形は undefined(新しい mado が足したものは読み飛ばす) */
export function parseMessage(data: unknown): TalosMessage | undefined {
  if (typeof data !== "string") return undefined;
  let m: unknown;
  try {
    m = JSON.parse(data);
  } catch {
    return undefined;
  }
  if (typeof m !== "object" || m === null) return undefined;
  const t = (m as { t?: unknown }).t;
  if (t === "stat" && typeof (m as TalosStat).now === "number")
    return m as TalosStat;
  if (
    t === "log" &&
    Array.isArray((m as TalosLog).lines) &&
    ((m as TalosLog).source === "kernel" ||
      (m as TalosLog).source === "machined")
  )
    return m as TalosLog;
  if (t === "error" && typeof (m as TalosError).reason === "string")
    return m as TalosError;
  return undefined;
}

/** 期限がこの日数を切ったら、バーで知らせる */
export const EXPIRY_WARN_DAYS = 14;

/** talosconfig の期限の知らせ。まだ先なら undefined */
export function expiryNote(
  notAfter: string | undefined,
  now: Date,
): { text: string; kind: "warn" | "error" } | undefined {
  if (!notAfter) return undefined;
  const until = new Date(notAfter).getTime();
  if (Number.isNaN(until)) return undefined;
  const days = Math.floor((until - now.getTime()) / 86_400_000);
  if (until <= now.getTime())
    return {
      text: "Talos の証明書の期限が切れています。talosconfig を作り直してください",
      kind: "error",
    };
  if (days < EXPIRY_WARN_DAYS)
    return {
      text: `Talos の証明書はあと ${days} 日で切れます。talosconfig を作り直してください`,
      kind: "warn",
    };
  return undefined;
}

/** mado が閉じた理由(始められなかったとき。短い英語)を、次にすることが分かる文にする */
export function explainDashboardError(reason: string): string {
  switch (reason) {
    case "token rejected":
      return "この先ではダッシュボードを使えません。mado.json の先の type が talos か確かめてください";
    case "talosconfig unreadable":
      return "talosconfig を開けません。mado.json の talos の先の talosconfig の場所と中身を確かめてください";
    case "key not supported":
      return "この talosconfig の鍵の形(Ed25519)は Windows の mado では使えません。Linux のコンテナの mado で開いてください";
    case "busy":
      return "開いているダッシュボードが多すぎます。ほかを閉じてから開いてください";
    case "":
    case "closed":
      return "ダッシュボードを閉じました";
    default:
      return explainTalosError(reason);
  }
}

/** Talos API を読めなかった理由を文にする(ダッシュボードの error と電源の操作で共通) */
export function explainTalosError(reason: string, detail?: string): string {
  const more = detail ? `(${detail})` : "";
  switch (reason) {
    case "unreachable":
      return `Talos のノードに届きません${more}。止まっているか、起動の途中かもしれません`;
    case "tls failed":
      return `Talos の証明書を確かめられません${more}。talosconfig と node のアドレスを確かめてください`;
    case "permission denied":
      return "鍵に権限がありません(os:operator が要ります)。talosconfig を作り直してください";
    case "unauthenticated":
      return "Talos が鍵を受け付けません。証明書の期限が切れていないか確かめ、talosconfig を作り直してください";
    case "timeout":
      return "Talos が返事をしません。時間をおいて開き直してください";
    case "api error":
      return `Talos API が失敗を返しました${more}`;
    default:
      return detail ? `${reason}: ${detail}` : reason;
  }
}

/** Talos の電源の操作(POST /api/talos/<名前>/<key>)。mado は Talos API の Shutdown / Reboot を頼む */
export type TalosPowerAction = {
  key: "shutdown" | "reboot";
  label: string;
  description: string;
};

export const TALOS_POWER: TalosPowerAction[] = [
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

/** /api/talos/<名前>/<操作> の返事。reason は失敗の短い英語、detail は詳しい文 */
export type TalosPowerResult = {
  ok: boolean;
  reason?: string;
  detail?: string;
};

/** 電源の操作の結果を、バーに出す文にする */
export function explainPowerResult(
  action: TalosPowerAction,
  r: TalosPowerResult,
): { text: string; kind: "ok" | "error" } {
  if (r.ok)
    return {
      text: `${action.label}を受け付けました。Talos が止める準備をしています`,
      kind: "ok",
    };
  let why: string;
  if (r.reason === "busy")
    why = "ほかの電源の操作が動いています。終わってから押してください";
  else if (r.reason === "timeout") why = "Talos が 60 秒たっても返りません";
  else why = explainDashboardError(r.reason ?? "");
  if (r.reason === "api error" && r.detail) why = r.detail;
  return { text: `${action.label}できませんでした: ${why}`, kind: "error" };
}

// ---- 数の書き方 ----

/** バイトを GiB / MiB で(1 桁の小数) */
export function formatBytes(n: number): string {
  const gib = n / 2 ** 30;
  if (gib >= 1) return `${gib.toFixed(1)} GiB`;
  return `${(n / 2 ** 20).toFixed(0)} MiB`;
}

/** 稼働時間。日があれば日と時間、なければ時間と分 */
export function formatUptime(seconds: number): string {
  const s = Math.max(0, Math.floor(seconds));
  const d = Math.floor(s / 86_400);
  const h = Math.floor((s % 86_400) / 3600);
  const m = Math.floor((s % 3600) / 60);
  if (d > 0) return `${d} 日 ${h} 時間`;
  if (h > 0) return `${h} 時間 ${m} 分`;
  return `${m} 分`;
}

/** 割合(%)。無ければ「—」 */
export function formatPercent(v: number | undefined): string {
  return v === undefined ? "—" : `${v.toFixed(1)}%`;
}

// ---- 並べ方(強弱は順位で付ける) ----

/** サービスが困っているか。健康の確かめに落ちたか、止まるはずでないのに Failed */
export function serviceTrouble(s: TalosService): boolean {
  return s.health === "fail" || s.state === "Failed";
}

/** サービスは困っているものを上に、あとは名前の順 */
export function rankServices(services: TalosService[]): TalosService[] {
  return [...services].sort(
    (a, b) =>
      Number(serviceTrouble(b)) - Number(serviceTrouble(a)) ||
      a.id.localeCompare(b.id),
  );
}

/** ログの行を覚えておく数(ログごと) */
export const LOG_LINES = 500;

/** ログの行を溜める。古いものから捨てる */
export class LogBuffer {
  private lines: string[] = [];
  /** 中身が変わるたびに増える(画面は変わったときだけ書き直す) */
  version = 0;
  constructor(private readonly max = LOG_LINES) {}

  push(m: TalosLog): void {
    if (m.reset) this.lines = [];
    this.lines.push(...m.lines);
    if (this.lines.length > this.max)
      this.lines.splice(0, this.lines.length - this.max);
    this.version++;
  }

  get rows(): readonly string[] {
    return this.lines;
  }

  get length(): number {
    return this.lines.length;
  }
}

/** WebSocket のうち使うところ。試験では偽物を渡す */
export type DashSocket = {
  readonly readyState: number;
  send(data: string): void;
  close(): void;
  addEventListener(type: "open" | "error", f: () => void): void;
  addEventListener(type: "close", f: (e: { reason: string }) => void): void;
  addEventListener(type: "message", f: (e: { data: unknown }) => void): void;
};

export class DashboardSession {
  /** mado が送ってきたもの */
  onMessage?: (m: TalosMessage) => void;
  /** 閉じたら、閉じた理由(mado の短い英語)で解決する */
  readonly done: Promise<string>;
  private finish!: (reason: string) => void;

  private constructor(private readonly ws: DashSocket) {
    this.done = new Promise((r) => {
      this.finish = r;
    });
    ws.addEventListener("message", (e) => {
      const m = parseMessage(e.data);
      if (m) this.onMessage?.(m);
    });
    ws.addEventListener("close", (e) => this.finish(e.reason));
  }

  /** つないで、最初のメッセージを送る。つながらなければ例外 */
  static open(
    url: string,
    token: string,
    make: (url: string) => DashSocket = (u) => new WebSocket(u),
  ): Promise<DashboardSession> {
    return new Promise((resolve, reject) => {
      const ws = make(url);
      const session = new DashboardSession(ws);
      ws.addEventListener("open", () => {
        ws.send(helloMessage(token));
        resolve(session);
      });
      ws.addEventListener("error", () =>
        reject(new Error(`cannot open ${url}`)),
      );
    });
  }

  /** こちらから閉じる。mado が Talos API を読むのをやめる */
  close(): void {
    this.ws.close();
  }
}
