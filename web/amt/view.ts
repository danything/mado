// Intel AMT の画面。SOL の端末(xterm.js)が主で、電源(WS-Man)・IDE-R・リダイレクトの設定は上の常に出ているバー。
// 開くとすぐ SOL につなぐ。バーは RDP と違って引っ込めない(SOL は画面を広く使う必要が薄く、状態をいつも見せたい)。
// AMT のユーザー名とパスワードは、この画面ではメモリに置くだけで、mado への送信はしない(Digest の応答はブラウザが計算する)。
// 保存は、つなぐ前の画面で「この端末に保存する」を選んだときだけ、ブラウザの中に暗号化して置く(saved-login.ts・login.ts)。mado には置かない。

import { WsStream } from "../rdp/stream.ts";
import { gray, openTerminal, type Tty, type Xterm } from "../term.ts";
import { TwoPress } from "../two-press.ts";
import { LoginRequired, WsmanClient } from "./client.ts";
import { IderSession } from "./ider.ts";
import {
  type AddressKey,
  changeIp,
  checkIp,
  getIp,
  ipChanges,
  type IpSettings,
  ipSettings,
  type IpState,
  ipText,
  parseIp,
} from "./ip.ts";
import { SolSession } from "./redirect.ts";
import { SerialText } from "./serial-text.ts";
import {
  isOn,
  type PowerInfo,
  powerStateName,
  returnValueText,
} from "./wsman.ts";

export type AmtLogin = { target: string; username: string; password: string };

export type AmtDeps = {
  /** /api/token を取る(使い捨ての中継のトークン) */
  newToken: (target: string) => Promise<string>;
  /** /ws の URL。SOL と IDE-R はその隣の /ws/amt */
  ws: string;
  /** 中からの道(エージェント経由。docs/amt-local.md)。SOL・IDE-R は無く、WS-Man だけ */
  inside?: boolean;
  /** ページを離れると中止になる。AMT への要求をそこで止める(起動の設定の途中で離れて、リセットだけが届くことのないように) */
  signal?: AbortSignal;
};

/** 電源の操作。value は CIM の PowerState */
type PowerAction = {
  value: number;
  label: string;
  /** ボタンの title に出す説明 */
  description: string;
  /** 電源が入っているときだけ意味がある */
  whenOn?: boolean;
  /** AMT がリクエストできる状態として挙げたときだけ出す(OS 側の対応が要るもの) */
  optional?: boolean;
  danger?: boolean;
  /** 1 回押しで実行する(two-press.ts)。動いている PC に影響しない「電源オン」だけ */
  once?: boolean;
  /** 電源を切る。中からの道(docs/amt-local.md)では出さない(切ると道が消え、入れ直せない) */
  off?: boolean;
};

// 電源の入れ直し(5)は強制再起動とほぼ同じで紛らわしいので出さない
export const POWER_ACTIONS: PowerAction[] = [
  { value: 2, label: "電源オン", description: "電源を入れます", once: true },
  {
    value: 12,
    label: "シャットダウン",
    description:
      "OS にシャットダウンを頼みます。OS が対応していないと何も起きません",
    whenOn: true,
    optional: true,
    off: true,
  },
  {
    value: 14,
    label: "再起動",
    description: "OS に再起動を頼みます。OS が対応していないと何も起きません",
    whenOn: true,
    optional: true,
  },
  {
    value: 10,
    label: "強制再起動",
    description:
      "リセットボタンと同じです。OS を止めずに再起動するので、保存していないデータは失われます",
    whenOn: true,
    danger: true,
  },
  {
    value: 8,
    label: "強制電源オフ",
    description:
      "電源ボタンの長押しと同じです。OS を止めずに電源を切るので、保存していないデータは失われます",
    whenOn: true,
    danger: true,
    off: true,
  },
];

/** いま使える操作。AMT がリクエストできる状態を挙げていればそれに従い、挙げていなければ今の電源の状態で決める。中からは電源を切る操作を除く */
export function powerButtons(
  info: PowerInfo | undefined,
  inside = false,
): PowerAction[] {
  const listed = info?.available ?? [];
  return POWER_ACTIONS.filter((a) =>
    inside && a.off
      ? false
      : listed.length > 0
        ? listed.includes(a.value)
        : a.optional
          ? false
          : info?.state === undefined
            ? true
            : a.whenOn
              ? isOn(info.state)
              : !isOn(info.state),
  );
}

