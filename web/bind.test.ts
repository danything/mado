// サーバーの値をページに入れる(bind.ts)の試験。

import { bind } from "./bind.ts";
import { describe, expect, test } from "./testing.ts";

/** 試験の印の入った要素。中身はこの試験が決めた固定の字だけ */
function page(): HTMLElement {
  const root = document.createElement("div");
  root.dataset.set = "data-state:state";
  const h = root.appendChild(document.createElement("h2"));
  h.dataset.text = "host";
  const fill = root.appendChild(document.createElement("span"));
  fill.dataset.meter = "cpuFill";
  const ul = root.appendChild(document.createElement("ul"));
  ul.dataset.list = "services";
  const t = ul.appendChild(document.createElement("template"));
  const li = t.content.appendChild(document.createElement("li"));
  li.dataset.set = "data-health:health";
  const id = li.appendChild(document.createElement("span"));
  id.dataset.text = "id";
  return root;
}

describe("bind", () => {
  test("字と属性と行を入れる。字は HTML として読まない", () => {
    const root = page();
    bind(root, {
      state: "live",
      host: "<b>z440</b>",
      cpuFill: 0.25,
      services: [
        { id: "etcd", health: "trouble" },
        { id: "<i>apid</i>", health: "ok" },
      ],
    });
    expect(root.dataset.state).toBe("live");
    expect(root.querySelector("h2")?.textContent).toBe("<b>z440</b>");
    expect(root.querySelector("b")).toBe(null);
    const rows = [...root.querySelectorAll("li")];
    expect(rows.map((r) => [r.dataset.health, r.textContent])).toEqual([
      ["trouble", "etcd"],
      ["ok", "<i>apid</i>"],
    ]);
    expect(root.querySelector("i")).toBe(null);
    // 写しの元は残す(次に並べ直すため)
    expect(root.querySelector("ul > template")).not.toBe(null);
  });

  test("並べ直すと前の行は消え、メーターは前の長さから動く", () => {
    const root = page();
    bind(root, { cpuFill: 0.25, services: [{ id: "a" }, { id: "b" }] });
    bind(root, { cpuFill: 0.5, services: [{ id: "c" }] });
    expect([...root.querySelectorAll("li")].map((r) => r.textContent)).toEqual([
      "c",
    ]);
    const fill = root.querySelector<HTMLElement>("[data-meter]");
    expect(fill?.style.getPropertyValue("--from")).toBe("0.25");
    expect(fill?.style.getPropertyValue("--to")).toBe("0.5");
  });

  test("値が無ければ空にする", () => {
    const root = page();
    bind(root, { host: "z" });
    bind(root, {});
    expect(root.querySelector("h2")?.textContent).toBe("");
    expect(root.querySelectorAll("li").length).toBe(0);
  });
});
