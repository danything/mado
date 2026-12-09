// 暗号と NTLM の試験。値は RFC 1320 / 1321 / 2202 / 6229 と [MS-NLMP] 4.2 の試験値。
// 実行: tests/web(ブラウザで動かす)

import { describe, expect, test } from "../testing.ts";
import { fromHex, hex, Writer } from "./bytes.ts";
import { hmacMd5, md4, md5, Rc4 } from "./crypto.ts";
import { identity, Ntlm, ntowfv2, parseChallenge } from "./ntlm.ts";

const text = (s: string) => new TextEncoder().encode(s);

describe("crypto", () => {
  test("MD4 (RFC 1320)", () => {
    expect(hex(md4(text("")))).toBe("31d6cfe0d16ae931b73c59d7e0c089c0");
    expect(hex(md4(text("abc")))).toBe("a448017aaf21d8525fc10ae87aa6729d");
    expect(
      hex(
        md4(
          text(
            "12345678901234567890123456789012345678901234567890123456789012345678901234567890",
          ),
        ),
      ),
    ).toBe("e33b4ddc9c38f2199c3e7b164fcc0536");
  });

  test("MD5 (RFC 1321)", () => {
    expect(hex(md5(text("")))).toBe("d41d8cd98f00b204e9800998ecf8427e");
    expect(hex(md5(text("abc")))).toBe("900150983cd24fb0d6963f7d28e17f72");
    expect(
      hex(
        md5(
          text(
            "12345678901234567890123456789012345678901234567890123456789012345678901234567890",
          ),
        ),
      ),
    ).toBe("57edf4a22be3c955ac49da2e2107b67a");
  });

  test("HMAC-MD5 (RFC 2202)", () => {
    expect(hex(hmacMd5(new Uint8Array(16).fill(0x0b), text("Hi There")))).toBe(
      "9294727a3638bb1c13f48ef8158bfc9d",
    );
    expect(
      hex(hmacMd5(text("Jefe"), text("what do ya want for nothing?"))),
    ).toBe("750c783e6ab0b503eaa86e310a5db738");
    // 鍵が 64 バイトより長い
    expect(
      hex(
        hmacMd5(
          new Uint8Array(80).fill(0xaa),
          text("Test Using Larger Than Block-Size Key - Hash Key First"),
        ),
      ),
    ).toBe("6b1ab7fe4bd7bf8f0b62e6ce61b9d0cd");
  });

  test("RC4 (RFC 6229 風の定番値)", () => {
    expect(hex(new Rc4(text("Key")).apply(text("Plaintext")))).toBe(
      "bbf316e8d940af0ad3",
    );
    // 状態を持ち越す: 2 回に分けても 1 回と同じ
    const a = new Rc4(text("Secret"));
    const whole = new Rc4(text("Secret")).apply(text("Attack at dawn"));
    const parts = [...a.apply(text("Attack ")), ...a.apply(text("at dawn"))];
    expect(hex(Uint8Array.from(parts))).toBe(hex(whole));
  });

  test("別の実装と突き合わせる(長さを振る)", () => {
    // WebCrypto に MD5 は無いので、値は .NET の MD5.HashData と HMACMD5.HashData で出したもの。
    // data[i] = (i * 31 + n) & 255、key は長さ 1 + n % 100 で key[i] = (i * 17 + 3 * n + 1) & 255(64 バイトより長い鍵も通る)
    const want: [number, string, string][] = [
      [0, "d41d8cd98f00b204e9800998ecf8427e", "dfa55efbe6ed07fa2e056e57e949930a"],
      [7, "1cb06d547fb76566d01b16e7ac5aa8b4", "30257070bdd3edcff0e5e9e71cecc6db"],
      [14, "a18a232e8b13101ecc5ceb843195129c", "77a08a8c1fdfee337ff809d6d8f21ee2"],
      [21, "52015596d533e456859da3946f35e17f", "4800a7e483fa0b748c488ecbb4e77e26"],
      [28, "e682f53a2c6d0561bab0654b2fb5f85f", "5d54b379a6e439165e19135d16466c23"],
      [35, "15ab5398203fc32926884027524b9fbc", "34c7c6398a6c89a39461ae42b6551bec"],
      [42, "effb6ac63d6377b9346f2bafcc2f90e8", "4d3b68eacd6d692bd3912c9cc6a5d1d4"],
      [49, "6d6e4a4c60e1840e88bbd288a3b9d194", "d572be1cdbc6bde83cc6d2c33248c3b3"],
      [56, "4816b1cca34a57a3a6e751d958dd9e9b", "cec6e2bcc157d75e7fc6678952f42a91"],
      [63, "9fe8ad4ec318f2df2d53f22afb08bda7", "1a0dd73d7d4f7fd6edb089296b3dcf86"],
      [70, "ffb1297587785febecc866627d253b74", "d7de05440d02515ad82da760a9bb141e"],
      [77, "eb3f616a97604ab58f232bc9f82f53f9", "11ce2b10e4775d4a82269d99a6983ece"],
      [84, "dc993b413f2137016e3227edb66d46eb", "96e8f8e5bf9c41583d58d1f6948b8ad2"],
      [91, "9e8bcdb69f5902dfc3fa3b11bec65d3c", "7e676eae93e1e9de078cf9553c55fde4"],
      [98, "10bb9234980e9e68de3502671edf2ed0", "8dcdfb986e97a2b11817f11f84a40970"],
      [105, "5da90115f5c4f2080d1eb2b917a55dc7", "30051acd336f7c696a483732bffba5ec"],
      [112, "50deb25552c345e4b29ffc58789e3d6b", "0b33c971d2354c302300840b6c3f0bdd"],
      [119, "88093ab624b7b278c38b0c9dedbedfa8", "07a5e7d03b8c3d54f38867f7a45d18bc"],
      [126, "62cb94f82dda4bf80c50b15eabc74d93", "fb481a8fe7f355237b73778c52c7b634"],
      [133, "4f6c2999f0b864c90c48cec2ff86ee19", "5f015eb7471c82bf183b3b51411519bf"],
      [140, "1a05dd8678e859d02edadc61932a56a3", "9bcb713c22f7f2cdb743f41a1d9bfb37"],
      [147, "74a2acfbe56992afde56d119128c776c", "80f24bc96d17fb3266051cb09ff21345"],
      [154, "677cc2790624dbd1e0716a2cc428bdc2", "8656fb5d2a8ce501f390e44ef955b2e5"],
      [161, "adb705b391508a6e3e3beb7c5dfc822f", "0060105868d29612f385dbf30c114671"],
      [168, "41eba0f9b3b328a697cec2b5ef0209c3", "42cbcc58952f1ff56bcdb5a37e26148c"],
      [175, "ccb1efa96719b53c21e6ecb51596dc13", "fa31cd56eb0263697b884ee56644cb29"],
      [182, "bfb6d53325f8cda462f8ac58e0bc0ef3", "38cecd7b30a6e2a190ef12b67b9082f3"],
      [189, "24780ad654d9ff5c0a2b94abe3968be8", "8b13fb821a5a79247d3d28f7914ec802"],
      [196, "233f62d847466f12883c6e9028dd6b48", "44262e82f1bcfdde1b91d0be5d05079b"],
    ];
    for (const [n, md5Hex, hmacHex] of want) {
      const data = Uint8Array.from({ length: n }, (_, i) => (i * 31 + n) & 255);
      const key = Uint8Array.from(
        { length: 1 + (n % 100) },
        (_, i) => (i * 17 + 3 * n + 1) & 255,
      );
      expect(hex(md5(data))).toBe(md5Hex);
      expect(hex(hmacMd5(key, data))).toBe(hmacHex);
    }
  });
});