const $ = <T extends HTMLElement>(sel: string) =>
  document.querySelector(sel) as T;

/** 状態を読み直す間隔。操作の後は早めに読む */
const POLL_MS = 15_000;

export class AmtView {
  private readonly root = $<HTMLElement>("#amt");
  private readonly state = $<HTMLElement>("#amt-state");
  private readonly status = $<HTMLElement>("#amt-status");
  private readonly actions = $<HTMLElement>("#amt-actions");
  /** 電源のボタン。「電源オン」は 1 回押し、ほかは 2 回押しで確定する(two-press.ts)。open で作る */
  private power?: TwoPress<PowerAction>;
  /** 電源の操作を AMT に頼んでいる間。その間は電源のボタンを受けない */
  private powerBusy = false;
  private readonly term = $<HTMLElement>("#sol");
  private readonly solButton = $<HTMLButtonElement>("#amt-sol");
  private readonly confirmDialog = $<HTMLDialogElement>("#confirm");
  private readonly iderFile = $<HTMLInputElement>("#ider-file");
  private readonly iderBoot = $<HTMLButtonElement>("#ider-boot");
  private readonly iderStop = $<HTMLButtonElement>("#ider-stop");
  private ider?: IderSession;
  private iderStarting = false;
  /** SOL・IDE-R を有効にしている間 */
  private enabling = false;
  private readonly ipButton = $<HTMLButtonElement>("#amt-ip");
  private readonly ipDialog = $<HTMLDialogElement>("#ip-dialog");
  /** IP の設定を読んでいるか、変えている間 */
  private ipBusy = false;
  /** 電源の状態の読み直しを止めている。IP の設定を変えている間と、変えたあと届かなくなったとき */
  private paused = false;
  private readonly enableRedirectionButton = $<HTMLButtonElement>(
    "#amt-enable-redirection",
  );
  private wsman: WsmanClient;
  private info?: PowerInfo;
  private poll?: ReturnType<typeof setTimeout>;
  private sol?: SolSession;
  private solConnecting = false;
  /** UTF-8 の途中で止まったバイトを出すタイマー(connectSol) */
  private solFlush?: ReturnType<typeof setTimeout>;
  private tty?: Tty;
  private closed?: () => void;
  /** 閉じた。待っている間に閉じられたら、続きをせずに開いたものを閉じる */
  private done = false;
  /** つないでいる途中の中継。閉じたら一緒に閉じる */
  private readonly opening = new Set<WsStream>();

  constructor(
    private readonly login: AmtLogin,
    private readonly deps: AmtDeps,
  ) {
    this.wsman = new WsmanClient(
      login.target,
      login.username,
      login.password,
      undefined,
      deps.signal,
    );
  }

  /** 認証を確かめる。最初の状態を読めたら画面を出し、SOL につなぐ。だめなら例外 */
  async open(): Promise<void> {
    this.info = await this.wsman.power();
    this.live();
    $<HTMLElement>("#amt-name").textContent = this.login.target;
    this.power = new TwoPress(
      this.actions,
      this.status,
      (text, kind) => this.note(text, kind),
      (a) => String(a.value),
      (a) => void this.changePower(a),
    );
    this.renderPower();
    this.root.hidden = false;
    this.root.addEventListener("click", this.onClick);
    this.iderFile.addEventListener("change", this.onFile);
    this.schedule(POLL_MS);
    let term: Xterm;
    try {
      term = await this.terminal();
    } catch (e) {
      // xterm.js を読めなければ、半端に開いたままにしない
      this.close();
      throw e;
    }
    const redirection = await this.checkRedirection();
    if (this.done) return;
    if (this.deps.inside)
      term.writeln(
        gray(
          "中から(この機械のエージェント経由)つないでいます。SOL・IDE-R は使えません(外からつなぐ mado で使えます)",
        ),
      );
    else if (redirection) void this.connectSol();
    else
      term.writeln(
        gray(
          "SOL・IDE-R が無効です。上のバーの「SOL・IDE-R を有効にする」で有効にできます",
        ),
      );
  }

