// エージェントへの WebRTC の道(rtc.ts と stream.ts の RtcStream)。エージェントの代わりに、同じページの中の 2 つ目の
// RTCPeerConnection が answer を作って DataChannel `rdp` を受ける(候補は同じ PC の host の候補だけ)。

import { describe, expect, test } from "../testing.ts";
import { openRtc, RTC_LABEL, type Signal } from "./rtc.ts";
import { RTC_CHUNK, StreamClosed } from "./stream.ts";

/** 候補が揃うまで待つ */
const gathered = (pc: RTCPeerConnection) =>
  pc.iceGatheringState === "complete"
    ? Promise.resolve()
    : new Promise<void>((r) =>
        pc.addEventListener("icegatheringstatechange", () => {
          if (pc.iceGatheringState === "complete") r();
        }),
      );

const noCandidates = (sdp: string) =>
  sdp
    .split("\r\n")
    .filter((l) => !l.startsWith("a=candidate:"))
    .join("\r\n");

/**
 * エージェントの代わり。受けた DataChannel のメッセージを、受けた大きさのまま覚え、echo なら返す。
 * strip なら offer と answer の候補を消す(つながらない)
 */
function fakeAgent(o: { echo?: boolean; strip?: boolean } = {}) {
  const pc = new RTCPeerConnection();
  const sizes: number[] = [];
  const labels: string[] = [];
  let channel: RTCDataChannel | undefined;
  pc.addEventListener("datachannel", (e) => {
    labels.push(e.channel.label);
    channel = e.channel;
    e.channel.binaryType = "arraybuffer";
    e.channel.addEventListener("message", (m) => {
      const b = new Uint8Array(m.data as ArrayBuffer);
      sizes.push(b.length);
      if (o.echo) e.channel.send(b);
    });
  });
  const signal: Signal = async (offer) => {
    await pc.setRemoteDescription({
      type: "offer",
      sdp: o.strip ? noCandidates(offer) : offer,
    });
    await pc.setLocalDescription();
    await gathered(pc);
    const sdp = pc.localDescription?.sdp ?? "";
    return o.strip ? noCandidates(sdp) : sdp;
  };
  /** 相手の datachannel の知らせは、こちらで開いたのより後に来ることがある */
  const accepted = async () => {
    const t0 = performance.now();
    while (!channel) {
      if (performance.now() - t0 > 3000)
        throw new Error("datachannel が来ない");
      await new Promise((r) => setTimeout(r, 10));
    }
    return channel;
  };
  return { pc, sizes, labels, signal, channel: () => channel, accepted };
}

describe("openRtc", () => {
  test("DataChannel `rdp` が開き、読み書きできる", async () => {
    const agent = fakeAgent({ echo: true });
    const s = await openRtc({ url: "", stun: [] }, agent.signal);
    try {
      await agent.accepted();
      expect(agent.labels).toEqual([RTC_LABEL]);
      s.write(new Uint8Array([1, 2, 3]));
      expect([...(await s.read(3))]).toEqual([1, 2, 3]);
    } finally {
      s.close();
      agent.pc.close();
    }
  });

  test("大きなものは 16 KiB ずつに切って送り、受け手は溜めて読める", async () => {
    const agent = fakeAgent({ echo: true });
    const s = await openRtc({ url: "", stun: [] }, agent.signal);
    try {
      const big = new Uint8Array(RTC_CHUNK * 5 + 123).map((_, i) => i & 255);
      s.write(big);
      const back = await s.read(big.length);
      expect(back.length).toBe(big.length);
      expect(back.every((b, i) => b === (i & 255))).toBe(true);
      expect(Math.max(...agent.sizes)).toBe(RTC_CHUNK);
      expect(agent.sizes.length).toBe(6);
    } finally {
      s.close();
      agent.pc.close();
    }
  });

  test("送り先が読むより速く書いても、溜まった分を待ってから送る", async () => {
    const agent = fakeAgent();
    const s = await openRtc({ url: "", stun: [] }, agent.signal);
    try {
      // RTC_HIGH_WATER(1 MiB)を超える分を一度に書く。待たずに送ると channel が閉じる
      const total = 4 * 1024 * 1024;
      s.write(new Uint8Array(total));
      const t0 = performance.now();
      while (agent.sizes.reduce((a, b) => a + b, 0) < total) {
        if (performance.now() - t0 > 10000) throw new Error("届き切らない");
        await new Promise((r) => setTimeout(r, 20));
      }
      expect(agent.channel()?.readyState).toBe("open");
    } finally {
      s.close();
      agent.pc.close();
    }
  }, 15000);

  test("相手が閉じたら読む側が StreamClosed になる", async () => {
    const agent = fakeAgent();
    const s = await openRtc({ url: "", stun: [] }, agent.signal);
    (await agent.accepted()).close();
    await expect(s.read(1)).rejects.toBeInstanceOf(StreamClosed);
    s.close();
    agent.pc.close();
  });

  test("answer をもらえなければ失敗する", async () => {
    await expect(
      openRtc({ url: "", stun: [] }, () =>
        Promise.reject(
          new Error("エージェントが mado につながっていない (503)"),
        ),
      ),
    ).rejects.toThrow("503");
  });

  test("answer の後で DataChannel が開かなければ時間で失敗する", async () => {
    const agent = fakeAgent({ strip: true });
    await expect(
      openRtc({ url: "", stun: [] }, agent.signal, 5000, 500),
    ).rejects.toThrow("開かない");
    agent.pc.close();
  });
});
