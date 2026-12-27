// RDP のページを離れたときの後始末(pages/rdp.ts)。つなぐところ(connect)だけ差し替える。
// 前の PC につながったままにならないことと、戻ってきたら同じ要素から 1 つだけつなぐことを見る

import { describe, expect, test } from "../testing.ts";
import type { ConnectOptions, Session } from "../rdp/connect.ts";
import type { Transport } from "../rdp/stream.ts";
import { rdpPage } from "./rdp.ts";

const HTML = `
<div id="home" data-target="pc" data-version="1" data-ws="wss://mado.test/ws" data-logins="[]">
  <form id="login" hidden>
    <input name="username" /><input name="password" type="password" />
    <div id="save-field" hidden><input type="checkbox" name="save" /><button type="button" id="forget" hidden></button></div>
    <p id="save-note"></p><button type="submit"></button><p id="status"></p>
  </form>
  <a href="/logout" id="logout"></a><span id="version"></span>
</div>
<nav id="toolbar" hidden><button type="button" data-action="diag"></button></nav>
<dialog id="cert"><h2 id="cert-title"></h2><p id="cert-lead"></p><dl id="cert-info"></dl>
  <form method="dialog"><button value="cancel"></button><button value="trust"></button></form></dialog>
<div id="screen" class="idle"></div><pre id="diag" hidden></pre>`;

const el = <T extends HTMLElement>(sel: string) =>
  document.querySelector(sel) as T;
const until = async (what: string, ok: () => boolean) => {
  const end = performance.now() + 3000;
  while (!ok()) {
    if (performance.now() > end)
      throw new Error(`待っても来ない: ${what} (${el("#status").textContent})`);
    await new Promise((r) => setTimeout(r, 5));
  }
};
/** 閉じる前にブラウザが確かめるか */
const held = () =>
  !window.dispatchEvent(new Event("beforeunload", { cancelable: true }));

/** 閉じるまで何も来ない、つながった口 */
function session(): Session & { closed: () => number } {
  let closed = 0;
  let end = (_: Error) => {};
  const never = new Promise<never>((_, reject) => {
    end = reject;
  });
  never.catch(() => {});
  return {
    stream: {
      read: () => never,
      peek: () => never,
      write() {},
      close() {
        closed++;
        end(new Error("connection closed"));
      },
    } as unknown as Transport,
    closed: () => closed,
    userId: 1007,
    ioChannelId: 1003,
    channels: new Map(),
    channelOptions: new Map(),
    shareId: 1,
    serverCapabilities: new Map(),
    keyboardLayout: 0x0411,
    width: 64,
    height: 48,
    pending: [],
    pendingChannel: [],
  };
}

/** ページに来て、欄を送る。つなぐ頼みを calls に覚え、open の返すものでつながる */
async function visit(open: (o: ConnectOptions) => Promise<Session>) {
  const page = new AbortController();
  const calls: ConnectOptions[] = [];
  window.fetch = async () => Response.json({ token: "t", version: "1" });
  void rdpPage(page.signal, (o) => {
    calls.push(o);
    return open(o);
  });
  await until("欄", () => !el("#login").hidden);
  el<HTMLInputElement>("[name=username]").value = "u";
  el<HTMLInputElement>("[name=password]").value = "p";
  el<HTMLFormElement>("#login").requestSubmit();
  await until("つなぐ頼み", () => calls.length > 0);
  return { leave: () => page.abort(), calls };
}
/** 離れたあと、開いたときの画面に戻っている */
function clean() {
  expect(el("#home").hidden).toBe(false);
  expect(el("#login").hidden).toBe(true);
  expect(el("#toolbar").hidden).toBe(true);
  expect(el("#screen").className).toBe("idle");
  expect(el("#screen").childElementCount).toBe(0);
  expect(el("#status").textContent).toBe("");
  expect(el("#login [type=submit]").hasAttribute("aria-busy")).toBe(false);
  expect(el<HTMLInputElement>("[name=password]").value).toBe("");
  expect(el<HTMLDialogElement>("#cert").open).toBe(false);
  expect(held()).toBe(false);
}

describe("RDP のページを離れる", () => {
  test("つながっていれば、その場で切って片付ける。戻ってきたら 1 つだけつなぐ", async () => {
    document.body.innerHTML = HTML;
    const first = session();
    const a = await visit(async () => first);
    await until("つながる", held);
    a.leave();
    // 待たずに、離れたその場で終わっている
    expect(first.closed() > 0).toBe(true);
    clean();
    await new Promise((r) => setTimeout(r, 50));
    clean();

    const second = session();
    const b = await visit(async () => second);
    await until("もう一度つながる", held);
    expect(a.calls.length).toBe(1);
    expect(b.calls.length).toBe(1);
    expect(el("#screen").childElementCount).toBe(1);
    b.leave();
    clean();
  });

  test("つないでいる途中なら取り消し、遅れてつながったものも閉じる", async () => {
    document.body.innerHTML = HTML;
    const late = session();
    let done = (_: Session) => {};
    const a = await visit(() => new Promise((r) => (done = r)));
    expect(a.calls[0]?.signal?.aborted).toBe(false);
    a.leave();
    expect(a.calls[0]?.signal?.aborted).toBe(true);
    done(late);
    await until("閉じる", () => late.closed() > 0);
    clean();
  });

  test("証明書を見せている途中なら、信頼しなかったことにする", async () => {
    document.body.innerHTML = HTML;
    let trusted: boolean | undefined;
    const a = await visit(async (o) => {
      await o.checkCert?.(new Uint8Array([0x30, 0])).then(
        () => (trusted = true),
        () => (trusted = false),
      );
      throw new Error("断られた");
    });
    await until("証明書の窓", () => el<HTMLDialogElement>("#cert").open);
    a.leave();
    await until("答え", () => trusted !== undefined);
    expect(trusted).toBe(false);
    clean();
  });
});
