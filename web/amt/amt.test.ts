import { describe, expect, test } from "../testing.ts";
import {
  FAKE,
  fakeIso,
  FakeWsman,
  pipe,
  serveIder,
  serveRedirect,
} from "./amt.fixture.ts";
import {
  AmtAuthError,
  LoginRequired,
  Unreachable,
  WsmanClient,
} from "./client.ts";
import {
  authorization,
  digestResponse,
  md5hex,
  parseChallenge,
  parseDigestParams,
} from "./digest.ts";
import { IderSession } from "./ider.ts";
import {
  changeIp,
  checkIp,
  getIp,
  ipChanges,
  type IpSettings,
  ipSettings,
  parseIp,
  putIp,
} from "./ip.ts";
import {
  AUTH,
  digestAnswer,
  digestHello,
  MSG,
  RedirectAuthError,
  SolSession,
} from "./redirect.ts";
import { explainRedirectError, POWER_ACTIONS, powerButtons } from "./view.ts";
import {
  bootSettingFields,
  clearBootOrder,
  element,
  enumerate,
  fault,
  getBootSettings,
  instanceFields,
  parsePower,
  powerStateName,
  pull,
  putBootSettingsForIder,
  requestPowerStateChange,
  RESOURCE,
  setBootConfigRole,
} from "./wsman.ts";

describe("Digest", () => {
  test("MD5 の既知の値", () => {
    expect(md5hex("")).toBe("d41d8cd98f00b204e9800998ecf8427e");
    expect(md5hex("The quick brown fox jumps over the lazy dog")).toBe(
      "9e107d9d372bb6826bd81d3542a419d6",
    );
  });

  test("RFC 2617 の例と同じ応答になる", () => {
    expect(
      digestResponse({
        username: "Mufasa",
        password: "Circle Of Life",
        realm: "testrealm@host.com",
        nonce: "dcd98b7102dd2f0e8b11d0f600bfb0c093",
        method: "GET",
        uri: "/dir/index.html",
        qop: "auth",
        nc: "00000001",
        cnonce: "0a4f113b",
      }),
    ).toBe("6629fae49393a05397450978507c4ef1");
  });

  test("WWW-Authenticate を読む", () => {
    const c = parseChallenge(
      'Digest realm="Digest:ABC", nonce="n\\"1", stale="false", qop="auth,auth-int", opaque=xyz',
    );
    expect(c).toEqual({
      realm: "Digest:ABC",
      nonce: 'n"1',
      qop: "auth,auth-int",
      opaque: "xyz",
      algorithm: undefined,
      stale: false,
    });
    expect(parseChallenge('Basic realm="x"')).toBeUndefined();
  });

  test("Authorization に要るものが揃い、送り先の検証と同じ応答になる", () => {
    const ch = { realm: "Digest:ABC", nonce: "abc", qop: "auth", opaque: "o" };
    const h = authorization(ch, "admin", "pw", "POST", "/wsman", 2, "cn");
    const p = parseDigestParams(h);
    expect(p).toMatchObject({
      username: "admin",
      realm: "Digest:ABC",
      nonce: "abc",
      uri: "/wsman",
      qop: "auth",
      nc: "00000002",
      cnonce: "cn",
      opaque: "o",
    });
    expect(p?.response).toBe(
      digestResponse({
        username: "admin",
        password: "pw",
        realm: "Digest:ABC",
        nonce: "abc",
        method: "POST",
        uri: "/wsman",
        qop: "auth",
        nc: "00000002",
        cnonce: "cn",
      }),
    );
    // パスワードそのものは入らない
    expect(h).not.toContain('pw"');
  });
});

