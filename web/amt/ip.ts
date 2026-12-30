// AMT の有線の IPv4 の設定(AMT_EthernetPortSettings)を読み、変える(docs/amt-ip.md)。

import { LoginRequired, Unreachable, type WsmanClient } from "./client.ts";
import {
  AMT_SCHEMA,
  envelope,
  escapeXml,
  instanceFields,
  TRANSFER,
} from "./wsman.ts";

const CLASS = "AMT_EthernetPortSettings";
const URI = `${AMT_SCHEMA}${CLASS}`;
/** 有線の口。無線は 1 */
const WIRED = { InstanceID: "Intel(r) AMT Ethernet Port Settings 0" };

/** 画面の欄の名前・WS-Man の欄・表示の名前 */
const ADDRESSES = [
  ["ip", "IPAddress", "IP アドレス"],
  ["mask", "SubnetMask", "サブネットマスク"],
  ["gateway", "DefaultGateway", "ゲートウェイ"],
  ["dns1", "PrimaryDNS", "DNS 1"],
  ["dns2", "SecondaryDNS", "DNS 2"],
] as const;
export type AddressKey = (typeof ADDRESSES)[number][0];

/** 無いものは空の文字(AMT の 0.0.0.0 も空にする) */
export type IpSettings = { dhcp: boolean } & Record<AddressKey, string>;
export type IpState = IpSettings & {
  /** 固定のとき、OS と同じ固定 IP を使う(SharedStaticIp)・OS の IP に合わせる(IpSyncEnabled) */
  shared: boolean;
  sync: boolean;
};

/** Put で送らない欄。読み取り専用 */
const READ_ONLY = new Set([
  "MACAddress",
  "LinkControl",
  "SharedDynamicIP",
  "WLANLinkProtectionLevel",
]);

export const getIp = (): string =>
  envelope({
    action: `${TRANSFER}Get`,
    resourceUri: URI,
    selectors: WIRED,
    body: "",
  });

/** AMT は、無いものを 0.0.0.0 で表す */
const blank = (v = ""): string => (v.trim() === "0.0.0.0" ? "" : v.trim());

/** 画面の欄に入れた値から作る。DHCP なら欄は使わないので空 */
export const ipSettings = (
  dhcp: boolean,
  values: Partial<Record<AddressKey, string>>,
): IpSettings => ({
  dhcp,
  ...(Object.fromEntries(
    ADDRESSES.map(([k]) => [k, dhcp ? "" : blank(values[k])]),
  ) as Record<AddressKey, string>),
});

export function parseIp(xml: string): IpState {
  const f = new Map(instanceFields(xml, CLASS));
  const address = (name: string) => {
    return blank(f.get(name));
  };
  const dhcp = f.get("DHCPEnabled") === "true";
  return {
    dhcp,
    ip: address("IPAddress"),
    mask: address("SubnetMask"),
    gateway: address("DefaultGateway"),
    dns1: address("PrimaryDNS"),
    dns2: address("SecondaryDNS"),
    shared: !dhcp && f.get("SharedStaticIp") === "true",
    sync: !dhcp && f.get("IpSyncEnabled") === "true",
  };
}

/** OS と同じ固定 IP を使い続けるか。DHCP にするか IP アドレスを変えるなら、使わない */
const keepsShared = (before: IpState, want: IpSettings): boolean =>
  before.shared && !want.dhcp && want.ip === before.ip;

/** Get の返事を元に、変える欄だけを直した Put。ほかの欄(繰り返しの LinkPolicy も)はそのまま送り返す */
export function putIp(getReply: string, want: IpSettings): string {
  const set = new Map<string, string>([["DHCPEnabled", String(want.dhcp)]]);
  if (!want.dhcp) {
    set.set("IpSyncEnabled", "false");
    for (const [key, name] of ADDRESSES) set.set(name, want[key] || "0.0.0.0");
  }
  if (!keepsShared(parseIp(getReply), want)) set.set("SharedStaticIp", "false");
  const addresses = new Set<string>(ADDRESSES.map(([, name]) => name));
  const fields = instanceFields(getReply, CLASS)
    // DHCP で IP の欄を送ると、AMT は断る
    .filter(([k]) => !READ_ONLY.has(k) && !(want.dhcp && addresses.has(k)))
    .map(([k, v]): [string, string] => {
      const next = set.get(k) ?? v;
      set.delete(k);
      return [k, next];
    });
  return envelope({
    action: `${TRANSFER}Put`,
    resourceUri: URI,
    selectors: WIRED,
    body:
      `<r:${CLASS} xmlns:r="${URI}">` +
      [...fields, ...set]
        .map(([k, v]) => `<r:${k}>${escapeXml(v)}</r:${k}>`)
        .join("") +
      `</r:${CLASS}>`,
  });
}

/** IPv4 のアドレスを数にする。形が違えば undefined */
function ipv4(s: string): number | undefined {
  const parts = s.split(".");
  if (
    parts.length !== 4 ||
    !parts.every((p) => /^(0|[1-9]\d{0,2})$/.test(p) && Number(p) <= 255)
  )
    return undefined;
  return parts.reduce((n, p) => n * 256 + Number(p), 0);
}

