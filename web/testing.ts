// 試験の小さな枠。bun:test と同じ形(describe・test・expect・beforeAll など)の、ここの試験が使う分だけ。
// tests/web(MSTest と Playwright)が書き出した試験をブラウザで開き、collect() で試験の名前を、run() で結果を取る。
// 1 つのファイルの試験は、登録した順に 1 つずつ動かす(ファイルの中の状態を持ち越す試験があるので)。
// exe には入らない(web/tsconfig.build.json は app.ts と rfx.worker.ts からたどれるものだけ)。

type Fn = () => unknown;
type Suite = {
  name: string;
  beforeAll: Fn[];
  afterAll: Fn[];
  beforeEach: Fn[];
  afterEach: Fn[];
  children: (Suite | Case)[];
};
type Case = { name: string; fn: Fn; timeout: number };

/** 試験 1 つの結果。error が無ければ通った */
export type Result = { name: string; error?: string; ms: number };

const DEFAULT_TIMEOUT = 5000;

const newSuite = (name: string): Suite => ({
  name,
  beforeAll: [],
  afterAll: [],
  beforeEach: [],
  afterEach: [],
  children: [],
});
const root = newSuite("");
let current = root;

export function describe(name: string, fn: () => void): void {
  const suite = newSuite(name);
  current.children.push(suite);
  const parent = current;
  current = suite;
  try {
    fn();
  } finally {
    current = parent;
  }
}

export function test(
  name: string,
  fn: Fn,
  timeout: number = DEFAULT_TIMEOUT,
): void {
  current.children.push({ name, fn, timeout });
}
export const it = test;

export const beforeAll = (fn: Fn) => void current.beforeAll.push(fn);
export const afterAll = (fn: Fn) => void current.afterAll.push(fn);
export const beforeEach = (fn: Fn) => void current.beforeEach.push(fn);
export const afterEach = (fn: Fn) => void current.afterEach.push(fn);

const isSuite = (c: Suite | Case): c is Suite => "children" in c;

/** 登録した試験の名前(describe の名前を > でつなぐ)。run() の結果と同じ順 */
export function collect(): string[] {
  const names: string[] = [];
  const walk = (s: Suite, path: string[]) => {
    for (const c of s.children)
      if (isSuite(c)) walk(c, [...path, c.name]);
      else names.push([...path, c.name].join(" > "));
  };
  walk(root, []);
  return names;
}

// 試験の間に誰も受けなかったエラー(Promise の reject など)。その試験の失敗にする
const stray: string[] = [];
addEventListener("error", (e) =>
  stray.push(describeError(e.error ?? e.message)),
);
addEventListener("unhandledrejection", (e) =>
  stray.push(describeError(e.reason)),
);

/** 全部の試験を動かす。beforeAll か afterAll が落ちたら、その組の試験は全部失敗にする */
export async function run(): Promise<Result[]> {
  const results: Result[] = [];
  const walk = async (s: Suite, path: string[], each: Suite[]) => {
    const chain = [...each, s];
    const cases: [Case, string][] = [];
    const gather = (x: Suite, p: string[]) => {
      for (const c of x.children)
        if (isSuite(c)) gather(c, [...p, c.name]);
        else cases.push([c, [...p, c.name].join(" > ")]);
    };
    let setup: string | undefined;
    try {
      for (const f of s.beforeAll) await f();
    } catch (e) {
      setup = `beforeAll: ${describeError(e)}`;
    }
    if (setup) {
      gather(s, path);
      for (const [, name] of cases) results.push({ name, error: setup, ms: 0 });
    } else {
      for (const c of s.children) {
        if (isSuite(c)) await walk(c, [...path, c.name], chain);
        else
          results.push(await runCase(c, [...path, c.name].join(" > "), chain));
      }
    }
    try {
      for (const f of s.afterAll) await f();
    } catch (e) {
      const error = `afterAll: ${describeError(e)}`;
      if (cases.length === 0) gather(s, path);
      const names = new Set(cases.map(([, n]) => n));
      for (const r of results)
        if (names.has(r.name))
          r.error = r.error ? `${r.error}\n${error}` : error;
    }
  };
  await walk(root, [], []);
  return results;
}

async function runCase(c: Case, name: string, chain: Suite[]): Promise<Result> {
  const start = performance.now();
  const errors: string[] = [];
  stray.length = 0;
  try {
    for (const s of chain) for (const f of s.beforeEach) await f();
    await withTimeout(Promise.resolve().then(c.fn), c.timeout);
  } catch (e) {
    errors.push(describeError(e));
  }
  for (const s of [...chain].reverse())
    for (const f of s.afterEach) {
      try {
        await f();
      } catch (e) {
        errors.push(`afterEach: ${describeError(e)}`);
      }
    }
  // 試験が置いていった reject が届くまで 1 回待つ
  await new Promise((r) => setTimeout(r, 0));
  errors.push(...stray.splice(0).map((e) => `受けられなかったエラー: ${e}`));
  const ms = performance.now() - start;
  return errors.length ? { name, error: errors.join("\n"), ms } : { name, ms };
}