describe("WS-Man の封筒", () => {
  test("列挙と Pull", () => {
    const e = enumerate(RESOURCE.associatedPower, "uuid:1");
    expect(e).toContain(
      '<a:Action s:mustUnderstand="true">http://schemas.xmlsoap.org/ws/2004/09/enumeration/Enumerate</a:Action>',
    );
    expect(e).toContain('<a:To s:mustUnderstand="true">/wsman</a:To>');
    expect(e).toContain(
      `<w:ResourceURI s:mustUnderstand="true">${RESOURCE.associatedPower}</w:ResourceURI>`,
    );
    expect(e).toContain(
      '<a:MessageID s:mustUnderstand="true">uuid:1</a:MessageID>',
    );
    const p = pull(RESOURCE.associatedPower, "a<b");
    expect(p).toContain("<EnumerationContext>a&lt;b</EnumerationContext>");
  });

  test("電源の操作は PowerManagementService の決まった selector と PowerState", () => {
    const x = requestPowerStateChange(10);
    expect(x).toContain(
      "http://schemas.dmtf.org/wbem/wscim/1/cim-schema/2/CIM_PowerManagementService/RequestPowerStateChange",
    );
    expect(x).toContain(
      '<w:Selector Name="Name">Intel(r) AMT Power Management Service</w:Selector>',
    );
    expect(x).toContain("<r:PowerState>10</r:PowerState>");
    expect(x).toContain('<Selector Name="Name">ManagedSystem</Selector>');
  });

  test("返事から電源の状態を拾う(RequestedPowerState とは区別する)", () => {
    const wsman = new FakeWsman();
    wsman.powerState = 8;
    const xml = wsman["soap"](pull(RESOURCE.associatedPower, "ctx-1"));
    expect(parsePower(xml)).toEqual({ state: 8, available: [2] });
    expect(powerStateName(8)).toBe("オフ(S5)");
    expect(element(xml, "EnumerationContext")).toBeUndefined();
  });

  test("Fault の理由を拾う", () => {
    const xml =
      '<a:Envelope><a:Body><a:Fault><a:Code><a:Value>a:Sender</a:Value></a:Code><a:Reason><a:Text xml:lang="en-US">Bad &amp; wrong</a:Text></a:Reason></a:Fault></a:Body></a:Envelope>';
    expect(fault(xml)).toBe("Bad & wrong");
    expect(fault("<a:Body><x/></a:Body>")).toBeUndefined();
  });

  test("出す電源の操作は AMT が頼めるものに従う", () => {
    // 14 は AMT が挙げていないので出さない。電源の入れ直し(5)は挙げていても出さない
    const on = powerButtons({ state: 2, available: [5, 8, 10, 12] });
    expect(on.map((a) => a.value)).toEqual([12, 10, 8]);
    expect(on.map((a) => a.label)).toEqual([
      "シャットダウン",
      "強制再起動",
      "強制電源オフ",
    ]);
    // 切れていれば電源オンだけ
    expect(
      powerButtons({ state: 8, available: [2] }).map((a) => a.value),
    ).toEqual([2]);
    // 挙げていなければ、今の状態で決める(OS の対応が要るものは出さない)
    expect(
      powerButtons({ state: 8, available: [] }).map((a) => a.value),
    ).toEqual([2]);
    expect(
      powerButtons({ state: 2, available: [] }).map((a) => a.value),
    ).toEqual([10, 8]);
    // 中からは電源を切る操作を出さない(切ると道が消える)
    expect(
      powerButtons({ state: 2, available: [8, 10, 12, 14] }, true).map(
        (a) => a.value,
      ),
    ).toEqual([14, 10]);
  });

  test("1 回押しで実行するのは電源オンだけ。動いている PC に影響する操作は 2 回押し", () => {
    expect(POWER_ACTIONS.filter((a) => a.once).map((a) => a.value)).toEqual([
      2,
    ]);
  });
});

/** mado の /api/amt/<name>/wsman と同じに、WWW-Authenticate を x-amt-authenticate に移す */
function viaMado(amt: FakeWsman, seen: string[] = []) {
  return async (url: string, init: RequestInit) => {
    seen.push(url);
    const headers = init.headers as Record<string, string>;
    const r = amt.handle({
      authorization: headers.authorization,
      body: String(init.body),
    });
    return new Response(r.body, {
      status: r.status,
      headers: r.authenticate ? { "x-amt-authenticate": r.authenticate } : {},
    });
  };
}