/** [MS-NLMP] 4.2.4 の CHALLENGE の代わり。TargetInfo は NbDomainName "Domain" と NbComputerName "Server" */
function spec424Challenge(): Uint8Array {
  const av = (id: number, s: string) => {
    const b = new Uint8Array(s.length * 2);
    for (let i = 0; i < s.length; i++) b[i * 2] = s.charCodeAt(i);
    return new Writer().u16(id).u16(b.length).bytes(b).done();
  };
  const info = new Writer()
    .bytes(av(2, "Domain"))
    .bytes(av(1, "Server"))
    .u16(0)
    .u16(0)
    .done();
  const flags = 0xe2898235 >>> 0; // 4.2.4.2.1 と同じ系(KEY_EXCH・128・56・拡張セッション セキュリティ)
  return new Writer()
    .bytes(text("NTLMSSP\0"))
    .u32(2)
    .zeros(8)
    .u32(flags)
    .bytes(fromHex("0123456789abcdef"))
    .zeros(8)
    .u16(info.length)
    .u16(info.length)
    .u32(56)
    .zeros(8)
    .bytes(info)
    .done();
}

describe("NTLMv2", () => {
  const id = identity("Domain\\User", "Password");

  test("identity", () => {
    expect(id).toEqual({
      domain: "Domain",
      user: "User",
      password: "Password",
    });
    expect(identity("a@b.c", "x")).toEqual({
      domain: "",
      user: "a@b.c",
      password: "x",
    });
  });

  test("NTOWFv2 ([MS-NLMP] 4.2.4.1.1)", () => {
    expect(hex(ntowfv2(id))).toBe("0c868a403bfd7a93a3001ef22ef02e3f");
  });

  test("CHALLENGE を読む", () => {
    const c = parseChallenge(spec424Challenge());
    expect(hex(c.serverChallenge)).toBe("0123456789abcdef");
    expect(c.targetInfo.length).toBe(36);
  });

  test("AUTHENTICATE の NTProofStr と暗号化したセッション鍵 ([MS-NLMP] 4.2.4.2)", () => {
    const ntlm = new Ntlm(id, {
      clientChallenge: new Uint8Array(8).fill(0xaa),
      sessionKey: new Uint8Array(16).fill(0x55),
      now: 0n,
    });
    const msg = ntlm.authenticate(spec424Challenge());
    const dv = new DataView(msg.buffer, msg.byteOffset, msg.byteLength);
    const field = (at: number) => {
      const len = dv.getUint16(at, true);
      const off = dv.getUint32(at + 4, true);
      return msg.subarray(off, off + len);
    };
    const nt = field(20);
    expect(hex(nt.subarray(0, 16))).toBe("68cd0ab851e51c96aabc927bebef6a1c");
    // KeyExchangeKey = SessionBaseKey(NTLMv2)。RC4(KXKEY, 55*16)
    expect(hex(field(52))).toBe("c5dad2544fc9799094ce1ce90bc9d03e");
  });

  test("seal は 16 バイトの署名を付け、続き番号が進む", () => {
    const a = new Ntlm(id, { sessionKey: new Uint8Array(16).fill(1), now: 0n });
    a.authenticate(spec424Challenge());
    const sealed = a.seal(text("hello"));
    expect(sealed.length).toBe(16 + 5);
    // 2 つ目は続き番号が進む
    expect(new DataView(a.seal(text("x")).buffer).getUint32(12, true)).toBe(1);
  });
});
