// つなぐ先の一覧に、生死の確認の結果と「起動」(Wake-on-LAN)を出す(docs/ping-wol.md)。
// 確かめるのは mado(GET /api/reach)で、一覧が見えている間だけ聞く。
// 結果と待っている起動は Reach が持つので、htmx で次のページに移っても引き継ぐ(start.ts の module は読み直さない)。

import { describe, setNote, toLogin } from "./page.ts";

/** ふだん聞く間隔と、起動を待っている間の間隔 */
export const IDLE_MS = 30_000;
export const WAKING_MS = 5_000;
/** 起動を待つ時間 */
export const WAKE_LIMIT_MS = 3 * 60_000;

const LABELS: Record<string, string> = {
  open: "応答あり",
  host: "本体だけ応答",
  none: "応答なし",
};

export type ReachDeps = {
  fetch: (url: string, init: RequestInit) => Promise<Response>;
  now: () => number;
  /** 一覧が見えているか(裏のタブと、つないでいる間は聞かない) */
  visible: () => boolean;
  setTimeout: (fn: () => void, ms: number) => unknown;
  clearTimeout: (id: unknown) => void;
};

const browser: ReachDeps = {
  fetch: (url, init) => fetch(url, init),
  now: () => performance.now(),
  visible: () =>
    document.visibilityState === "visible" &&
    document.querySelector("#home[hidden]") === null,
  setTimeout: (fn, ms) => setTimeout(fn, ms),
  clearTimeout: (id) => clearTimeout(id as ReturnType<typeof setTimeout>),
};

export class Reach {
  /** 先の名前 → open・host・none。聞けなければ空 */
  private states: Record<string, string> | undefined;
  /** 起動を待っている先 → 諦める時刻 */
  private readonly waking = new Map<string, number>();

  /** いま開いているページの一覧に、文を出して確かめ直す。起動の返事を待つ間にページを移っても、移った先に出す */
  private tell?: (text: string, kind?: "error") => void;

  constructor(private readonly deps: ReachDeps = browser) {}

  /** ページの一覧(root の中)を動かす。signal はページを離れると中止になる */
  watch(root: ParentNode, signal: AbortSignal): void {
    const note = root.querySelector<HTMLElement>("#wake-note");
    // 先が 1 つで一覧が無いページ
    if (!note) return;
    const { deps } = this;
    let timer: unknown;
    let busy = false;

    const paint = () => {
      for (const el of root.querySelectorAll<HTMLElement>("[data-reach]")) {
        const name = el.dataset.reach ?? "";
        const state = this.states?.[name] ?? "";
        el.dataset.state = state;
        el.textContent = this.waking.has(name)
          ? "起動待ち"
          : (LABELS[state] ?? "確認できません");
      }
      for (const b of root.querySelectorAll<HTMLElement>("[data-wake]")) {
        const name = b.dataset.wake ?? "";
        const state = this.states?.[name];
        const hide =
          state === undefined || state === "open" || this.waking.has(name);
        // 隠すボタンに焦点があれば、同じ行のリンクに移す
        if (hide && b === document.activeElement)
          b.parentElement?.querySelector<HTMLElement>("a")?.focus();
        b.hidden = hide;
      }
    };

    /** 起きた先と、待つ時間の過ぎた先の待ちを終える */
    const settle = () => {
      for (const [name, until] of this.waking) {
        if (this.states?.[name] === "open") {
          this.waking.delete(name);
          setNote(note, `${name} が応答しました`, "ok");
        } else if (deps.now() >= until) {
          this.waking.delete(name);
          setNote(note, `${name} から 3 分待っても応答がありません`, "warn");
        }
      }
    };

    const refresh = async () => {
      if (busy) return;
      busy = true;
      deps.clearTimeout(timer);
      try {
        if (deps.visible()) {
          // ログインが切れていても、ここからは移らない(入れかけの欄を消さない)
          const res = await deps
            .fetch("/api/reach", { cache: "no-store", signal })
            .catch(() => undefined);
          const states = res?.ok
            ? await res.json().catch(() => undefined)
            : undefined;
          if (signal.aborted) return;
          this.states = states;
          settle();
          paint();
        }
      } finally {
        busy = false;
        if (!signal.aborted)
          timer = deps.setTimeout(
            () => void refresh(),
            this.waking.size > 0 ? WAKING_MS : IDLE_MS,
          );
      }
    };

    const wake = async (name: string, button: HTMLElement) => {
      button.setAttribute("aria-busy", "true");
      try {
        const res = await deps.fetch(`/api/wake/${encodeURIComponent(name)}`, {
          method: "POST",
          cache: "no-store",
        });
        if (res.status === 401 && !signal.aborted) toLogin();
        if (!res.ok) throw new Error(await res.text());
        this.waking.set(name, deps.now() + WAKE_LIMIT_MS);
        this.tell?.(`${name} に起動の合図を送りました。応答を待っています`);
      } catch (err) {
        this.tell?.(`${name} を起動できません: ${describe(err)}`, "error");
      } finally {
        button.removeAttribute("aria-busy");
      }
    };

    for (const b of root.querySelectorAll<HTMLElement>("[data-wake]"))
      b.addEventListener(
        "click",
        () => {
          if (b.getAttribute("aria-busy") !== "true")
            void wake(b.dataset.wake ?? "", b);
        },
        { signal },
      );
    document.addEventListener("visibilitychange", () => void refresh(), {
      signal,
    });
    const tell = (text: string, kind?: "error") => {
      setNote(note, text, kind);
      paint();
      void refresh();
    };
    this.tell = tell;
    signal.addEventListener("abort", () => {
      deps.clearTimeout(timer);
      if (this.tell === tell) this.tell = undefined;
    });

    // 前のページの結果があれば、確かめ直す前に出しておく
    if (this.states) paint();
    const [first] = this.waking.keys();
    if (first !== undefined) setNote(note, `${first} の応答を待っています`);
    void refresh();
  }
}

export const reach = new Reach();