function withTimeout(p: Promise<unknown>, ms: number): Promise<unknown> {
  let timer: ReturnType<typeof setTimeout> | undefined;
  return Promise.race([
    p,
    new Promise((_, reject) => {
      timer = setTimeout(
        () => reject(new Error(`${ms} ms で終わらなかった`)),
        ms,
      );
    }),
  ]).finally(() => clearTimeout(timer));
}

function describeError(e: unknown): string {
  if (e instanceof AssertionError) return e.message;
  if (e instanceof Error)
    return e.stack?.includes(e.message)
      ? e.stack
      : `${e.name}: ${e.message}\n${e.stack ?? ""}`;
  return String(e);
}

class AssertionError extends Error {}

// --- expect -------------------------------------------------------------------------------

/** expect.objectContaining のような、値の一部だけを見るもの */
abstract class Asymmetric {
  abstract asymmetricMatch(actual: unknown): boolean;
  abstract toString(): string;
}

class ObjectContaining extends Asymmetric {
  constructor(private readonly expected: Record<string, unknown>) {
    super();
  }
  asymmetricMatch(actual: unknown): boolean {
    if (typeof actual !== "object" || actual === null) return false;
    const a = actual as Record<string, unknown>;
    return Object.keys(this.expected).every(
      (k) => k in a && equals(a[k], this.expected[k]),
    );
  }
  toString(): string {
    return `ObjectContaining ${format(this.expected)}`;
  }
}

const tag = (v: unknown) => Object.prototype.toString.call(v);

/** bun と jest の toEqual と同じ考え: 値が undefined のプロパティは無いのと同じ。クラスは比べない(型付き配列などの種類は比べる) */
export function equals(a: unknown, b: unknown): boolean {
  if (b instanceof Asymmetric) return b.asymmetricMatch(a);
  if (a instanceof Asymmetric) return a.asymmetricMatch(b);
  if (Object.is(a, b)) return true;
  if (
    typeof a !== "object" ||
    typeof b !== "object" ||
    a === null ||
    b === null
  )
    return false;
  if (tag(a) !== tag(b)) return false;
  if (a instanceof Error && b instanceof Error) return a.message === b.message;
  if (a instanceof Date && b instanceof Date)
    return Object.is(a.getTime(), b.getTime());
  if (a instanceof RegExp && b instanceof RegExp)
    return String(a) === String(b);
  if (a instanceof ArrayBuffer && b instanceof ArrayBuffer)
    return equals(new Uint8Array(a), new Uint8Array(b));
  if (a instanceof DataView && b instanceof DataView)
    return equals(
      new Uint8Array(a.buffer, a.byteOffset, a.byteLength),
      new Uint8Array(b.buffer, b.byteOffset, b.byteLength),
    );
  if (ArrayBuffer.isView(a) && ArrayBuffer.isView(b)) {
    const x = a as unknown as ArrayLike<unknown>;
    const y = b as unknown as ArrayLike<unknown>;
    if (x.length !== y.length) return false;
    for (let i = 0; i < x.length; i++) if (!Object.is(x[i], y[i])) return false;
    return true;
  }
  if (Array.isArray(a) && Array.isArray(b)) {
    if (a.length !== b.length) return false;
    for (let i = 0; i < a.length; i++) if (!equals(a[i], b[i])) return false;
    return true;
  }
  if (a instanceof Map && b instanceof Map) {
    if (a.size !== b.size) return false;
    for (const [k, v] of a) if (!b.has(k) || !equals(v, b.get(k))) return false;
    return true;
  }
  if (a instanceof Set && b instanceof Set) {
    if (a.size !== b.size) return false;
    for (const v of a) if (![...b].some((w) => equals(v, w))) return false;
    return true;
  }
  const x = a as Record<string, unknown>;
  const y = b as Record<string, unknown>;
  const keys = (o: Record<string, unknown>) =>
    Object.keys(o).filter((k) => o[k] !== undefined);
  const kx = keys(x);
  const ky = keys(y);
  if (kx.length !== ky.length) return false;
  return kx.every((k) => Object.hasOwn(y, k) && equals(x[k], y[k]));
}

