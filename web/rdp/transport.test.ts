// 中継への道の選び方(エージェントの先は WebRTC を先に試し、だめなら WebSocket にする)と、証明書を確かめてから CredSSP に進むこと。

import { describe, expect, test } from "../testing.ts";
import { fromHex } from "./bytes.ts";
import { connect, openTransport, type TransportOpeners } from "./connect.ts";
import * as der from "./der.ts";
import type { Transport } from "./stream.ts";

const fake = (name: string): Transport =>
  ({ name, close() {}, write() {} }) as unknown as Transport;

/** RDCleanPath の成功の応答を 1 つ返し、書かれたものを覚える道 */
function relay(cert: Uint8Array) {
  let rest = der.tlv(
    der.SEQUENCE,
    der.field(0, der.integer(3390)),
    // X.224 の接続確認(HYBRID を選んだ)
    der.field(
      6,
      der.octets(fromHex("03000013 0e d0 0000 1234 00 02 00 0800 02000000")),
    ),
    der.field(7, der.tlv(der.SEQUENCE, der.octets(cert))),
  );
  const written: Uint8Array[] = [];
  let closed = false;
  const stream = {
    async peek(n: number) {
      if (n > rest.length) throw new Error("もう無い");
      return rest.subarray(0, n);
    },
    async read(n: number) {
      if (n > rest.length) throw new Error("もう無い");
      const o = rest.subarray(0, n);
      rest = rest.subarray(n);
      return o;
    },
    write(b: Uint8Array) {
      written.push(b);
    },
    close() {
      closed = true;
    },
  } as unknown as Transport;
  return { stream, written, closed: () => closed };
}

describe("connect と RDP サーバーの証明書", () => {
  const cert = fromHex("3003020101");
  const options = (checkCert: (c: Uint8Array) => Promise<void>) => ({
    url: "wss://h/ws",
    token: "t.k",
    destination: "この PC",
    username: "alice",
    password: "secret",
    width: 800,
    height: 600,
    checkCert,
  });

  test("証明書を断ったら、RDCleanPath の要求のほかは何も送らずに閉じる", async () => {
    const r = relay(cert);
    let seen: Uint8Array | undefined;
    await expect(
      connect(
        options(async (c) => {
          seen = c;
          throw new Error("証明書を信頼しなかった");
        }),
        { ws: async () => r.stream },
      ),
    ).rejects.toThrow("証明書を信頼しなかった");
    expect(seen).toEqual(cert);
    expect(r.written.length).toBe(1);
    expect(r.closed()).toBe(true);
  });

  test("証明書を確かめてから CredSSP に進む", async () => {
    const r = relay(cert);
    const order: string[] = [];
    await expect(
      connect(
        options(async () => {
          order.push(`check ${r.written.length}`);
        }),
        { ws: async () => r.stream },
      ),
      // 試験の証明書には公開鍵が無いので、CredSSP が鍵を取り出すところで止まる
    ).rejects.toThrow("DER");
    // 確かめた時点では要求しか送っていない
    expect(order).toEqual(["check 1"]);
  });
});

describe("openTransport", () => {
  const rtc = { url: "/api/rtc/OD00", stun: ["stun:stun.example:3478"] };

  /** rtc の結果を渡して開き、呼んだ順と、選んだ道と、ログを返す */
  async function open(
    o: { rtc?: typeof rtc },
    openRtc?: () => Promise<Transport>,
    openWs: () => Promise<Transport> = async () => fake("ws"),
  ) {
    const calls: string[] = [];
    const logs: string[] = [];
    const openers: TransportOpeners = {
      rtc:
        openRtc &&
        ((r) => {
          calls.push(`rtc ${r.url} ${r.stun.join(",")}`);
          return openRtc();
        }),
      ws: (url) => {
        calls.push(`ws ${url}`);
        return openWs();
      },
    };
    const { kind } = await openTransport(
      { url: "wss://h/ws", onLog: (l) => logs.push(l), ...o },
      openers,
    );
    return { kind, calls, logs };
  }
  const RTC = "rtc /api/rtc/OD00 stun:stun.example:3478";
  const WS = "ws wss://h/ws";

  test("WebRTC が開けばそれを使う", async () => {
    const r = await open({ rtc }, async () => fake("rtc"));
    expect(r.kind).toBe("WebRTC");
    expect(r.calls).toEqual([RTC]);
  });

  test("WebRTC が開かなければ mado の中継に移る", async () => {
    const r = await open({ rtc }, () =>
      Promise.reject(new Error("DataChannel が 5000 ms で開かない")),
    );
    expect(r.kind).toBe("WebSocket");
    expect(r.calls).toEqual([RTC, WS]);
    expect(r.logs[0]).toContain("開かない");
  });

  test("エージェントの先でなければ WebRTC は試さない", async () => {
    const r = await open({}, async () => fake("rtc"));
    expect(r.kind).toBe("WebSocket");
    expect(r.calls).toEqual([WS]);
  });

  test("ブラウザに WebRTC が無ければ WebSocket だけ", async () => {
    const r = await open({ rtc });
    expect(r.kind).toBe("WebSocket");
    expect(r.calls).toEqual([WS]);
  });

  test("WebSocket も開けなければ失敗する", async () => {
    await expect(
      open(
        { rtc },
        () => Promise.reject(new Error("no p2p")),
        () => Promise.reject(new Error("cannot open")),
      ),
    ).rejects.toThrow("cannot open");
  });
});