  /** 閉じていたら例外にして、続きをしない */
  private live(): void {
    if (this.done) throw new Error("閉じました");
  }

  /** /ws/amt を開いて使い捨てのトークンを送る。途中で閉じられたら、開いたものも閉じる。使い終わる所で opening から外す */
  private async relay(): Promise<WsStream> {
    const token = await this.deps.newToken(this.login.target);
    this.live();
    const io = await WsStream.open(this.deps.ws.replace(/\/ws$/, "/ws/amt"));
    if (this.done) io.close();
    this.live();
    this.opening.add(io);
    io.write(new TextEncoder().encode(`${token}\n`));
    return io;
  }

  /** リダイレクト(SOL・IDE-R)の受け口が使えるかを読む。無効なら有効にするボタンを出す。読めなければ試してみる */
  private async checkRedirection(): Promise<boolean> {
    try {
      const r = await this.wsman.redirection();
      const ok = r.listener && r.sol && r.ider;
      this.enableRedirectionButton.hidden = ok;
      return ok;
    } catch {
      return true;
    }
  }

  /** SOL・IDE-R を有効にする。AMT の設定を変えるので先に確かめる。できたら SOL につなぐ */
  private async enableRedirection(): Promise<void> {
    if (
      !(await this.ask(
        `${this.login.target}: SOL・IDE-R を有効にする`,
        "AMT の設定を変え、SOL と IDE-R を有効にして、リダイレクトの受け口(16994 / 16995)を開きます。LAN の中から、AMT のユーザー名とパスワードで SOL と IDE-R を使えるようになります。",
        "SOL・IDE-R を有効にする",
      ))
    )
      return;
    const b = this.enableRedirectionButton;
    this.enabling = true;
    this.lock();
    b.setAttribute("aria-busy", "true");
    try {
      await this.wsman.enableRedirection();
      this.note("SOL・IDE-R を有効にしました", "ok");
    } catch (e) {
      this.handle(e);
    } finally {
      b.removeAttribute("aria-busy");
      this.enabling = false;
      if (!this.done) this.lock();
    }
    if (
      (await this.checkRedirection()) &&
      !this.sol &&
      !this.deps.inside &&
      !this.done
    )
      void this.connectSol();
  }

  /** 閉じるまで待つ */
  wait(): Promise<void> {
    if (this.done) return Promise.resolve();
    return new Promise((r) => {
      this.closed = r;
    });
  }

  private onClick = (e: Event) => {
    const b = (e.target as HTMLElement).closest("button");
    if (!b) return;
    if (b.dataset.power) {
      this.pressPower(Number(b.dataset.power));
      return;
    }
    // 別のボタンを押したら、電源の 2 回目の待ちは取り消す
    this.power?.disarm(true);
    if (b.dataset.amt === "sol") void this.toggleSol();
    else if (b.dataset.amt === "close") this.close();
    else if (b === this.iderBoot) this.iderFile.click();
    else if (b === this.enableRedirectionButton) void this.enableRedirection();
    else if (b === this.iderStop) this.ider?.close();
    else if (b === this.ipButton) void this.changeIp();
  };

  // ---- IP の設定(docs/amt-ip.md) ----

