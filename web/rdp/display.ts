// ブラウザの画面。canvas に描き、ポインタは CSS の cursor で出す。キーとマウスは RDP の入力にする。
// 指の操作は、相手がタッチの入力(rdpei.ts)を受けるならタッチとして送り、受けないなら touch.ts でマウスとホイールにする。

import type { RdpClient, Screen } from "./client.ts";
import * as input from "./input.ts";
import type { Cursor } from "./pointer.ts";
import type { TouchInput } from "./rdpei.ts";
import { type TouchAction, TouchGestures } from "./touch.ts";

/** canvas の矩形の左上からの距離を、RDP の座標にする。矩形は fit で拡縮したあとの表示の大きさ */
export function toRdpPoint(
  clientX: number,
  clientY: number,
  rect: { left: number; top: number; width: number; height: number },
  width: number,
  height: number,
): { x: number; y: number } {
  if (rect.width <= 0 || rect.height <= 0) return { x: 0, y: 0 };
  const x = ((clientX - rect.left) * width) / rect.width;
  const y = ((clientY - rect.top) * height) / rect.height;
  return {
    x: Math.max(0, Math.min(width - 1, Math.floor(x))),
    y: Math.max(0, Math.min(height - 1, Math.floor(y))),
  };
}

/** 縦横比を保ったまま、親の大きさに収まる最大の表示の大きさ */
export function fitSize(
  width: number,
  height: number,
  boxW: number,
  boxH: number,
): { width: number; height: number } {
  if (width <= 0 || height <= 0 || boxW <= 0 || boxH <= 0)
    return { width: 0, height: 0 };
  const k = Math.min(boxW / width, boxH / height);
  return { width: Math.floor(width * k), height: Math.floor(height * k) };
}

/**
 * canvas を desynchronized(低遅延)にしてよいか。Android と ChromeOS の Chromium は、低遅延の canvas を
 * 画面に直に出す板(front buffer)に描くので、描いている途中の絵がそのまま見える。指でスクロールすると
 * 変わるところが続けて描き直され、画面がちらつく。ほかの OS では合成を 1 フレーム待たないだけなので使う
 */
export function lowLatencyCanvas(userAgent: string): boolean {
  return !/\bAndroid\b|\bCrOS\b/.test(userAgent);
}

/**
 * src の一部で、ctx の矩形を置き換える(下と混ぜない)。消してから描くと、消した黒が一瞬見えることがあるので、
 * 矩形で切って copy で 1 回で描く。copy は描いた外まで消すので、先に切る
 */
export function blitReplace(
  ctx: Pick<
    CanvasRenderingContext2D,
    | "save"
    | "restore"
    | "beginPath"
    | "rect"
    | "clip"
    | "drawImage"
    | "globalCompositeOperation"
  >,
  src: CanvasImageSource,
  sx: number,
  sy: number,
  w: number,
  h: number,
  dx: number,
  dy: number,
): void {
  ctx.save();
  ctx.beginPath();
  ctx.rect(dx, dy, w, h);
  ctx.clip();
  ctx.globalCompositeOperation = "copy";
  ctx.drawImage(src, sx, sy, w, h, dx, dy, w, h);
  ctx.restore();
}

export class Display implements Screen {
  readonly canvas: HTMLCanvasElement;
  private ctx: CanvasRenderingContext2D;
  private cursors = new Map<Cursor, string>();
  private observer: ResizeObserver;
  /** desynchronized で作ったか(診断用) */
  readonly lowLatency: boolean;
  /** canvas の画素数を変えた回数(診断用)。変えると画面は一度消える */
  resizes = 0;

