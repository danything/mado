// AMT の先のページ(/amt/<名前>)。「開く」で電源の状態を読んでユーザー名とパスワードを確かめ、AMT の画面(amt/view.ts)を出す。
// 閉じると欄に戻る。AMT に断られたら、同じものをもう一度は試さない(AMT は続けて間違えると締め出す)

import { AmtAuthError } from "../amt/client.ts";
import { AmtView } from "../amt/view.ts";
import { loginForm } from "../login.ts";
import { $, describe, newToken, setNote } from "../page.ts";

const home = $<HTMLElement>("#home");
const status = $<HTMLElement>("#status");
const ws = home.dataset.ws ?? "";
// 中からの道(エージェント経由。SOL・IDE-R は無い)。mado が開いたときに決める(docs/amt-local.md の「担当」)
const inside = home.dataset.inside !== undefined;

await loginForm(
  "amt",
  async (login, keep) => {
    setNote(status, "AMT に接続しています…");
    const view = new AmtView(login, { ws, newToken, inside });
    try {
      await view.open();
    } catch (err) {
      setNote(
        status,
        err instanceof AmtAuthError
          ? "AMT のユーザー名かパスワードが違います。続けて間違えると、AMT がしばらく受け付けなくなります"
          : `AMT に接続できませんでした: ${describe(err)}`,
        "error",
      );
      return err instanceof AmtAuthError;
    }
    // 電源の状態を読めた = ユーザー名とパスワードが合っていた
    keep.connected();
    setNote(status, "");
    home.hidden = true;
    await view.wait();
    home.hidden = false;
    return false;
  },
  () => home.hidden === true,
);
