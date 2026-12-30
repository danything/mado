// つなぐ先の一覧(/)。一覧は先のページへのリンクなので、ここでするのは保存の片付けとログアウトと版の確かめ(page.ts)、生死の確認と「起動」(reach.ts)だけ

import { homePage } from "../page.ts";
import { reach } from "../reach.ts";

export default (signal: AbortSignal) => {
  reach.watch(document, signal);
  return homePage(() => true, signal);
};