  constructor(private parent: HTMLElement) {
    this.canvas = document.createElement("canvas");
    this.canvas.tabIndex = 0;
    this.canvas.style.outline = "none";
    this.canvas.style.display = "block";
    this.canvas.style.margin = "auto";
    // 指で触れてもブラウザにスクロールや拡大をさせず、ポインタイベントをすべて受ける
    this.canvas.style.touchAction = "none";
    // desynchronized にすると、描いた絵をブラウザの合成を待たずに出せる。Chromium では 1 フレームほど早く見える。
    // Android と ChromeOS では描きかけが見えてちらつくので使わない(lowLatencyCanvas)。
    // 画面は不透明なので alpha: false にして、下と混ぜる処理を省く
    this.lowLatency = lowLatencyCanvas(navigator.userAgent);
    const ctx = this.canvas.getContext("2d", {
      desynchronized: this.lowLatency,
      alpha: false,
    });
    if (!ctx) throw new Error("canvas が使えない");
    this.ctx = ctx;
    parent.append(this.canvas);
    this.observer = new ResizeObserver(() => this.fit());
    this.observer.observe(parent);
  }

  get width(): number {
    return this.canvas.width;
  }
  get height(): number {
    return this.canvas.height;
  }

  resize(width: number, height: number): void {
    // 大きさを入れ直すと canvas は消える。Deactivate-Reactivate のあと GFX は描き直しを送ってこないので、同じ大きさなら何もしない
    if (this.canvas.width === width && this.canvas.height === height) return;
    this.canvas.width = width;
    this.canvas.height = height;
    this.resizes++;
    this.fit();
  }

  /** 切れたあとの片付け。画面を消して、ポインタを既定に戻す */
  clear(): void {
    this.ctx.clearRect(0, 0, this.canvas.width, this.canvas.height);
    this.canvas.style.cursor = "default";
  }

  draw(
    x: number,
    y: number,
    w: number,
    h: number,
    rgba: Uint8ClampedArray,
  ): void {
    // タイルごとに複製しないよう、写さずにそのまま渡す。rgba は ArrayBuffer の上にある
    this.ctx.putImageData(
      new ImageData(rgba as Uint8ClampedArray<ArrayBuffer>, w, h),
      x,
      y,
    );
  }

  /** GFX の面の canvas の一部を画面へ写す */
  blit(
    src: CanvasImageSource,
    sx: number,
    sy: number,
    w: number,
    h: number,
    dx: number,
    dy: number,
  ): void {
    blitReplace(this.ctx, src, sx, sy, w, h, dx, dy);
  }

  /** blit と同じだが、下を消さずに重ねる。GFX で面が重なるとき、上の面を描くのに使う */
  blitOver(
    src: CanvasImageSource,
    sx: number,
    sy: number,
    w: number,
    h: number,
    dx: number,
    dy: number,
  ): void {
    this.ctx.drawImage(src, sx, sy, w, h, dx, dy, w, h);
  }

  setCursor(cursor: Cursor | "default" | null): void {
    if (cursor === null) this.canvas.style.cursor = "none";
    else if (cursor === "default") this.canvas.style.cursor = "default";
    else this.canvas.style.cursor = this.cursorCss(cursor);
  }

  /** 画面の大きさを CSS で親に合わせる。canvas の画素数は RDP の大きさのまま */
  private fit(): void {
    const s = fitSize(
      this.canvas.width,
      this.canvas.height,
      this.parent.clientWidth,
      this.parent.clientHeight,
    );
    this.canvas.style.width = `${s.width}px`;
    this.canvas.style.height = `${s.height}px`;
  }

  private cursorCss(c: Cursor): string {
    const hit = this.cursors.get(c);
    if (hit) return hit;
    const cv = document.createElement("canvas");
    cv.width = c.width;
    cv.height = c.height;
    cv.getContext("2d")?.putImageData(
      new ImageData(new Uint8ClampedArray(c.rgba), c.width, c.height),
      0,
      0,
    );
    const css = `url(${cv.toDataURL()}) ${c.hotX} ${c.hotY}, auto`;
    this.cursors.set(c, css);
    return css;
  }

  dispose(): void {
    this.observer.disconnect();
    this.canvas.remove();
  }
}

/** 修飾キーの種類と、そのキーのコード */
const MODIFIERS: {
  flag: "shiftKey" | "ctrlKey" | "altKey";
  codes: string[];
}[] = [
  { flag: "shiftKey", codes: ["ShiftLeft", "ShiftRight"] },
  { flag: "ctrlKey", codes: ["ControlLeft", "ControlRight"] },
  { flag: "altKey", codes: ["AltLeft", "AltRight"] },
];