  /** 今の設定を読んで窓に出し、変わる項目を確かめてから書き込んで、読み直した結果を出す */
  private async changeIp(): Promise<void> {
    if (this.ipBusy) return;
    this.ipBusy = true;
    this.lock();
    this.ipButton.setAttribute("aria-busy", "true");
    const inside = this.deps.inside;
    try {
      const before = parseIp(await this.wsman.call(getIp()));
      this.live();
      // 前の変更のあと届かなくなって止めていたら、読めたので戻す
      this.paused = false;
      this.ipButton.removeAttribute("aria-busy");
      const want = await this.askIp(before);
      if (!want) return;
      const changes = ipChanges(before, want);
      if (changes.length === 0) {
        this.note("変わる項目がないので、何も送っていません");
        return;
      }
      const notes = [
        want.dhcp &&
          "OS が固定 IP なら、AMT も固定にしてください。AMT だけ DHCP にすると、IP アドレスを取れず LAN から届かなくなることがあります。",
        want.dhcp &&
          "OS も DHCP なら、変えたあと OS でも IP アドレスを取り直してください。取り直さないと、AMT が別の IP アドレスを取ることがあります。",
        !inside &&
          "IP アドレスが変わると、今の接続は切れます。mado.json の host も新しい IP アドレスに直して、mado を再起動してください。",
      ].filter((s) => typeof s === "string");
      if (
        !(await this.ask(
          `${this.login.target}: IP の設定を変更`,
          [changes.join("\n"), ...notes].join("\n\n"),
          "変更する",
          true,
        ))
      )
        return;
      this.paused = true;
      clearTimeout(this.poll);
      this.ipButton.setAttribute("aria-busy", "true");
      this.note("IP の設定を変更しています…(1 分ほどかかることがあります)");
      const r = await changeIp(this.wsman, want, () => this.live());
      if (!r.state) {
        // 電源の状態も読めず、この文が消えるだけなので、読み直しは止めたままにする
        this.note(
          "変更できたかは確かめられませんでした。" +
            (r.error ? `${r.error.message}。` : "") +
            "少し待って開き直してください" +
            (inside || r.error || (!want.dhcp && want.ip === before.ip)
              ? ""
              : `。つながらなければ、mado.json の host を${want.dhcp ? " DHCP で付いた IP アドレス(ルーターなどで調べられます)" : ` ${want.ip} `}に直して mado を再起動してください`),
          "warn",
        );
        return;
      }
      this.paused = false;
      if (!r.done)
        this.note(
          `頼んだとおりになっていません(今の値 → 頼んだ値): ${
            ipChanges(r.state, want).join("、") ||
            "OS と同じ固定 IP を使う設定が残っています"
          }`,
          "error",
        );
      else
        this.note(
          `変更しました(${ipText(r.state)})` +
            (inside
              ? "。LAN から届くかは確かめていません"
              : r.state.ip !== before.ip
                ? "。mado.json の host も直してください"
                : ""),
          r.state.ip ? "ok" : "warn",
        );
    } catch (e) {
      this.paused = false;
      this.handle(e);
    } finally {
      if (!this.done) {
        this.ipBusy = false;
        this.ipButton.removeAttribute("aria-busy");
        this.lock();
        this.schedule(POLL_MS);
      }
    }
  }

  /** 今の設定を欄に入れて出す。「確認」なら入れた値、取消なら undefined */
  private askIp(before: IpState): Promise<IpSettings | undefined> {
    const d = this.ipDialog;
    const form = d.querySelector("form") as HTMLFormElement;
    const error = d.querySelector(".note") as HTMLElement;
    const fields = d.querySelector("fieldset") as HTMLFieldSetElement;
    const input = (name: string) =>
      form.elements.namedItem(name) as HTMLInputElement;
    const mode = form.elements.namedItem("mode") as RadioNodeList;
    const keys = [...fields.querySelectorAll("input")].map(
      (i) => i.name as AddressKey,
    );
    const read = () =>
      ipSettings(
        mode.value === "dhcp",
        Object.fromEntries(keys.map((k) => [k, input(k).value])),
      );
    mode.value = before.dhcp ? "dhcp" : "static";
    for (const k of keys) input(k).value = before[k];
    const onInput = () => {
      fields.disabled = mode.value === "dhcp";
      error.textContent = "";
    };
    onInput();
    const onSubmit = (e: SubmitEvent) => {
      if ((e.submitter as HTMLButtonElement | null)?.value === "cancel") return;
      const bad = checkIp(read());
      if (!bad) return;
      e.preventDefault();
      error.textContent = bad.message;
      input(bad.key).focus();
    };
    form.addEventListener("input", onInput);
    form.addEventListener("submit", onSubmit);
    d.returnValue = "";
    return new Promise((resolve) => {
      d.addEventListener(
        "close",
        () => {
          form.removeEventListener("input", onInput);
          form.removeEventListener("submit", onSubmit);
          resolve(d.returnValue === "ok" ? read() : undefined);
          // 押したボタンは変え終わるまで押せず、焦点を戻せないので、ほかの窓と同じく端末に移す
          this.tty?.term.focus();
        },
        { once: true },
      );
      d.showModal();
    });
  }

