// 画面の共通の部品。HTML はサーバーが書き(server/Slices/)、値はページの data-* で渡ってくる。
// スクリプトはページごとに 1 つ(pages/)で、ここから要るものを使う。

import { type LoginKind, LoginVault } from "./saved-login.ts";
import { watchStale } from "./stale.ts";

export const $ = <T extends HTMLElement>(sel: string) =>
  document.querySelector(sel) as T;

/** 状態の文を出す。kind が error / ok / warn なら頭にアイコンを付ける(style.css の .note) */
export function setNote(
  el: HTMLElement,
  text: string,
  kind?: "error" | "ok" | "warn",
): void {
  el.textContent = text;
  if (kind) el.dataset.kind = kind;
  else delete el.dataset.kind;
}

export function describe(err: unknown): string {
  return err instanceof Error ? err.message : String(err);
}

/** ログインが切れていたら(401)、ログインしてからこのページに戻る */
export function toLogin(): never {
  location.href = `/login?to=${encodeURIComponent(location.pathname)}`;
  throw new Error("ログインし直してください");
}

async function getJson<T>(url: string, signal?: AbortSignal): Promise<T> {
  const res = await fetch(url, { cache: "no-store", signal });
  if (res.status === 401) toLogin();
  if (!res.ok) throw new Error(`${url} (${res.status})`);
  return res.json();
}

/** 中継の使い捨てのトークン。つなぐ直前に取る */
export const newToken = async (target: string, signal?: AbortSignal) =>
  (
    await getJson<{ token: string }>(
      `/api/token?target=${encodeURIComponent(target)}`,
      signal,
    )
  ).token;

/**
 * つなぐ前の画面(server/Slices/Home.cshtml の #home)。
 * ユーザー名とパスワードの保存の場所を開き(使えないブラウザでは undefined)、一覧に無くなった先の保存は消す。
 * ログアウトでは保存も消す。mado が新しい版になったら、idle なら読み直す(stale.ts)。signal はページを離れると中止になる
 */
export async function homePage(
  idle: () => boolean,
  signal: AbortSignal,
): Promise<{ data: DOMStringMap; vault?: LoginVault }> {
  const data = $<HTMLElement>("#home").dataset;
  const vault = await LoginVault.open();
  if (signal.aborted) return { data, vault };
  void vault
    ?.prune(JSON.parse(data.logins ?? "[]") as [LoginKind, string][])
    .catch(() => {});

  // ログアウト(/logout)は mado のセッションを消す。この端末を使い終えるときなので、保存したパスワードと鍵も消してから移る。
  // 消せなくても(2 秒待って)ログアウトはする
  $<HTMLAnchorElement>("#logout").addEventListener(
    "click",
    (e) => {
      if (!vault) return;
      e.preventDefault();
      void Promise.race([
        vault.clear().catch(() => {}),
        new Promise((r) => setTimeout(r, 2000)),
      ]).then(() => {
        location.href = "/logout";
      });
    },
    { signal },
  );

  const version = data.version ?? "";
  const stale = watchStale({
    loaded: version,
    fetchVersion: async () => {
      const res = await fetch("/api/session", { cache: "no-store" });
      return res.ok
        ? ((await res.json()) as { version: string }).version
        : undefined;
    },
    idle,
    reload: () => location.reload(),
    notify: (latest) => {
      $<HTMLElement>("#version").textContent =
        `mado ${version}(${latest} が出ています。ページを読み直すと切り替わります)`;
    },
  });
  signal.addEventListener("abort", stale.stop);
  return { data, vault };
}