/**
 * キーイベントの e.shiftKey などと、覚えている押下 down が食い違うときに送る入力を返す。down も合わせて書き換える。
 * ブラウザの自動操作や、窓の外で修飾キーを離したときには、修飾キーの keydown / keyup が来ないことがある。
 * そのキー自身が修飾キーなら、その種類は合わせない。自身の keydown / keyup で足りる
 */
export function syncModifiers(
  e: Pick<KeyboardEvent, "code" | "shiftKey" | "ctrlKey" | "altKey">,
  down: Set<string>,
): { code: string; down: boolean }[] {
  const out: { code: string; down: boolean }[] = [];
  for (const m of MODIFIERS) {
    if (m.codes.includes(e.code)) continue;
    const held = m.codes.filter((c) => down.has(c));
    if (e[m.flag] && held.length === 0) {
      const code = m.codes[0] as string;
      down.add(code);
      out.push({ code, down: true });
    } else if (!e[m.flag]) {
      for (const code of held) {
        down.delete(code);
        out.push({ code, down: false });
      }
    }
  }
  return out;
}

/** 指を離したあと、ブラウザがまねて出すマウスのイベントを捨てる時間(ms) */
const MOUSE_AFTER_TOUCH_MS = 800;

/** canvas のキー、マウス、指を RDP の入力にする。touch は相手がタッチの入力のチャネルを開いたときに使う。戻り値を呼ぶと解除する */
export function bindInput(
  canvas: HTMLCanvasElement,
  client: RdpClient,
  display: Display,
  touch?: TouchInput,
): () => void {
  const down = new Set<string>();
  /** 最後に送った位置。同じ位置へは送らない */
  let last = { x: -1, y: -1 };

  const point = (e: MouseEvent) =>
    toRdpPoint(
      e.clientX,
      e.clientY,
      canvas.getBoundingClientRect(),
      display.width,
      display.height,
    );

  const key = (e: KeyboardEvent, isDown: boolean) => {
    // 修飾キーの状態が、覚えている押下と食い違っていれば先に合わせる
    const events: Uint8Array[] = [];
    for (const m of syncModifiers(e, down)) {
      const ev = input.keyEvent(m.code, m.down);
      if (ev) events.push(ev);
    }
    const ev = input.keyEvent(e.code, isDown);
    if (ev) {
      if (isDown) down.add(e.code);
      else down.delete(e.code);
      client.sendInput([...events, ev]);
    } else if (e.key.length === 1) {
      client.sendInput([
        ...events,
        input.unicodeEvent(e.key.charCodeAt(0), isDown),
      ]);
    } else {
      if (events.length) client.sendInput(events);
      return;
    }
    e.preventDefault();
  };
  const onKeyDown = (e: KeyboardEvent) => key(e, true);
  const onKeyUp = (e: KeyboardEvent) => key(e, false);
  /** 置いている指のポインタの ID */
  const fingers = new Set<number>();
  /** 最後に指を離した時刻 */
  let lastTouch = -Infinity;
  /**
   * 指の操作から来たマウスのイベントか。pointerdown で preventDefault しているので、ふつうブラウザはマウスのイベントを出さない。
   * 出すブラウザがあっても、二重に押さないよう捨てる。Chromium は sourceCapabilities で分かるので、本物のマウスはすぐ通す。
   * 分からないブラウザでは、指を置いている間と離して MOUSE_AFTER_TOUCH_MS の間のマウスを捨てる
   */
  const fromTouch = (e: MouseEvent) => {
    const caps = (
      e as MouseEvent & {
        sourceCapabilities?: { firesTouchEvents: boolean } | null;
      }
    ).sourceCapabilities;
    if (caps) return caps.firesTouchEvents;
    return (
      fingers.size > 0 || performance.now() - lastTouch < MOUSE_AFTER_TOUCH_MS
    );
  };
  // 移動は描画の周期を待たずにすぐ送る。ブラウザが mousemove をまとめる頻度で足りる
  const onMove = (e: MouseEvent) => {
    if (fromTouch(e)) return;
    const p = point(e);
    if (p.x === last.x && p.y === last.y) return;
    last = p;
    client.sendInput([input.mouseMove(p.x, p.y)]);
  };
  const button = (e: MouseEvent, isDown: boolean) => {
    if (isDown) canvas.focus();
    const p = point(e);
    const ev = input.mouseButton(e.button, isDown, p.x, p.y);
    if (!ev) return;
    last = p;
    client.sendInput([ev]);
    e.preventDefault();
  };
  // 押したまま canvas の外で離すと、ボタンが押しっぱなしになる。押している間は window で離すのを待つ
  const held = new Set<number>();
  const onUp = (e: MouseEvent) => {
    if (!held.delete(e.button)) return;
    if (held.size === 0) window.removeEventListener("mouseup", onUp);
    button(e, false);
  };
  const onDown = (e: MouseEvent) => {
    if (fromTouch(e)) return;
    if (held.size === 0) window.addEventListener("mouseup", onUp);
    held.add(e.button);
    button(e, true);
  };
  // タッチパッドや滑らかなスクロールは小さい量を何度も送ってくるので、ためて 1 ノッチ分になったら送る
  const wheel = { x: 0, y: 0 };
  const take = (axis: "x" | "y", delta: number): number => {
    // 向きが変わったら、たまった分は捨てる
    if (Math.sign(delta) !== Math.sign(wheel[axis])) wheel[axis] = 0;
    wheel[axis] += delta;
    const notches = Math.trunc(wheel[axis] / input.WHEEL_NOTCH_PX);
    wheel[axis] -= notches * input.WHEEL_NOTCH_PX;
    return notches;
  };
  const onWheel = (e: WheelEvent) => {
    e.preventDefault();
    // deltaMode 1 は行単位で 1 行を 40px、2 はページ単位で 1 ページを 1 ノッチとみなす
    const k =
      e.deltaMode === 1 ? 40 : e.deltaMode === 2 ? input.WHEEL_NOTCH_PX : 1;
    const events = [
      ...input.mouseWheel(take("y", e.deltaY * k)),
      ...input.mouseWheel(take("x", e.deltaX * k), true),
    ];
    if (events.length) client.sendInput(events);
  };
  // ---- 指 ----
  const gestures = new TouchGestures();
  /** 今の指の操作をタッチで送るか、マウスにするか。最初の指を置いたときに決め、全部離すまで変えない */
  let touchMode: "touch" | "mouse" | undefined;
  /** touch.ts の動きを、マウスとホイールの入力にして送る。位置は CSS px なので RDP の座標に戻す */
  const sendGesture = (actions: TouchAction[]) => {
    if (actions.length === 0) return;
    const rect = canvas.getBoundingClientRect();
    const events: Uint8Array[] = [];
    for (const a of actions) {
      if (a.kind === "wheel") {
        events.push(
          ...input.mouseWheel(take("y", a.dy)),
          ...input.mouseWheel(take("x", a.dx), true),
        );
        continue;
      }
      const p = toRdpPoint(a.x, a.y, rect, display.width, display.height);
      if (a.kind === "move") {
        if (p.x === last.x && p.y === last.y) continue;
        events.push(input.mouseMove(p.x, p.y));
      } else {
        const ev = input.mouseButton(0, a.kind === "down", p.x, p.y);
        if (ev) events.push(ev);
      }
      last = p;
    }
    if (events.length) client.sendInput(events);
  };
  const onPointerDown = (e: PointerEvent) => {
    if (e.pointerType !== "touch") return;
    // ブラウザがまねて出すマウスのイベントを止める
    e.preventDefault();
    canvas.focus();
    try {
      canvas.setPointerCapture(e.pointerId);
    } catch {
      // 取れなくても、指のポインタはブラウザが暗黙に捕まえている
    }
    if (fingers.size === 0) touchMode = touch?.available ? "touch" : "mouse";
    fingers.add(e.pointerId);
    if (touchMode === "touch") {
      const p = point(e);
      touch?.down(e.pointerId, p.x, p.y);
    } else
      sendGesture(gestures.down(e.pointerId, { x: e.clientX, y: e.clientY }));
  };
  const onPointerMove = (e: PointerEvent) => {
    if (e.pointerType !== "touch" || !fingers.has(e.pointerId)) return;
    e.preventDefault();
    if (touchMode === "touch") {
      const p = point(e);
      touch?.move(e.pointerId, p.x, p.y);
    } else
      sendGesture(gestures.move(e.pointerId, { x: e.clientX, y: e.clientY }));
  };
  const endFinger = (e: PointerEvent, canceled: boolean) => {
    if (e.pointerType !== "touch" || !fingers.delete(e.pointerId)) return;
    e.preventDefault();
    lastTouch = performance.now();
    if (touchMode === "touch") {
      const p = point(e);
      if (canceled) touch?.cancel(e.pointerId);
      else touch?.up(e.pointerId, p.x, p.y);
    } else if (canceled) sendGesture(gestures.cancel(e.pointerId));
    else sendGesture(gestures.up(e.pointerId, { x: e.clientX, y: e.clientY }));
    if (fingers.size === 0) touchMode = undefined;
  };
  const onPointerUp = (e: PointerEvent) => endFinger(e, false);
  const onPointerCancel = (e: PointerEvent) => endFinger(e, true);
  const onMenu = (e: Event) => e.preventDefault();
  const onBlur = () => {
    const ups: Uint8Array[] = [];
    for (const b of held) {
      const ev = input.mouseButton(b, false, 0, 0);
      if (ev) ups.push(ev);
    }
    held.clear();
    window.removeEventListener("mouseup", onUp);
    for (const code of down) {
      const ev = input.keyEvent(code, false);
      if (ev) ups.push(ev);
    }
    down.clear();
    // 指を置いたまま焦点が外れたら、その指は取り消されたものとして扱う
    for (const id of fingers) {
      if (touchMode === "touch") touch?.cancel(id);
      else
        for (const a of gestures.cancel(id))
          if (a.kind === "up") {
            const ev = input.mouseButton(0, false, last.x, last.y);
            if (ev) ups.push(ev);
          }
    }
    if (fingers.size > 0) lastTouch = performance.now();
    fingers.clear();
    touchMode = undefined;
    if (ups.length) client.sendInput(ups);
  };

  canvas.addEventListener("keydown", onKeyDown);
  canvas.addEventListener("keyup", onKeyUp);
  canvas.addEventListener("mousemove", onMove);
  canvas.addEventListener("mousedown", onDown);
  canvas.addEventListener("wheel", onWheel, { passive: false });
  canvas.addEventListener("contextmenu", onMenu);
  canvas.addEventListener("blur", onBlur);
  canvas.addEventListener("pointerdown", onPointerDown);
  canvas.addEventListener("pointermove", onPointerMove);
  canvas.addEventListener("pointerup", onPointerUp);
  canvas.addEventListener("pointercancel", onPointerCancel);
  return () => {
    canvas.removeEventListener("pointerdown", onPointerDown);
    canvas.removeEventListener("pointermove", onPointerMove);
    canvas.removeEventListener("pointerup", onPointerUp);
    canvas.removeEventListener("pointercancel", onPointerCancel);
    canvas.removeEventListener("keydown", onKeyDown);
    canvas.removeEventListener("keyup", onKeyUp);
    canvas.removeEventListener("mousemove", onMove);
    canvas.removeEventListener("mousedown", onDown);
    window.removeEventListener("mouseup", onUp);
    canvas.removeEventListener("wheel", onWheel);
    canvas.removeEventListener("contextmenu", onMenu);
    canvas.removeEventListener("blur", onBlur);
  };
}

/** 親の大きさが変わり、しばらく落ち着いたら cb を呼ぶ。戻り値を呼ぶと解除する */
export function watchSize(
  el: HTMLElement,
  cb: (width: number, height: number) => void,
  delay = 300,
): () => void {
  let timer: ReturnType<typeof setTimeout> | undefined;
  const ro = new ResizeObserver(() => {
    clearTimeout(timer);
    timer = setTimeout(() => cb(el.clientWidth, el.clientHeight), delay);
  });
  ro.observe(el);
  return () => {
    clearTimeout(timer);
    ro.disconnect();
  };
}