describe("WS-Man のクライアント", () => {
  test("Digest で状態を読み、電源を操作する", async () => {
    const amt = new FakeWsman();
    const urls: string[] = [];
    const c = new WsmanClient(
      "Z440 の AMT",
      FAKE.username,
      FAKE.password,
      viaMado(amt, urls),
    );
    expect(await c.power()).toEqual({ state: 2, available: [5, 8, 10] });
    expect(await c.changePower(8)).toBe(0);
    expect(amt.requests).toEqual([8]);
    expect((await c.power()).state).toBe(8);
    expect(urls[0]).toBe("/api/amt/Z440%20%E3%81%AE%20AMT/wsman");
    // 1 回目だけ 401 を受け、あとは同じ nonce で nc を増やして送る
    expect(amt.authorizations.length).toBe(5);
    expect(amt.authorizations.every((a) => !a.includes(FAKE.password))).toBe(
      true,
    );
  });

  test("nonce が切れたら 1 度だけ取り直す", async () => {
    const amt = new FakeWsman();
    const c = new WsmanClient("z", FAKE.username, FAKE.password, viaMado(amt));
    await c.power();
    amt.expireNonce();
    expect((await c.power()).state).toBe(2);
  });

  test("パスワードが違えば 2 度目で諦める", async () => {
    const amt = new FakeWsman();
    let calls = 0;
    const f = viaMado(amt);
    const c = new WsmanClient("z", FAKE.username, "wrong", (u, i) => {
      calls++;
      return f(u, i);
    });
    await expect(c.power()).rejects.toBeInstanceOf(AmtAuthError);
    expect(calls).toBe(2);
  });

  test("mado のログインが切れていれば LoginRequired", async () => {
    const c = new WsmanClient("z", "a", "b", async () =>
      Response.json({ login: "/login?to=/" }, { status: 401 }),
    );
    await expect(c.power()).rejects.toBeInstanceOf(LoginRequired);
  });
});

describe("リダイレクト(SOL)", () => {
  test("Digest の 1 回目と応答の形", () => {
    const h = digestHello("admin", AUTH.digest);
    // 0x13、種類 4、長さ = ユーザー名 + uri + 8
    expect([...h.subarray(0, 5)]).toEqual([MSG.authenticate, 0, 0, 0, 4]);
    expect(new DataView(h.buffer).getUint32(5, true)).toBe(
      5 + "/RedirectionService".length + 8,
    );
    const a = digestAnswer(
      "admin",
      "pw",
      { realm: "R", nonce: "N", qop: "auth" },
      AUTH.digest,
      "C",
    );
    const len = new DataView(a.buffer).getUint32(5, true);
    expect(a.length).toBe(9 + len);
    const response = digestResponse({
      username: "admin",
      password: "pw",
      realm: "R",
      nonce: "N",
      method: "POST",
      uri: "/RedirectionService",
      qop: "auth",
      nc: "00000002",
      cnonce: "C",
    });
    expect(new TextDecoder().decode(a)).toContain(response);
    expect(new TextDecoder().decode(a)).not.toContain("pw");
  });

  test("認証して SOL を開き、出力と入力が通り、閉じると終わりを伝える", async () => {
    const [client, server] = pipe();
    const amt = serveRedirect(server, { banner: "Talos\r\n" });
    const sol = await SolSession.start(client, {
      username: FAKE.username,
      password: FAKE.password,
      heartbeatMs: 10,
    });
    const got: string[] = [];
    let wake = () => {};
    sol.onData = (b) => {
      got.push(new TextDecoder().decode(b));
      wake();
    };
    const until = async (s: string) => {
      while (!got.join("").includes(s))
        await new Promise<void>((r) => {
          wake = r;
        });
    };
    await until("Talos\r\n");
    sol.send(new TextEncoder().encode("help\r"));
    await until("HELP\r");
    // 生存確認が何度か流れても壊れない
    await new Promise((r) => setTimeout(r, 50));
    sol.close();
    expect(await amt).toBe("ended");
    expect(await sol.done).toBeString();
  });

  test("パスワードが違えば RedirectAuthError", async () => {
    const [client, server] = pipe();
    const amt = serveRedirect(server);
    await expect(
      SolSession.start(client, { username: FAKE.username, password: "x" }),
    ).rejects.toBeInstanceOf(RedirectAuthError);
    expect(await amt).toBe("auth-failed");
  });
});