  /** IP の設定と、IDE-R・SOL と IDE-R の有効化は、片方の間もう片方を押せなくする(IP が変わると CD が抜ける。確かめる窓も重ねない) */
  private lock(): void {
    const ider = !!this.ider || this.iderStarting;
    this.iderBoot.disabled = ider || this.ipBusy;
    this.enableRedirectionButton.disabled = this.ipBusy;
    this.ipButton.disabled = ider || this.ipBusy || this.enabling;
  }

  private onFile = () => {
    const file = this.iderFile.files?.[0];
    // 同じ ISO をもう一度選んでも change が来るように、選んだら空にする
    this.iderFile.value = "";
    if (file) void this.bootFromIder(file);
  };

  // ---- IDE-R ----

  /**
   * 選んだ ISO を IDE-R の CD-ROM として見せ、次の起動をそこからにして電源を入れる(入っていればリセット)。
   * ISO はブラウザが読んで AMT に送る。mado は AMT へのバイト列を中継するだけ。転送の間はタブを閉じられない
   */
  private async bootFromIder(file: File): Promise<void> {
    if (this.ider) return;
    const on = isOn(this.info?.state);
    const mb = (file.size / 1024 / 1024).toFixed(
      file.size < 10 * 1024 * 1024 ? 1 : 0,
    );
    if (
      !(await this.ask(
        `${this.login.target}: IDE-R の CD から起動`,
        `${file.name}(${mb} MB)を CD-ROM として見せ、そこから起動します。` +
          (on
            ? "いまは電源が入っているので、OS を止めずにリセットします。保存していないデータは失われます。"
            : "電源を入れます。") +
          "起動の間はこのタブを開いたままにしてください。閉じると CD が抜け、起動が止まります。",
        "IDE-R の CD から起動",
        on,
      ))
    )
      return;
    this.iderStarting = true;
    this.lock();
    this.iderBoot.setAttribute("aria-busy", "true");
    this.note("IDE-R を準備しています…");
    let ider: IderSession | undefined;
    try {
      const io = await this.relay();
      try {
        ider = await IderSession.start(io, {
          username: this.login.username,
          password: this.login.password,
          cd: file,
        });
      } catch (e) {
        io.close();
        throw e;
      } finally {
        this.opening.delete(io);
      }
      this.live();
      this.ider = ider;
      this.iderStop.hidden = false;
      window.addEventListener("beforeunload", keepOpen);
      const started = ider;
      started.onProgress = (s) =>
        this.note(
          `IDE-R ${(s.bytesRead / 1024 / 1024).toFixed(1)} MB・セクタ ${s.lastLba}。タブを閉じると起動が止まります`,
        );
      void started.done.then((reason) => {
        if (this.ider !== started) return;
        this.ider = undefined;
        window.removeEventListener("beforeunload", keepOpen);
        this.iderStop.hidden = true;
        this.lock();
        this.note(`IDE-R を終了しました: ${reason}`);
      });
      const r = await this.wsman.bootFromIder(() => {
        if (this.ider !== started)
          throw new Error("IDE-R が終わったので、電源は操作していません");
      });
      const ok = r.result === 0 || r.result === 4096;
      this.note(
        ok
          ? `${r.state === 10 ? "リセット" : "電源オン"}を受け付けました。タブは閉じないでください`
          : `電源の操作に失敗しました: ${returnValueText(r.result)}`,
        ok ? "ok" : "error",
      );
      // 起動の様子は SOL に出る。つないでいなければつなぐ
      if (ok && !this.sol) void this.connectSol();
      this.schedule(3000);
    } catch (e) {
      ider?.close();
      if (e instanceof LoginRequired) this.handle(e);
      else
        this.note(
          `IDE-R で起動できませんでした: ${explainRedirectError(e)}`,
          "error",
        );
    } finally {
      this.iderBoot.removeAttribute("aria-busy");
      this.iderStarting = false;
      if (!this.done) this.lock();
    }
  }

  private schedule(ms: number): void {
    clearTimeout(this.poll);
    if (this.done || this.paused) return;
    this.poll = setTimeout(() => void this.refresh(), ms);
  }

  private async refresh(): Promise<void> {
    try {
      this.info = await this.wsman.power();
      this.renderPower();
    } catch (e) {
      if (!this.paused) this.handle(e);
    }
    if (!this.root.hidden) this.schedule(POLL_MS);
  }

