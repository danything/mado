import { describe, expect, test } from "../testing.ts";
import {
  DashboardSession,
  type DashSocket,
  EXPIRY_WARN_DAYS,
  expiryNote,
  explainDashboardError,
  explainPowerResult,
  explainTalosError,
  formatBytes,
  formatPercent,
  formatUptime,
  helloMessage,
  LogBuffer,
  parseMessage,
  rankServices,
  TALOS_POWER,
  type TalosMessage,
  type TalosPowerAction,
  type TalosService,
} from "./dashboard.ts";

/** 偽の WebSocket。送ったものを sent に溜め、fire で出来事を起こす */
class FakeSocket implements DashSocket {
  readyState = 0;
  sent: string[] = [];
  closed = false;
  private handlers: Record<string, ((e: never) => void)[]> = {};

  send(data: string): void {
    this.sent.push(data);
  }
  close(): void {
    this.closed = true;
  }
  addEventListener(type: string, f: (e: never) => void): void {
    (this.handlers[type] ??= []).push(f);
  }
  fire(type: string, e: unknown = {}): void {
    if (type === "open") this.readyState = 1;
    if (type === "close") this.readyState = 3;
    for (const f of this.handlers[type] ?? []) f(e as never);
  }
}

describe("Talos のダッシュボード", () => {
  test("最初にトークンだけを送り、あとは mado の JSON を受け取る", async () => {
    const ws = new FakeSocket();
    let url = "";
    const opening = DashboardSession.open(
      "wss://md.example.com/ws/talos",
      "tok",
      (u) => {
        url = u;
        return ws;
      },
    );
    ws.fire("open");
    const dash = await opening;
    expect(url).toBe("wss://md.example.com/ws/talos");
    expect(ws.sent).toEqual(['{"token":"tok"}']);

    const got: TalosMessage[] = [];
    dash.onMessage = (m) => got.push(m);
    ws.fire("message", {
      data: '{"t":"stat","now":100,"hostname":"z440"}',
    });
    ws.fire("message", {
      data: '{"t":"log","source":"kernel","lines":["a"],"reset":true}',
    });
    ws.fire("message", { data: '{"t":"error","reason":"unreachable"}' });
    // 読めないもの・知らない形・バイナリは読み飛ばす
    ws.fire("message", { data: "not json" });
    ws.fire("message", { data: '{"t":"other"}' });
    ws.fire("message", { data: new ArrayBuffer(2) });
    expect(got.map((m) => m.t)).toEqual(["stat", "log", "error"]);

    ws.fire("close", { reason: "" });
    expect(await dash.done).toBe("");
    dash.close();
    expect(ws.closed).toBe(true);
  });

  test("つながらなければ失敗する", async () => {
    const ws = new FakeSocket();
    const opening = DashboardSession.open("wss://x/ws/talos", "t", () => ws);
    ws.fire("error");
    await expect(opening).rejects.toThrow("cannot open");
  });

  test("ブラウザが送るのはトークンだけ", () => {
    // 読む先と鍵は mado.json で決まり、ブラウザは選べない
    expect(Object.keys(JSON.parse(helloMessage("t")))).toEqual(["token"]);
  });

  test("形の違うメッセージは受け取らない", () => {
    expect(parseMessage('{"t":"stat"}')).toBeUndefined();
    expect(
      parseMessage('{"t":"log","source":"other","lines":[]}'),
    ).toBeUndefined();
    expect(parseMessage('{"t":"error"}')).toBeUndefined();
    expect(parseMessage("null")).toBeUndefined();
    expect(parseMessage(1)).toBeUndefined();
  });

  test("閉じた理由と読めない理由を、次にすることが分かる文にする", () => {
    expect(explainDashboardError("")).toBe("ダッシュボードを閉じました");
    expect(explainDashboardError("talosconfig unreadable")).toContain(
      "talosconfig の場所",
    );
    expect(explainDashboardError("key not supported")).toContain("Linux");
    expect(explainDashboardError("token rejected")).toContain("mado.json");
    expect(explainDashboardError("busy")).toContain("多すぎます");
    expect(explainTalosError("unreachable")).toContain("届きません");
    expect(explainTalosError("tls failed", "certificate has expired")).toBe(
      "Talos の証明書を確かめられません(certificate has expired)。talosconfig と node のアドレスを確かめてください",
    );
    expect(explainTalosError("permission denied")).toContain("os:operator");
    expect(explainTalosError("something", "x")).toBe("something: x");
  });

  test("電源の操作の結果を文にする", () => {
    const [shutdown, reboot] = TALOS_POWER as [
      TalosPowerAction,
      TalosPowerAction,
    ];
    expect(shutdown.key).toBe("shutdown");
    expect(reboot.description).toBe("Talos が止める準備をしてから再起動します");
    expect(explainPowerResult(reboot, { ok: true })).toEqual({
      text: "再起動を受け付けました。Talos が止める準備をしています",
      kind: "ok",
    });
    expect(
      explainPowerResult(shutdown, {
        ok: false,
        reason: "permission denied",
        detail: "Shutdown: not authorized",
      }).text,
    ).toContain("os:operator");
    expect(
      explainPowerResult(reboot, {
        ok: false,
        reason: "api error",
        detail: "Reboot: something",
      }),
    ).toEqual({
      text: "再起動できませんでした: Reboot: something",
      kind: "error",
    });
    expect(
      explainPowerResult(reboot, { ok: false, reason: "unreachable" }).text,
    ).toContain("届きません");
    expect(
      explainPowerResult(reboot, { ok: false, reason: "busy" }).text,
    ).toContain("ほかの電源の操作");
    expect(
      explainPowerResult(reboot, { ok: false, reason: "timeout" }).text,
    ).toContain("60 秒");
  });

  test("期限が近いか切れていれば知らせる", () => {
    const now = new Date("2026-11-02T00:00:00Z");
    const days = (n: number) =>
      new Date(now.getTime() + n * 86_400_000).toISOString();
    expect(expiryNote(undefined, now)).toBeUndefined();
    expect(expiryNote("not a date", now)).toBeUndefined();
    expect(expiryNote(days(90), now)).toBeUndefined();
    expect(expiryNote(days(EXPIRY_WARN_DAYS), now)).toBeUndefined();
    expect(expiryNote(days(5.5), now)).toEqual({
      text: "Talos の証明書はあと 5 日で切れます。talosconfig を作り直してください",
      kind: "warn",
    });
    expect(expiryNote(days(-1), now)?.kind).toBe("error");
  });

  test("数の書き方", () => {
    expect(formatBytes(32 * 2 ** 30)).toBe("32.0 GiB");
    expect(formatBytes(512 * 2 ** 20)).toBe("512 MiB");
    expect(formatUptime(3 * 86_400 + 4 * 3600 + 59)).toBe("3 日 4 時間");
    expect(formatUptime(2 * 3600 + 5 * 60)).toBe("2 時間 5 分");
    expect(formatUptime(59)).toBe("0 分");
    expect(formatPercent(undefined)).toBe("—");
    expect(formatPercent(12.34)).toBe("12.3%");
  });

  test("サービスは困っているものを上に、あとは名前の順", () => {
    const s = (
      id: string,
      state: string,
      health: TalosService["health"],
    ): TalosService => ({ id, state, health });
    const ranked = rankServices([
      s("kubelet", "Running", "ok"),
      s("apid", "Running", "ok"),
      s("etcd", "Running", "fail"),
      s("udevd", "Failed", "unknown"),
      s("cri", "Running", "unknown"),
    ]);
    expect(ranked.map((x) => x.id)).toEqual([
      "etcd",
      "udevd",
      "apid",
      "cri",
      "kubelet",
    ]);
  });

  test("ログは上限まで溜め、つなぎ直したら消す", () => {
    const b = new LogBuffer(3);
    b.push({ t: "log", source: "kernel", lines: ["1", "2"] });
    b.push({ t: "log", source: "kernel", lines: ["3", "4"] });
    expect(b.rows).toEqual(["2", "3", "4"]);
    const v = b.version;
    b.push({ t: "log", source: "kernel", lines: ["5"], reset: true });
    expect(b.rows).toEqual(["5"]);
    expect(b.length).toBe(1);
    expect(b.version).toBeGreaterThan(v);
  });
});