/** 入れた値の間違い(最初の 1 つ)。無ければ undefined */
export function checkIp(
  want: IpSettings,
): { key: AddressKey; message: string } | undefined {
  if (want.dhcp) return undefined;
  const n = {} as Record<AddressKey, number>;
  for (const [key, , label] of ADDRESSES) {
    const required = key === "ip" || key === "mask";
    if (!want[key] && !required) continue;
    const v = ipv4(want[key]);
    if (v === undefined)
      return { key, message: `${label}は 10.0.0.1 のような形で書いてください` };
    n[key] = v;
  }
  // サブネットの中のアドレスの数。1 が左から続くマスクなら 2 のべきになる(/30 なら 4、/1 なら 2^31)
  const size = 2 ** 32 - n.mask;
  if (size < 4 || size > 2 ** 31 || !Number.isInteger(Math.log2(size)))
    return { key: "mask", message: "サブネットマスクが正しくありません" };
  /** サブネットの中の番号で、0 はネットワークアドレス、最後はブロードキャストアドレス */
  const usable = (v: number) => v % size !== 0 && v % size !== size - 1;
  const first = Math.floor(n.ip / 2 ** 24);
  if (first < 1 || first > 223 || first === 127 || !usable(n.ip))
    return {
      key: "ip",
      message: "この IP アドレスは機械に割り当てられません",
    };
  if (want.gateway) {
    if (Math.floor(n.gateway / size) !== Math.floor(n.ip / size))
      return {
        key: "gateway",
        message: "ゲートウェイが IP アドレスと同じサブネットにありません",
      };
    if (n.gateway === n.ip || !usable(n.gateway))
      return { key: "gateway", message: "ゲートウェイが正しくありません" };
  }
  return undefined;
}

/** 変わる項目を「名前: 前 → 後」で並べる。無ければ空 */
export function ipChanges(before: IpState, want: IpSettings): string[] {
  const out: string[] = [];
  if (before.dhcp !== want.dhcp)
    out.push(
      `割り当て: ${before.dhcp ? "DHCP" : "固定"} → ${want.dhcp ? "DHCP" : "固定"}`,
    );
  if (want.dhcp) {
    if (out.length > 0)
      out.push(`IP アドレス: ${before.ip || "なし"} → DHCP で決まるもの`);
  } else
    for (const [key, , label] of ADDRESSES)
      if (before[key] !== want[key])
        out.push(`${label}: ${before[key] || "なし"} → ${want[key] || "なし"}`);
  if (
    out.length > 0 &&
    ((before.shared && !keepsShared(before, want)) ||
      (before.sync && !want.dhcp))
  )
    out.push("OS と同じ固定 IP を使う設定: あり → なし");
  return out;
}

export const ipText = (s: IpSettings): string =>
  `${s.dhcp ? "DHCP" : "固定"}・${s.ip || "IP アドレスなし"}`;

/** 読み直しを始めるまで・読み直す間隔・諦めるまで(ミリ秒) */
const FIRST_MS = 10_000;
const EVERY_MS = 5_000;
const LIMIT_MS = 45_000;

export type Clock = { now: () => number; sleep: (ms: number) => Promise<void> };
const clock: Clock = {
  now: () => performance.now(),
  sleep: (ms) => new Promise((r) => setTimeout(r, ms)),
};

/** done なら頼んだとおり。state は最後の読み直しで読めたもの。無ければ変わったか分からない(error は途中でやめた理由) */
export type IpResult = { done: boolean; state?: IpState; error?: Error };

/**
 * 設定を書き込み、頼んだとおりになるまで読み直す。
 * 書き込む前か、AMT が断ったときは例外(変わっていない)。live は、画面を閉じていたら例外にする
 */
export async function changeIp(
  amt: Pick<WsmanClient, "call">,
  want: IpSettings,
  live: () => void = () => {},
  { now, sleep }: Clock = clock,
): Promise<IpResult> {
  const current = await amt.call(getIp());
  live();
  const start = now();
  try {
    await amt.call(putIp(current, want));
  } catch (e) {
    // 返事が無いのは、切り替わって切れたのかもしれない。503 は送る前に断られている
    if (!(e instanceof Unreachable) || e.status === 503) throw e;
  }
  await sleep(FIRST_MS);
  for (;;) {
    live();
    let state: IpState | undefined;
    try {
      state = parseIp(await amt.call(getIp()));
    } catch (e) {
      if (e instanceof LoginRequired) throw e;
      if (!(e instanceof Unreachable))
        return { done: false, error: e as Error };
    }
    const done =
      !!state && (want.dhcp ? state.dhcp : same(state, want) && !state.sync);
    if ((done && state?.ip) || now() - start + EVERY_MS > LIMIT_MS)
      return { done, state };
    await sleep(EVERY_MS);
  }
}

const same = (a: IpSettings, b: IpSettings): boolean =>
  a.dhcp === b.dhcp && ADDRESSES.every(([key]) => a[key] === b[key]);