  private renderPower(): void {
    if (this.done) return;
    const s = this.info?.state;
    this.state.textContent = powerStateName(s);
    this.state.dataset.on = String(isOn(s));
    const power = this.power;
    if (!power) return;
    // 15 秒ごとに読み直すので、出す操作が変わったときだけ作り直す(押しかけのボタンと焦点を消さない)
    const actions = powerButtons(this.info, this.deps.inside);
    const shown = [...power.buttons()].map((b) => b.dataset.power).join();
    if (shown === actions.map((a) => String(a.value)).join()) return;
    if (power.pending && !actions.includes(power.pending)) power.disarm(true);
    const focused = this.actions.contains(document.activeElement)
      ? (document.activeElement as HTMLElement).dataset.power
      : undefined;
    // 戻せない操作は控えのボタンで、乗せたときと 2 回目を待つ間は赤い字(塗らない)
    this.actions.replaceChildren(
      ...actions.map((a) => power.button(a, a.description, a.danger)),
    );
    if (focused !== undefined) {
      const bs = [...power.buttons()];
      (bs.find((b) => b.dataset.power === focused) ?? bs[0])?.focus();
    }
  }

  /** 電源のボタンは 2 回押しで確定する。「電源オン」だけは 1 回押し(two-press.ts)。AMT に頼んでいる間は受けない */
  private pressPower(value: number): void {
    const action = POWER_ACTIONS.find((a) => a.value === value);
    if (!action || this.powerBusy) return;
    this.power?.press(action);
  }

  private async changePower(action: PowerAction): Promise<void> {
    const value = action.value;
    this.note(`${action.label}…`);
    this.powerBusy = true;
    try {
      const rv = await this.wsman.changePower(value);
      this.note(
        `${action.label}: ${returnValueText(rv)}`,
        rv === 0 || rv === 4096 ? "ok" : "error",
      );
    } catch (e) {
      this.handle(e);
    } finally {
      this.powerBusy = false;
    }
    // 状態が変わるまで少しかかる
    this.schedule(3000);
  }

  /** 確かめる窓。OK なら true。危ない操作は最初に取消を選んでおく */
  private ask(
    title: string,
    lead: string,
    ok: string,
    danger = false,
  ): Promise<boolean> {
    const d = this.confirmDialog;
    $<HTMLElement>("#confirm-title").textContent = title;
    $<HTMLElement>("#confirm-lead").textContent = lead;
    const okButton = d.querySelector("button[value=ok]") as HTMLButtonElement;
    const cancel = d.querySelector("button[value=cancel]") as HTMLButtonElement;
    okButton.textContent = ok;
    // 戻せない操作の確定は赤い字(塗らない)。窓の見出しの頭に ⚠
    okButton.className = danger ? "danger" : "";
    d.classList.toggle("danger", danger);
    d.returnValue = "";
    return new Promise((resolve) => {
      d.addEventListener(
        "close",
        () => {
          resolve(d.returnValue === "ok");
          // 窓を閉じたら、キー入力を端末に戻す
          this.tty?.term.focus();
        },
        { once: true },
      );
      d.showModal();
      (danger ? cancel : okButton).focus();
    });
  }

  /** バーの状態の文。kind があれば頭にアイコン(style.css の .note) */
  private note(text: string, kind?: "error" | "ok" | "warn"): void {
    if (this.done) return;
    this.status.textContent = text;
    if (kind) this.status.dataset.kind = kind;
    else delete this.status.dataset.kind;
  }

  private handle(e: unknown): void {
    if (this.done) return;
    if (e instanceof LoginRequired) {
      location.href = `/login?to=${encodeURIComponent(location.pathname)}`;
      return;
    }
    this.note(e instanceof Error ? e.message : String(e), "error");
  }

  // ---- SOL ----

  private toggleSol(): Promise<void> {
    if (this.sol) {
      this.sol.close();
      return Promise.resolve();
    }
    return this.connectSol();
  }

