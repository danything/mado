// RDP と AMT の先のページ(/rdp/<名前>・/amt/<名前>)の、つなぐ前の欄。欄の名前とボタンの文はサーバーが書く。
// ユーザー名とパスワードは、このページの中で使うだけで mado のサーバーには送らない。
// 「この端末に保存する」を選んでつながったときだけ、このブラウザの中に暗号化して置く(saved-login.ts)。
// 保存があれば欄に入れておく。つなぐのは今までどおりボタンを押したときだけ(自動ではつながない。AMT は続けて間違えると締め出すため)。

import { $, homePage, setNote } from "./page.ts";
import { parseRemembered, remember, usernameFor } from "./remember.ts";
import type { LoginKind } from "./saved-login.ts";

export type Login = { target: string; username: string; password: string };

/** つながったあとに 1 度だけ、チェックに合わせて保存する。settled は保存が終わるのを待つ */
export type Keeper = { connected(): void; settled(): Promise<void> };

/** 前回のつなぐ先ごとのユーザー名(remember.ts)。パスワードはここには置かない */
const REMEMBER = "mado:last";

/**
 * 欄を動かす。送られたら run でつなぎ、終わるまで待つ。run は認証を断られたら true を返す。
 * busy は、つないでいる最中か(その間は新しい版でも読み直さない)。
 * signal はページを離れると中止になる。戻ったときに同じ画面からやり直せるよう、欄は開いたときの姿に戻す(パスワードも消す)
 */
export async function loginForm(
  kind: LoginKind,
  run: (login: Login, keep: Keeper) => Promise<boolean>,
  busy: () => boolean,
  signal: AbortSignal,
): Promise<void> {
  const form = $<HTMLFormElement>("#login");
  const field = (name: string) =>
    form.elements.namedItem(name) as HTMLInputElement;
  const submit = form.querySelector("button[type=submit]") as HTMLElement;
  const saveField = $<HTMLElement>("#save-field");
  const saveBox = field("save");
  const forget = $<HTMLButtonElement>("#forget");
  const saveNote = $<HTMLElement>("#save-note");
  /** 欄に入れた保存の中身。そのまま送ったか(保存したもので断られたか)を見るために覚える */
  let filled: { username: string; password: string } | undefined;

  signal.addEventListener("abort", () => {
    form.hidden = true;
    field("password").value = "";
    filled = undefined;
    submit.removeAttribute("aria-busy");
    setNote(saveNote, "");
  });

  const { data, vault } = await homePage(() => {
    const password = field("password").value;
    return (
      !busy() &&
      submit.getAttribute("aria-busy") !== "true" &&
      (password === "" || password === filled?.password)
    );
  }, signal);
  if (signal.aborted) return;
  const target = data.target ?? "";

  // 前に使ったユーザー名。AMT のユーザー名は Windows のものと別なので、使ったことのない AMT の先では admin にする
  let remembered = parseRemembered(null);
  try {
    remembered = parseRemembered(localStorage.getItem(REMEMBER));
  } catch {}
  const u =
    kind === "amt"
      ? (remembered.usernames[target] ?? "admin")
      : usernameFor(remembered, target);
  if (u !== undefined) field("username").value = u;

  /**
   * 保存を読んで、欄とチェックに映す。保存があればチェックを入れ、「保存を消去」を出す。
   * withPassword が false なら欄には入れない(保存したもので断られた直後。同じものをもう一度送らせない)
   */
  async function showSaved(withPassword = true): Promise<void> {
    // 保存を入れたままの欄は空にする(「保存を消去」のあとに残さない)
    if (filled && field("password").value === filled.password)
      field("password").value = "";
    filled = undefined;
    saveField.hidden = !vault;
    saveBox.checked = false;
    forget.hidden = true;
    const saved = await vault?.load(kind, target).catch(() => undefined);
    if (!saved || signal.aborted) return;
    saveBox.checked = true;
    forget.hidden = false;
    // 読んでいる間に打ち始めていたら、上書きしない
    if (!withPassword || field("password").value !== "") return;
    field("username").value = saved.username;
    field("password").value = saved.password;
    filled = saved;
  }
  void showSaved();

  forget.addEventListener(
    "click",
    async () => {
      try {
        await vault?.remove(kind, target);
      } catch {
        setNote(saveNote, "保存を消去できませんでした", "error");
        return;
      }
      await showSaved();
      setNote(saveNote, "保存を消去しました", "ok");
    },
    { signal },
  );

  /** つながる前には保存しない(違うパスワードを保存しない) */
  function keeper(login: Login, save: boolean): Keeper {
    let done: Promise<void> | undefined;
    const keep = async () => {
      if (!vault) return;
      try {
        if (save)
          await vault.save(kind, target, {
            username: login.username,
            password: login.password,
          });
        else await vault.remove(kind, target);
      } catch {
        if (save) setNote(saveNote, "パスワードを保存できませんでした", "warn");
      }
    };
    return {
      connected: () => void (done ??= keep()),
      settled: () => done ?? Promise.resolve(),
    };
  }

  form.addEventListener(
    "submit",
    async (e) => {
      e.preventDefault();
      // サーバーには何も送らないので、sutto にはフォームの送信と見せない(見せると、戻るための控えを捨てる)
      e.stopPropagation();
      // つないでいる途中に Enter でもう一度送られても、二つ目はつながない
      if (submit.getAttribute("aria-busy") === "true") return;
      const login: Login = {
        target,
        username: field("username").value,
        password: field("password").value,
      };
      // AMT のユーザー名は、RDP の先の既定(最後に使ったユーザー名)にはしない
      remembered =
        kind === "amt"
          ? {
              ...remembered,
              usernames: { ...remembered.usernames, [target]: login.username },
            }
          : remember(remembered, target, login.username);
      try {
        localStorage.setItem(REMEMBER, JSON.stringify(remembered));
      } catch {}
      submit.setAttribute("aria-busy", "true");
      setNote(saveNote, "");
      const keep = keeper(login, saveBox.checked);
      // 保存したものをそのまま送るのか。断られたら入れ直さない
      const usedSaved =
        filled?.username === login.username &&
        filled.password === login.password;
      const rejected = (await run(login, keep)) && usedSaved;
      if (signal.aborted) return;
      submit.removeAttribute("aria-busy");
      // 欄に戻る。パスワードの欄を空にして、保存があれば入れ直す
      await keep.settled();
      if (signal.aborted) return;
      field("password").value = "";
      if (rejected)
        setNote(
          saveNote,
          "保存したパスワードでは認証できませんでした。入力し直すか、保存を消去してください",
          "warn",
        );
      await showSaved(!rejected);
      if (rejected) field("password").focus();
    },
    { signal },
  );
  // 送るのを受けられるようになってから出す(その前に送るとパスワードが URL に入って mado に届く)
  form.hidden = false;
}
