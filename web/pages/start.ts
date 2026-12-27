// どのページでも読む入口。<main> の data-page のモジュール(rdp.js など)を動かし、htmx が次のページに入れ替えるときは、
// 前のページの signal を中止にしてから次を動かす(同じ URL の module は 2 回目に動き直さないので、ここから呼ぶ)

let page = new AbortController();

async function start(): Promise<void> {
  page.abort();
  page = new AbortController();
  const { signal } = page;
  const name = document.querySelector("main")?.dataset.page;
  // エラーの文だけのページには無い
  if (!name) return;
  const { default: run } = (await import(`/assets/${name}`)) as {
    default: (signal: AbortSignal) => unknown;
  };
  if (!signal.aborted) run(signal);
}

document.addEventListener("htmx:before:swap", () => {
  page.abort();
  // 前のページの要素を使い回させない(htmx は同じ id の要素を次のページへ移して残す。無ければ作り直す)
  const main = document.querySelector("main");
  if (!main) return;
  main.id = "leaving";
  for (const el of main.querySelectorAll("[id]")) el.removeAttribute("id");
});
document.addEventListener("htmx:after:settle", () => void start());
void start();

export {};