  private async connectSol(): Promise<void> {
    if (this.sol || this.solConnecting) return;
    this.solConnecting = true;
    this.solButton.setAttribute("aria-busy", "true");
    try {
      const term = await this.terminal();
      term.writeln(gray("SOL に接続しています…"));
      const io = await this.relay();
      let sol: SolSession;
      try {
        sol = await SolSession.start(io, {
          username: this.login.username,
          password: this.login.password,
        });
      } catch (e) {
        io.close();
        throw e;
      } finally {
        this.opening.delete(io);
      }
      if (this.done) sol.close();
      this.live();
      this.sol = sol;
      // BIOS の CP437 と Linux の UTF-8 の両方を読む(serial-text.ts)。UTF-8 の途中で止まったら少し待って出す
      const text = new SerialText();
      sol.onData = (b) => {
        clearTimeout(this.solFlush);
        term.write(text.decode(b));
        if (text.waiting)
          this.solFlush = setTimeout(() => term.write(text.flush()), 100);
      };
      term.writeln(
        gray(
          "接続しました。キー入力はそのまま送ります。OS が何も書かなければ何も出ません(起動の間は出ます)",
        ),
      );
      this.solButton.textContent = "SOL を切断";
      term.focus();
      void sol.done.then((reason) => {
        if (this.sol !== sol) return;
        this.sol = undefined;
        clearTimeout(this.solFlush);
        this.solButton.textContent = "SOL に接続";
        this.tty?.term.writeln(
          `\r\n${gray(`SOL が切断されました: ${reason}`)}`,
        );
      });
    } catch (e) {
      this.solButton.textContent = "SOL に接続";
      this.tty?.term.writeln(
        `\x1b[31m✕\x1b[0m SOL に接続できませんでした: ${explainRedirectError(e)}`,
      );
    } finally {
      this.solConnecting = false;
      this.solButton.removeAttribute("aria-busy");
    }
  }

  /** 端末は AMT の画面を開くときに読み込む(RDP だけ使うときは xterm.js を読まない) */
  private async terminal(): Promise<Xterm> {
    if (this.tty) return this.tty.term;
    const tty = await openTerminal(this.term);
    if (this.done) tty.dispose();
    this.live();
    const enc = new TextEncoder();
    // キー入力は SOL に送る
    tty.term.onData((s) => this.sol?.send(enc.encode(s)));
    tty.term.onBinary((s) =>
      this.sol?.send(Uint8Array.from(s, (c) => c.charCodeAt(0) & 0xff)),
    );
    this.tty = tty;
    return tty.term;
  }

  /** ページを離れるときは、この中で全部止まる(待つものは無い) */
  close(): void {
    if (this.done) return;
    clearTimeout(this.poll);
    for (const io of this.opening) io.close();
    this.ider?.close();
    this.ider = undefined;
    window.removeEventListener("beforeunload", keepOpen);
    this.iderStop.hidden = true;
    this.iderBoot.disabled = false;
    this.ipButton.disabled = false;
    this.ipButton.removeAttribute("aria-busy");
    this.enableRedirectionButton.disabled = false;
    this.iderFile.removeEventListener("change", this.onFile);
    this.power?.dispose();
    this.power = undefined;
    this.actions.replaceChildren();
    this.enableRedirectionButton.hidden = true;
    this.sol?.close();
    this.sol = undefined;
    clearTimeout(this.solFlush);
    this.tty?.dispose();
    this.tty = undefined;
    // つないだら「SOL を切断」にする(connectSol)
    this.solButton.textContent = "SOL に接続";
    this.note("");
    this.root.removeEventListener("click", this.onClick);
    this.root.hidden = true;
    this.done = true;
    this.closed?.();
  }
}

/** IDE-R の転送の間は、タブを閉じる前にブラウザに確かめさせる */
function keepOpen(e: BeforeUnloadEvent): void {
  e.preventDefault();
}

/**
 * リダイレクトにつなげなかった理由を、次にすることが分かる文にする。
 * mado は AMT の 16994 / 16995 に届かないと「cannot reach AMT」で閉じる(ふつうはリダイレクトが無効なとき)
 */
export function explainRedirectError(e: unknown): string {
  const m = e instanceof Error ? e.message : String(e);
  if (m.includes("cannot reach AMT"))
    return "AMT のリダイレクトが無効です。上のバーの「SOL・IDE-R を有効にする」を押すか、MEBx で有効にしてください";
  if (m.includes("AMT TLS failed"))
    return "AMT と TLS でつなげませんでした。AMT の TLS の設定と cert_sha256 を確かめてください";
  return m;
}