describe("IDE-R", () => {
  test("認証して OPEN_SESSION を済ませ、BIOS の読み出しに ISO の中身で答える", async () => {
    const [client, server] = pipe();
    const iso = fakeIso(64);
    const amt = serveIder(server);
    const ider = await IderSession.start(client, {
      username: FAKE.username,
      password: FAKE.password,
      cd: new Blob([iso as Uint8Array<ArrayBuffer>]),
    });
    const report = await amt;
    if (report === "auth-failed") throw new Error("認証に失敗した");
    expect(report.blocks).toBe(64);
    // 5 セクタ(10240 バイト)は緩衝(8192)より大きいので 2 つに分けて返す
    expect(report.read.length).toBe(5 * 2048);
    expect(report.read).toEqual(iso.subarray(16 * 2048, 21 * 2048));
    // 範囲の外は ILLEGAL REQUEST(5)
    expect(report.outOfRangeSense).toBe(0x05);
    expect(report.pong).toBe(true);
    expect(ider.stats.bytesRead).toBe(5 * 2048);
    expect(ider.stats.lastLba).toBe(20);
    expect(await ider.done).toBeString();
  });

  test("パスワードが違えば RedirectAuthError", async () => {
    const [client, server] = pipe();
    const amt = serveIder(server);
    await expect(
      IderSession.start(client, {
        username: FAKE.username,
        password: "x",
        cd: new Blob([fakeIso(1) as Uint8Array<ArrayBuffer>]),
      }),
    ).rejects.toBeInstanceOf(RedirectAuthError);
    expect(await amt).toBe("auth-failed");
  });

  test("欄はすぐ下の単純なものだけを拾い、入れ子は拾わない", () => {
    const xml =
      "<b:Body><g:AMT_X><g:A>1</g:A><g:Arr><g:In>x</g:In></g:Arr><g:B>&amp;2</g:B><g:Empty/></g:AMT_X></b:Body>";
    expect(instanceFields(xml, "AMT_X")).toEqual([
      ["A", "1"],
      ["B", "&2"],
      ["Empty", ""],
    ]);
  });
  test("1 セクタに満たない ISO は始める前に断る", async () => {
    const [client] = pipe();
    await expect(
      IderSession.start(client, {
        username: FAKE.username,
        password: FAKE.password,
        cd: new Blob([new Uint8Array(100)]),
      }),
    ).rejects.toThrow("小さすぎます");
  });
  test("AMT が IDE-R を始めなければ、失敗にして口を閉じる", async () => {
    const [client, server] = pipe();
    let closed = false;
    const close = client.close.bind(client);
    client.close = () => {
      closed = true;
      close();
    };
    // 認証のあと、OPEN_SESSION に答えずに切る
    const amt = (async () => {
      await server.read(8);
      server.close();
    })();
    await expect(
      IderSession.start(client, {
        username: FAKE.username,
        password: FAKE.password,
        cd: new Blob([fakeIso(1) as Uint8Array<ArrayBuffer>]),
      }),
    ).rejects.toThrow();
    await amt;
    expect(closed).toBe(true);
  });
  test("起動の設定は、読んだ値の UseIDER を立てて読み取り専用の欄を除いて書き戻す", () => {
    const amt = new FakeWsman();
    const got = amt["soap"](getBootSettings());
    expect(bootSettingFields(got)).toContainEqual(["UseIDER", "false"]);
    const put = putBootSettingsForIder(got);
    expect(put).toContain("<r:UseIDER>true</r:UseIDER>");
    expect(put).toContain("<r:IDERBootDevice>1</r:IDERBootDevice>");
    expect(put).toContain("<r:UseSOL>true</r:UseSOL>");
    expect(put).not.toContain("BIOSLastStatus");
    expect(put).not.toContain("OptionsCleared");
    expect(setBootConfigRole()).toContain("<r:Role>1</r:Role>");
    expect(clearBootOrder()).toContain(
      '<w:Selector Name="InstanceID">Intel(r) AMT: Boot Configuration 0</w:Selector>',
    );
  });

  test("IDE-R から起動: 設定を書き、起動の役目と順を変え、切れていれば電源を入れる", async () => {
    const amt = new FakeWsman();
    amt.powerState = 8;
    const c = new WsmanClient("z", FAKE.username, FAKE.password, viaMado(amt));
    expect(await c.bootFromIder()).toEqual({ state: 2, result: 0 });
    expect(amt.boot).toEqual(["put", "role", "order"]);
    expect(amt.requests).toEqual([2]);
    // 入っていればリセット
    expect(await c.bootFromIder()).toEqual({ state: 10, result: 0 });
  });

  test("IDE-R から起動: 途中で IDE-R が終わったら、電源は操作しない", async () => {
    const amt = new FakeWsman();
    const c = new WsmanClient("z", FAKE.username, FAKE.password, viaMado(amt));
    const got = await c
      .bootFromIder(() => {
        if (amt.boot.includes("order")) throw new Error("終わった");
      })
      .catch((e: Error) => e.message);
    expect(got).toBe("終わった");
    expect(amt.requests).toEqual([]);
  });
});

