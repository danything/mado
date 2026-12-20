// サーバーが書いたページに、サーバーから来た値を入れる(HTML は読まない)。印は data 属性で、どのページでも使える。
//   data-text="キー"        字(textContent)
//   data-set="属性:キー"    属性
//   data-meter="キー"       線の長さ(0〜1)。--from(前の長さ)から --to へ CSS の animation で動かし直す
//   data-list="キー"        中の <template> の写しを、値の配列の数だけ並べる。写しの中はその行の値で入れる

export type Values = Record<string, unknown>;

/** el と、el の中の印に値を入れる。並べた行(別の data-list の中)には入れない */
export function bind(el: HTMLElement, v: Values): void {
  const scope = el.closest("[data-list]");
  const mine = (sel: string) =>
    [el, ...el.querySelectorAll<HTMLElement>(sel)].filter(
      (e) =>
        e.matches(sel) &&
        (e === el || e.parentElement?.closest("[data-list]") === scope),
    );
  for (const e of mine("[data-text]"))
    e.textContent = String(v[e.dataset.text ?? ""] ?? "");
  for (const e of mine("[data-set]")) {
    const [name = "", key = ""] = (e.dataset.set ?? "").split(":");
    e.setAttribute(name, String(v[key] ?? ""));
  }
  for (const e of mine("[data-meter]")) {
    e.style.setProperty("--from", e.style.getPropertyValue("--to") || "0");
    e.style.setProperty("--to", String(Number(v[e.dataset.meter ?? ""]) || 0));
    for (const a of e.getAnimations()) {
      a.cancel();
      a.play();
    }
  }
  for (const e of mine("[data-list]")) {
    const t = e.querySelector<HTMLTemplateElement>(":scope > template");
    const row = t?.content.firstElementChild;
    if (!t || !row) continue;
    const items = (v[e.dataset.list ?? ""] as Values[] | undefined) ?? [];
    e.replaceChildren(
      t,
      ...items.map((item) => {
        const r = row.cloneNode(true) as HTMLElement;
        bind(r, item);
        return r;
      }),
    );
  }
}