/** toMatchObject: expected にあるものだけを比べる。配列は長さも比べる */
function matchesObject(actual: unknown, expected: unknown): boolean {
  if (expected instanceof Asymmetric) return expected.asymmetricMatch(actual);
  if (
    typeof expected !== "object" ||
    expected === null ||
    ArrayBuffer.isView(expected)
  )
    return equals(actual, expected);
  if (Array.isArray(expected))
    return (
      Array.isArray(actual) &&
      actual.length === expected.length &&
      expected.every((e, i) => matchesObject(actual[i], e))
    );
  if (typeof actual !== "object" || actual === null) return false;
  const a = actual as Record<string, unknown>;
  return Object.entries(expected).every(
    ([k, v]) => k in a && matchesObject(a[k], v),
  );
}

/** 失敗の文に入れる形。長いものは切る */
export function format(v: unknown): string {
  const seen = new WeakSet<object>();
  const walk = (x: unknown): unknown => {
    if (typeof x === "bigint") return `${x}n`;
    if (x === undefined) return "undefined";
    if (typeof x === "number" && !Number.isFinite(x)) return String(x);
    if (typeof x === "function") return `[Function ${x.name}]`;
    if (x instanceof Asymmetric) return x.toString();
    if (typeof x !== "object" || x === null) return x;
    if (seen.has(x)) return "[Circular]";
    seen.add(x);
    if (x instanceof Error) return `${x.name}: ${x.message}`;
    if (ArrayBuffer.isView(x) && !(x instanceof DataView))
      return `${x.constructor.name}(${(x as unknown as ArrayLike<unknown>).length}) [${Array.from(x as unknown as ArrayLike<unknown>).join(", ")}]`;
    if (x instanceof Map)
      return { Map: [...x].map(([k, w]) => [walk(k), walk(w)]) };
    if (x instanceof Set) return { Set: [...x].map(walk) };
    if (Array.isArray(x)) return x.map(walk);
    return Object.fromEntries(Object.entries(x).map(([k, w]) => [k, walk(w)]));
  };
  const s =
    typeof v === "string"
      ? JSON.stringify(v)
      : (JSON.stringify(walk(v)) ?? String(v));
  return s.length > 1000 ? `${s.slice(0, 1000)}…` : s;
}

type Check = { pass: boolean; message: () => string };

/** 投げられたものが expected に合うか(toThrow)。文字は message に含まれる、正規表現は message に合う、クラスはその instance */
function thrownMatches(thrown: unknown, expected: unknown): Check {
  const message = thrown instanceof Error ? thrown.message : String(thrown);
  if (expected === undefined)
    return {
      pass: true,
      message: () => `投げないはずが ${format(thrown)} を投げた`,
    };
  if (typeof expected === "string")
    return {
      pass: message.includes(expected),
      message: () =>
        `投げたものの message ${format(message)} に ${format(expected)} が${message.includes(expected) ? "ある" : "無い"}`,
    };
  if (expected instanceof RegExp)
    return {
      pass: expected.test(message),
      message: () =>
        `投げたものの message ${format(message)} が ${expected} に${expected.test(message) ? "合う" : "合わない"}`,
    };
  if (typeof expected === "function")
    return {
      pass: thrown instanceof expected,
      message: () =>
        `投げたもの ${format(thrown)} は ${expected.name} で${thrown instanceof expected ? "ある" : "ない"}`,
    };
  if (expected instanceof Error)
    return {
      pass: message === expected.message,
      message: () =>
        `投げたものの message ${format(message)} と ${format(expected.message)}`,
    };
  throw new Error(`toThrow に渡せないもの: ${format(expected)}`);
}

