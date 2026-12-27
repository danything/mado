// エージェントの先へ、WebRTC の DataChannel でブラウザから直接つなぐ(docs/agent.md の「流れ」)。
// offer は候補が揃うのを待ってから送る(trickle にしない)。mado の POST /api/rtc/<先> がエージェントへ回し、answer を返す。
// DataChannel `rdp`(順序あり・再送あり)が開いたら、その上で RDCleanPath から先を今と同じに話す。
// 開かなければ呼んだ側(openTransport)が mado の中継(/wt・/ws)に移る。

import { RtcStream } from "./stream.ts";

/** DataChannel の名前。エージェントはこの名前の 1 本目だけを受ける */
export const RTC_LABEL = "rdp";
/** ICE の候補が揃うのを待つ時間。STUN が返らなくても、集まった分で offer を送る */
export const RTC_GATHER_TIMEOUT_MS = 5000;
/** answer を受けてから DataChannel が開くのを待つ時間。開かなければ mado の中継に移る */
export const RTC_OPEN_TIMEOUT_MS = 5000;

export type RtcOptions = {
  /** mado の POST /api/rtc/<先> */
  url: string;
  /** STUN の URL(mado の設定の stun)。空なら同じ網の候補だけ */
  stun: string[];
  /** 中止になったら、途中の PeerConnection を閉じる */
  signal?: AbortSignal;
};

/** offer の SDP を送って answer の SDP を受ける */
export type Signal = (offer: string) => Promise<string>;

/** mado の POST /api/rtc/<先>。だめなら mado の言葉と HTTP の status で失敗する */
export const postOffer =
  (url: string): Signal =>
  async (sdp) => {
    const res = await fetch(url, {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify({ sdp }),
      cache: "no-store",
    });
    if (!res.ok)
      throw new Error(
        `${(await res.text()) || res.statusText} (${res.status})`,
      );
    return ((await res.json()) as { sdp: string }).sdp;
  };

/** 候補が揃うまで待つ。ms を過ぎたら揃っていなくても進む */
function gathered(pc: RTCPeerConnection, ms: number): Promise<void> {
  if (pc.iceGatheringState === "complete") return Promise.resolve();
  return new Promise((resolve) => {
    const done = () => {
      clearTimeout(timer);
      pc.removeEventListener("icegatheringstatechange", check);
      resolve();
    };
    const check = () => {
      if (pc.iceGatheringState === "complete") done();
    };
    const timer = setTimeout(done, ms);
    pc.addEventListener("icegatheringstatechange", check);
  });
}

/** DataChannel が開くまで待つ。閉じたか ms を過ぎたら失敗する */
function opened(dc: RTCDataChannel, ms: number): Promise<void> {
  if (dc.readyState === "open") return Promise.resolve();
  return new Promise((resolve, reject) => {
    const finish = (e?: Error) => {
      clearTimeout(timer);
      dc.removeEventListener("open", onOpen);
      dc.removeEventListener("close", onClose);
      if (e) reject(e);
      else resolve();
    };
    const onOpen = () => finish();
    const onClose = () => finish(new Error("DataChannel が開く前に閉じた"));
    const timer = setTimeout(
      () => finish(new Error(`DataChannel が ${ms} ms で開かない`)),
      ms,
    );
    dc.addEventListener("open", onOpen);
    dc.addEventListener("close", onClose);
  });
}

/**
 * PeerConnection を作って offer を送り、DataChannel `rdp` が開いたら RtcStream を返す。
 * 失敗したら PeerConnection を閉じて例外にする
 */
export async function openRtc(
  o: RtcOptions,
  signal: Signal = postOffer(o.url),
  gatherMs = RTC_GATHER_TIMEOUT_MS,
  openMs = RTC_OPEN_TIMEOUT_MS,
): Promise<RtcStream> {
  const pc = new RTCPeerConnection({
    iceServers: o.stun.length ? [{ urls: o.stun }] : [],
  });
  const stop = () => pc.close();
  o.signal?.addEventListener("abort", stop);
  try {
    const dc = pc.createDataChannel(RTC_LABEL);
    dc.binaryType = "arraybuffer";
    await pc.setLocalDescription();
    await gathered(pc, gatherMs);
    const offer = pc.localDescription?.sdp;
    if (!offer) throw new Error("offer を作れない");
    o.signal?.throwIfAborted();
    const answer = await signal(offer);
    await pc.setRemoteDescription({ type: "answer", sdp: answer });
    await opened(dc, openMs);
    return new RtcStream(pc, dc);
  } catch (e) {
    pc.close();
    throw e;
  } finally {
    o.signal?.removeEventListener("abort", stop);
  }
}
