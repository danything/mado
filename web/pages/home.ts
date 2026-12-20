// つなぐ先の一覧(/)。一覧は先のページへのリンクなので、ここでするのは保存の片付けとログアウトと版の確かめだけ(page.ts)

import { homePage } from "../page.ts";

await homePage(() => true);