describe("リダイレクトの受け口", () => {
  test("無効なら RequestStateChange(32771)で SOL・IDE-R を有効にし、AccessLog を除いて ListenerEnabled を書き戻す", async () => {
    const amt = new FakeWsman();
    amt.redirection = { listener: false, state: 32768 };
    const c = new WsmanClient("z", FAKE.username, FAKE.password, viaMado(amt));
    expect(await c.redirection()).toEqual({
      listener: false,
      sol: false,
      ider: false,
      state: 32768,
    });
    expect(await c.enableRedirection()).toEqual({
      listener: true,
      sol: true,
      ider: true,
      state: 32771,
    });
    expect(amt.redirectionOps).toEqual(["state", "put"]);
  });

  test("有効なら何も書かない", async () => {
    const amt = new FakeWsman();
    const c = new WsmanClient("z", FAKE.username, FAKE.password, viaMado(amt));
    await c.enableRedirection();
    expect(amt.redirectionOps).toEqual([]);
  });

  test("SOL だけ有効なら状態だけ変える", async () => {
    const amt = new FakeWsman();
    amt.redirection = { listener: true, state: 32770 };
    const c = new WsmanClient("z", FAKE.username, FAKE.password, viaMado(amt));
    expect((await c.redirection()).sol).toBe(true);
    expect((await c.redirection()).ider).toBe(false);
    await c.enableRedirection();
    expect(amt.redirectionOps).toEqual(["state"]);
  });

  test("受け口に届かないときは、次にすることを言う", () => {
    expect(
      explainRedirectError(
        new Error("connection closed: cannot reach AMT (1000)"),
      ),
    ).toContain("SOL・IDE-R を有効にする");
    expect(explainRedirectError(new Error("ほか"))).toBe("ほか");
  });
});

