// 試験の枠(testing.ts)そのものの試験。合わないときにちゃんと落ちること(枠が甘いと、ほかの試験が黙って通る)

import { describe, equals, expect, spyOn, test } from "./testing.ts";

const fails = (f: () => void) => expect(f).toThrow("expect(");

describe("expect", () => {
  test("合わなければ投げる", () => {
    fails(() => expect(1).toBe(2));
    fails(() => expect({ a: 1 }).toEqual({ a: 2 }));
    fails(() => expect([1, 2]).toEqual([1, 2, 3]));
    fails(() => expect(Uint8Array.of(1)).toEqual([1]));
    fails(() => expect("abc").toContain("x"));
    fails(() => expect(undefined).toBeDefined());
    fails(() => expect(null).toBeUndefined());
    fails(() => expect(1).toBeGreaterThan(1));
    fails(() => expect([]).toHaveLength(1));
    fails(() => expect(() => {}).toThrow());
    fails(() => expect(1).not.toBe(1));
    expect(() => {}).not.toThrow();
    fails(() => expect({ a: 1, b: 2 }).toMatchObject({ a: 2 }));
  });

  test("toEqual は undefined のプロパティを無いのと同じに見る", () => {
    expect(equals({ a: 1, b: undefined }, { a: 1 })).toBe(true);
    expect(equals(Uint8Array.of(1, 2), Uint8Array.of(1, 2))).toBe(true);
    expect(equals(Uint8Array.of(1, 2), Uint16Array.of(1, 2))).toBe(false);
    expect(equals(new Map([[1, { a: 1 }]]), new Map([[1, { a: 1 }]]))).toBe(
      true,
    );
    expect({ a: 1, b: "x" }).toEqual(expect.objectContaining({ b: "x" }));
  });

  test("toThrow は文字・正規表現・クラスで見る", () => {
    const boom = () => {
      throw new RangeError("足りない: 3");
    };
    expect(boom).toThrow("足りない");
    expect(boom).toThrow(/: \d$/);
    expect(boom).toThrow(RangeError);
    fails(() => expect(boom).toThrow(TypeError));
    fails(() => expect(boom).toThrow("あふれ"));
  });

  test("rejects は reject されないと落ちる", async () => {
    await expect(Promise.reject(new Error("x"))).rejects.toThrow("x");
    let failed = false;
    try {
      await expect(Promise.resolve(1)).rejects.toThrow();
    } catch {
      failed = true;
    }
    expect(failed).toBe(true);
  });
});

describe("spyOn", () => {
  test("差し替えて、元に戻す", () => {
    const o = { f: (x: number) => x + 1 };
    const spy = spyOn(o, "f").mockImplementation((x: number) => x * 10);
    expect(o.f(2)).toBe(20);
    expect(spy.mock.calls).toEqual([[2]]);
    spy.mockRestore();
    expect(o.f(2)).toBe(3);
  });
});