function matchers(actual: unknown) {
  const num =
    (what: string, ok: (a: number | bigint, e: number | bigint) => boolean) =>
    (expected: number | bigint): Check => ({
      pass: ok(actual as number, expected),
      message: () => `${format(actual)} ${what} ${format(expected)}`,
    });
  return {
    toBe: (expected: unknown): Check => ({
      pass: Object.is(actual, expected),
      message: () =>
        `受けた値: ${format(actual)}\n期待した値: ${format(expected)}`,
    }),
    toEqual: (expected: unknown): Check => ({
      pass: equals(actual, expected),
      message: () =>
        `受けた値: ${format(actual)}\n期待した値: ${format(expected)}`,
    }),
    toMatchObject: (expected: object): Check => ({
      pass: matchesObject(actual, expected),
      message: () =>
        `受けた値: ${format(actual)}\n含むはずのもの: ${format(expected)}`,
    }),
    toContain: (expected: unknown): Check => {
      const pass =
        typeof actual === "string"
          ? actual.includes(expected as string)
          : Array.from(actual as Iterable<unknown>).some((v) => v === expected);
      return {
        pass,
        message: () => `${format(actual)} に ${format(expected)} が含まれる`,
      };
    },
    toContainEqual: (expected: unknown): Check => ({
      pass: Array.from(actual as Iterable<unknown>).some((v) =>
        equals(v, expected),
      ),
      message: () =>
        `${format(actual)} に ${format(expected)} と同じものが含まれる`,
    }),
    toHaveLength: (expected: number): Check => ({
      pass: (actual as { length?: unknown })?.length === expected,
      message: () =>
        `${format(actual)} の長さ ${format((actual as { length?: unknown })?.length)} が ${expected}`,
    }),
    toBeDefined: (): Check => ({
      pass: actual !== undefined,
      message: () => `${format(actual)} が undefined でない`,
    }),
    toBeUndefined: (): Check => ({
      pass: actual === undefined,
      message: () => `${format(actual)} が undefined`,
    }),
    toBeNull: (): Check => ({
      pass: actual === null,
      message: () => `${format(actual)} が null`,
    }),
    toBeString: (): Check => ({
      pass: typeof actual === "string",
      message: () => `${format(actual)} が文字`,
    }),
    // コンストラクタが private のクラスも渡せるように、prototype のあるものなら受ける
    toBeInstanceOf: (expected: {
      prototype: unknown;
      name: string;
    }): Check => ({
      pass: actual instanceof (expected as unknown as typeof Object),
      message: () => `${format(actual)} が ${expected.name}`,
    }),
    toBeGreaterThan: num(">", (a, e) => a > e),
    toBeGreaterThanOrEqual: num(">=", (a, e) => a >= e),
    toBeLessThan: num("<", (a, e) => a < e),
    toBeLessThanOrEqual: num("<=", (a, e) => a <= e),
    toThrow: (expected?: unknown): Check => {
      if (typeof actual !== "function")
        throw new Error(`toThrow には関数を渡す: ${format(actual)}`);
      try {
        actual();
      } catch (e) {
        return thrownMatches(e, expected);
      }
      return { pass: false, message: () => "投げなかった" };
    },
  };
}

type Matchers = ReturnType<typeof matchers>;
type Sync = {
  [K in keyof Matchers]: (...args: Parameters<Matchers[K]>) => void;
};
type Async = {
  [K in keyof Matchers]: (...args: Parameters<Matchers[K]>) => Promise<void>;
};

function assert(check: Check, not: boolean, name: string): void {
  if (check.pass === not)
    throw new AssertionError(
      `expect(…)${not ? ".not" : ""}.${name}\n${check.message()}`,
    );
}

function bind(actual: unknown, not: boolean): Sync {
  const m = matchers(actual);
  return Object.fromEntries(
    Object.entries(m).map(([name, f]) => [
      name,
      (...args: unknown[]) =>
        assert((f as (...a: unknown[]) => Check)(...args), not, name),
    ]),
  ) as Sync;
}

/** .rejects: reject されるのを待ち、理由に matcher を当てる。toThrow は理由そのものを投げられたものとして見る */
function rejects(promise: unknown): Async {
  const reason = async (): Promise<unknown> => {
    try {
      await (typeof promise === "function" ? promise() : promise);
    } catch (e) {
      return e;
    }
    throw new AssertionError("expect(…).rejects: reject されずに終わった");
  };
  const m = matchers(undefined);
  return Object.fromEntries(
    Object.keys(m).map((name) => [
      name,
      async (...args: unknown[]) => {
        const e = await reason();
        const check =
          name === "toThrow"
            ? thrownMatches(e, args[0])
            : (
                matchers(e)[name as keyof Matchers] as (
                  ...a: unknown[]
                ) => Check
              )(...args);
        assert(check, false, `rejects.${name}`);
      },
    ]),
  ) as Async;
}

export function expect(actual: unknown): Sync & { not: Sync; rejects: Async } {
  return Object.assign(bind(actual, false), {
    not: bind(actual, true),
    get rejects() {
      return rejects(actual);
    },
  });
}
expect.objectContaining = (o: Record<string, unknown>): never =>
  new ObjectContaining(o) as never;

// --- spyOn --------------------------------------------------------------------------------

/** obj[key] を呼ばれたことを覚える関数に差し替える。mockImplementation で中身を変え、mockRestore で元に戻す */
export function spyOn<T extends object, K extends keyof T>(obj: T, key: K) {
  const own = Object.getOwnPropertyDescriptor(obj, key);
  const original = obj[key] as (...args: unknown[]) => unknown;
  let impl = original;
  const calls: unknown[][] = [];
  const spy = function (this: unknown, ...args: unknown[]) {
    calls.push(args);
    return impl.apply(this, args);
  };
  Object.defineProperty(obj, key, {
    value: spy,
    configurable: true,
    writable: true,
  });
  const api = {
    mock: { calls },
    mockImplementation(f: (...args: never[]) => unknown) {
      impl = f as (...args: unknown[]) => unknown;
      return api;
    },
    mockRestore() {
      if (own) Object.defineProperty(obj, key, own);
      else delete obj[key];
    },
  };
  return api;
}