describe("IP の設定", () => {
  const FIXED: IpSettings = {
    dhcp: false,
    ip: "10.0.1.3",
    mask: "255.255.255.0",
    gateway: "10.0.1.1",
    dns1: "",
    dns2: "",
  };
  const DHCP: IpSettings = { ...FIXED, dhcp: true };
  const client = (amt: FakeWsman) =>
    new WsmanClient("z", FAKE.username, FAKE.password, viaMado(amt));
  /** 待たずに進む時計。待った時刻を残す */
  const fakeClock = (onSleep: (now: number) => void = () => {}) => {
    let t = 0;
    return {
      now: () => t,
      sleep: async (ms: number) => {
        t += ms;
        onSleep(t);
      },
    };
  };
  const set = (amt: FakeWsman, name: string, value: string) => {
    amt.network = amt.network.map(([k, v]) => [k, k === name ? value : v]);
  };

  test("値の間違いを、その欄と一緒に返す", () => {
    const bad = (s: Partial<IpSettings>) => checkIp({ ...FIXED, ...s })?.key;
    expect(checkIp(FIXED)).toBeUndefined();
    expect(checkIp({ ...DHCP, ip: "x" })).toBeUndefined();
    expect(bad({ gateway: "" })).toBeUndefined();
    expect(
      bad({ ip: "10.0.1.6", mask: "255.255.255.252", gateway: "10.0.1.5" }),
    ).toBeUndefined();
    expect(bad({ ip: "" })).toBe("ip");
    expect(bad({ ip: "10.0.1" })).toBe("ip");
    expect(bad({ ip: "10.0.1.256" })).toBe("ip");
    expect(bad({ ip: "10.0.1.03" })).toBe("ip");
    // ネットワークアドレス・ブロードキャスト・ループバック・マルチキャスト
    expect(bad({ ip: "10.0.1.0" })).toBe("ip");
    expect(bad({ ip: "10.0.1.255" })).toBe("ip");
    expect(bad({ ip: "127.0.0.1", gateway: "" })).toBe("ip");
    expect(bad({ ip: "224.0.0.1", gateway: "" })).toBe("ip");
    expect(bad({ mask: "" })).toBe("mask");
    expect(bad({ mask: "255.0.255.0" })).toBe("mask");
    expect(bad({ mask: "0.0.0.0" })).toBe("mask");
    expect(bad({ mask: "255.255.255.254" })).toBe("mask");
    expect(bad({ gateway: "10.0.2.1" })).toBe("gateway");
    expect(bad({ gateway: "10.0.1.3" })).toBe("gateway");
    expect(bad({ gateway: "10.0.1.255" })).toBe("gateway");
    expect(bad({ dns1: "dns" })).toBe("dns1");
  });

  test("欄の 0.0.0.0 は空とみなし、DHCP なら欄を使わない", () => {
    expect(
      ipSettings(false, {
        ip: " 10.0.1.3 ",
        mask: "255.255.255.0",
        gateway: "10.0.1.1",
        dns1: "0.0.0.0",
      }),
    ).toEqual(FIXED);
    expect(ipSettings(true, { ip: "10.0.1.3" })).toEqual({
      ...DHCP,
      ip: "",
      mask: "",
      gateway: "",
    });
  });

  test("変わる項目だけを前と後で並べる", async () => {
    const amt = new FakeWsman();
    const before = parseIp(await client(amt).call(getIp()));
    expect(before.dns2).toBe("");
    expect(ipChanges(before, before)).toEqual([]);
    expect(ipChanges(before, { ...before, ip: "10.0.0.4" })).toEqual([
      "IP アドレス: 10.0.0.3 → 10.0.0.4",
    ]);
    expect(ipChanges(before, { ...before, dhcp: true })).toEqual([
      "割り当て: 固定 → DHCP",
      "IP アドレス: 10.0.0.3 → DHCP で決まるもの",
    ]);
    expect(
      ipChanges({ ...before, shared: true }, { ...before, ip: "10.0.0.4" }).at(
        -1,
      ),
    ).toBe("OS と同じ固定 IP を使う設定: あり → なし");
    // IP アドレスを変えなければ、共有は残す
    expect(
      ipChanges({ ...before, shared: true }, { ...before, dns1: "" }),
    ).toEqual(["DNS 1: 10.0.0.1 → なし"]);
  });

  test("Put は変える欄だけを直し、ほかの欄は残して、読み取り専用は送らない", async () => {
    const amt = new FakeWsman();
    set(amt, "SharedStaticIp", "true");
    const current = await client(amt).call(getIp());
    const sent = (want: IpSettings) =>
      instanceFields(putIp(current, want), "AMT_EthernetPortSettings");
    expect(sent(FIXED)).toEqual([
      ["DHCPEnabled", "false"],
      ["DefaultGateway", "10.0.1.1"],
      ["ElementName", "Intel(r) AMT Ethernet Port Settings"],
      ["IPAddress", "10.0.1.3"],
      ["InstanceID", "Intel(r) AMT Ethernet Port Settings 0"],
      ["IpSyncEnabled", "false"],
      ["LinkIsUp", "true"],
      ["LinkPolicy", "1"],
      ["LinkPolicy", "14"],
      ["PrimaryDNS", "0.0.0.0"],
      ["SecondaryDNS", "0.0.0.0"],
      ["SharedMAC", "true"],
      ["SharedStaticIp", "false"],
      ["SubnetMask", "255.255.255.0"],
    ]);
    const same = new Map(sent({ ...parseIp(current), dns1: "10.0.0.2" }));
    expect(same.get("SharedStaticIp")).toBe("true");
    const dhcp = new Map(sent(DHCP));
    expect(dhcp.get("DHCPEnabled")).toBe("true");
    expect(dhcp.get("SharedStaticIp")).toBe("false");
    for (const k of [
      "IPAddress",
      "SubnetMask",
      "DefaultGateway",
      "PrimaryDNS",
      "SecondaryDNS",
    ])
      expect(dhcp.has(k)).toBe(false);
  });

  test("書き込んで、頼んだとおりに読めたら終える", async () => {
    const amt = new FakeWsman();
    const c = client(amt);
    const clock = fakeClock();
    const r = await changeIp(c, FIXED, undefined, clock);
    expect(r.done).toBe(true);
    expect(r.state?.ip).toBe("10.0.1.3");
    expect(clock.now()).toBe(10_000);
    const d = await changeIp(c, DHCP, undefined, fakeClock());
    expect(d.done).toBe(true);
    expect(d.state?.ip).toBe("10.0.0.50");
  });

  test("DHCP で IP アドレスが付かなければ、最後まで待ってから無いまま返す", async () => {
    const amt = new FakeWsman();
    const clock = fakeClock(() => set(amt, "IPAddress", "0.0.0.0"));
    const r = await changeIp(client(amt), DHCP, undefined, clock);
    expect(r.done).toBe(true);
    expect(r.state?.ip).toBe("");
    expect(clock.now()).toBe(45_000);
  });

  test("値が変わっていなければ、done にしない", async () => {
    const amt = new FakeWsman();
    const old = amt.network;
    const r = await changeIp(
      client(amt),
      FIXED,
      undefined,
      fakeClock(() => {
        amt.network = old;
      }),
    );
    expect(r.done).toBe(false);
    expect(r.state?.ip).toBe("10.0.0.3");
  });

  /** n 回目(1 から)より後の要求を、mado がこの番号で断る */
  const failing = (amt: FakeWsman, after: number, status: number) => {
    const c = client(amt);
    let n = 0;
    return {
      call: (body: string) =>
        ++n > after
          ? Promise.reject(new Unreachable("AMT に接続できません", status))
          : c.call(body),
    };
  };

  test("読めなくなったら、変わったとも変わっていないとも言わない", async () => {
    // 1 度は古い値が読め、そのあと切り替わって届かなくなる
    const amt = new FakeWsman();
    const old = amt.network;
    const clock = fakeClock((t) => {
      if (t === 10_000) amt.network = old;
    });
    expect(
      await changeIp(failing(amt, 3, 502), FIXED, undefined, clock),
    ).toEqual({ done: false, state: undefined });
    expect(clock.now()).toBe(45_000);
  });

  test("Put の返事が無くても読み直す。送れていなければ(503)すぐ終える", async () => {
    const clock = fakeClock();
    expect(
      await changeIp(failing(new FakeWsman(), 1, 502), FIXED, undefined, clock),
    ).toEqual({ done: false, state: undefined });
    expect(clock.now()).toBe(45_000);
    const early = fakeClock();
    await expect(
      changeIp(failing(new FakeWsman(), 1, 503), FIXED, undefined, early),
    ).rejects.toThrow("接続できません");
    expect(early.now()).toBe(0);
  });

  test("AMT が断ったら、読み直さずに理由を投げる", async () => {
    const amt = new FakeWsman();
    // LinkPolicy の数が合わないと、偽の AMT は断る
    amt.network = amt.network.filter(([k]) => k !== "LinkPolicy");
    const clock = fakeClock();
    await expect(
      changeIp(client(amt), FIXED, undefined, clock),
    ).rejects.toThrow("InvalidRepresentation");
    expect(clock.now()).toBe(0);
  });

  test("読み直しで認証が通らなければ、1 度でやめて理由を返す", async () => {
    const c = client(new FakeWsman());
    let n = 0;
    const r = await changeIp(
      {
        call: (body) =>
          ++n > 2 ? Promise.reject(new AmtAuthError("違います")) : c.call(body),
      },
      FIXED,
      undefined,
      fakeClock(),
    );
    expect(n).toBe(3);
    expect(r.done).toBe(false);
    expect(r.error?.message).toBe("違います");
  });
});
