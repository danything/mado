// 一覧の生死の確認と「起動」(reach.ts)の試験。mado への要求とタイマーは偽物

import { IDLE_MS, Reach, WAKE_LIMIT_MS, WAKING_MS } from "./reach.ts";
import { describe, expect, test } from "./testing.ts";

function page(): HTMLElement {
  const root = document.createElement("div");
  root.innerHTML = `
    <div><a href="/rdp/pc"><span data-reach="pc">確認中</span></a><button data-wake="pc" hidden>起動</button></div>
    <a><span data-reach="nas">確認中</span></a>
    <p id="wake-note"></p>`;
  return root;
}

/** mado の返事。本物の Response は本文を読むのに何拍かかるか決まらないので、すぐ返すものにする */
const reply = (status: number, body: unknown = "") =>
  ({
    ok: status < 300,
    status,
    json: async () => body,
    text: async () => body,
  }) as Response;

function setup() {
  const s = {
    log: [] as string[],
    states: { pc: "none", nas: "open" } as Record<string, string>,
    reachStatus: 200,
    wake: reply(204) as Response | Promise<Response>,
    now: 0,
    visible: true,
    timer: undefined as { fn: () => void; ms: number } | undefined,
  };
  const reach = new Reach({
    fetch: async (url, init) => {
      s.log.push(`${init.method ?? "GET"} ${url}`);
      return url === "/api/reach" ? reply(s.reachStatus, s.states) : s.wake;
    },
    now: () => s.now,
    visible: () => s.visible,
    setTimeout: (fn, ms) => {
      s.timer = { fn, ms };
      return s.timer;
    },
    clearTimeout: () => {
      s.timer = undefined;
    },
  });
  const open = () => {
    const root = page();
    const leave = new AbortController();
    reach.watch(root, leave.signal);
    const text = (name: string) =>
      root.querySelector(`[data-reach="${name}"]`)?.textContent;
    const button = root.querySelector("button") as HTMLButtonElement;
    const note = root.querySelector("#wake-note") as HTMLElement;
    return { root, leave, text, button, note };
  };
  return { s, open };
}

const flush = () => new Promise((r) => setTimeout(r, 0));

describe("Reach", () => {
  test("結果を言葉で出し、止まっている先にだけ「起動」を出す", async () => {
    const { s, open } = setup();
    const p = open();
    expect(p.text("pc")).toBe("確認中");
    await flush();
    expect(p.text("pc")).toBe("応答なし");
    expect(p.text("nas")).toBe("応答あり");
    expect(p.button.hidden).toBe(false);
    expect(s.timer?.ms).toBe(IDLE_MS);
    s.states = { pc: "host", nas: "open" };
    s.timer?.fn();
    await flush();
    expect(p.text("pc")).toBe("本体だけ応答");
    expect(p.button.hidden).toBe(false);
    s.states = { pc: "open", nas: "open" };
    s.timer?.fn();
    await flush();
    expect(p.button.hidden).toBe(true);
  });

  test("起動を送ったら短い間隔で待ち、応答があれば終える", async () => {
    const { s, open } = setup();
    const p = open();
    await flush();
    p.button.click();
    await flush();
    expect(s.log).toContain("POST /api/wake/pc");
    expect(p.text("pc")).toBe("起動待ち");
    expect(p.button.hidden).toBe(true);
    expect(s.timer?.ms).toBe(WAKING_MS);
    s.states = { pc: "open", nas: "open" };
    s.timer?.fn();
    await flush();
    expect(p.text("pc")).toBe("応答あり");
    expect(p.note.textContent).toBe("pc が応答しました");
    expect(s.timer?.ms).toBe(IDLE_MS);
  });

  test("3 分たったら待つのをやめ、もう一度送れるようにする", async () => {
    const { s, open } = setup();
    const p = open();
    await flush();
    p.button.click();
    await flush();
    s.now = WAKE_LIMIT_MS;
    s.timer?.fn();
    await flush();
    expect(p.text("pc")).toBe("応答なし");
    expect(p.note.dataset.kind).toBe("warn");
    expect(p.button.hidden).toBe(false);
  });

  test("送れなければ理由を出して、待たない", async () => {
    const { s, open } = setup();
    s.wake = reply(501, "エージェント x の更新が必要です");
    const p = open();
    await flush();
    p.button.click();
    await flush();
    expect(p.note.textContent).toBe(
      "pc を起動できません: エージェント x の更新が必要です",
    );
    expect(p.text("pc")).toBe("応答なし");
    expect(p.button.hidden).toBe(false);
  });

  test("次のページに移っても、結果と待っている起動を引き継ぐ", async () => {
    const { s, open } = setup();
    const first = open();
    await flush();
    first.button.click();
    await flush();
    first.leave.abort();
    expect(s.timer).toBeUndefined();
    const second = open();
    expect(second.text("pc")).toBe("起動待ち");
    expect(second.text("nas")).toBe("応答あり");
    await flush();
    expect(s.timer?.ms).toBe(WAKING_MS);
  });

  test("送っている途中で次のページに移ったら、移った先に結果を出して待つ", async () => {
    const { s, open } = setup();
    let answer = (_: Response) => {};
    s.wake = new Promise((r) => {
      answer = r;
    });
    const first = open();
    await flush();
    first.button.click();
    first.leave.abort();
    const second = open();
    await flush();
    expect(second.button.hidden).toBe(false);
    answer(reply(204));
    await flush();
    expect(second.text("pc")).toBe("起動待ち");
    expect(second.note.textContent).toContain("応答を待っています");
    expect(s.timer?.ms).toBe(WAKING_MS);
  });

  test("焦点のある「起動」を隠すときは、同じ行のリンクに焦点を移す", async () => {
    const { open } = setup();
    const p = open();
    document.body.append(p.root);
    try {
      await flush();
      p.button.focus();
      p.button.click();
      await flush();
      expect(p.button.hidden).toBe(true);
      expect(document.activeElement).toBe(p.root.querySelector("a"));
    } finally {
      p.root.remove();
    }
  });

  test("見えていない間は聞かない。聞けなければ「確認できません」", async () => {
    const { s, open } = setup();
    s.visible = false;
    const p = open();
    await flush();
    expect(s.log).toEqual([]);
    s.visible = true;
    s.reachStatus = 401;
    s.timer?.fn();
    await flush();
    expect(p.text("pc")).toBe("確認できません");
    expect(p.button.hidden).toBe(true);
  });
});
