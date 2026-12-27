// Renovate の postUpgradeTasks から呼ぶ (renovate.json)。版を上げた枝で、web/web.targets と
// agent/libdatachannel.targets に固定したハッシュを、新しい版の公式の値に書き換える。
// npm のものは dist.integrity (sha512-<base64>)、GitHub のリリースのものはファイルの digest (sha256:<16 進>)。
// ビルドはこの値と取ったファイルを照らす。動くのは Renovate のコンテナの中、リポジトリの直下。許可は
// danything/gitops の deploy/renovate/renovate.yaml の RENOVATE_ALLOWED_COMMANDS。手で動かしてもよい:
// node scripts/renovate-post-upgrade.mjs
import { readFileSync, writeFileSync } from "node:fs";

const PLATFORMS = [
  "linux-x64",
  "linux-arm64",
  "win32-x64",
  "win32-arm64",
  "darwin-x64",
  "darwin-arm64",
];
const pascal = (p) =>
  p
    .split("-")
    .map((s) => s[0].toUpperCase() + s.slice(1))
    .join("");
// Bun のリリースのファイル名 (web/web.targets の _BunTarget)
const bunAsset = (p) => {
  const [os, cpu] = p.split("-");
  return `bun-${os === "win32" ? "windows" : os}-${cpu === "x64" ? "x64" : "aarch64"}.zip`;
};

// name: 書き換えるプロパティ (platform 付きなら PLATFORMS の分だけ)、version: 版のプロパティ
const FILES = {
  "web/web.targets": [
    {
      name: "BunSha256",
      platforms: true,
      version: "BunVersion",
      gh: (v, p) => ["oven-sh/bun", `bun-v${v}`, bunAsset(p)],
    },
    {
      name: "XtermIntegrity",
      version: "XtermVersion",
      npm: () => "@xterm/xterm",
    },
    {
      name: "XtermAddonFitIntegrity",
      version: "XtermAddonFitVersion",
      npm: () => "@xterm/addon-fit",
    },
    {
      name: "BladesIntegrity",
      version: "BladesVersion",
      npm: () => "@sveti/blades",
    },
    {
      name: "SuttoSha256",
      version: "SuttoVersion",
      gh: (v) => ["danything/sutto", `v${v}`, "sutto.js"],
    },
  ],
  "agent/libdatachannel.targets": [
    {
      name: "LibDataChannelSha256WinX64",
      version: "LibDataChannelVersion",
      gh: (v) => [
        "paullouisageneau/libdatachannel",
        `v${v}`,
        `libdatachannel-v${v}-windows-x64.zip`,
      ],
    },
    {
      name: "LibDataChannelSha256Source",
      version: "LibDataChannelVersion",
      gh: (v) => [
        "paullouisageneau/libdatachannel",
        `v${v}`,
        `libdatachannel-v${v}.zip`,
      ],
    },
  ],
};

async function get(url, headers = {}) {
  const r = await fetch(url, { headers, signal: AbortSignal.timeout(30e3) });
  if (!r.ok) throw new Error(`${url} を読めなかった: ${r.status}`);
  return r.json();
}

async function npmIntegrity(pkg, version) {
  const i = (await get(`https://registry.npmjs.org/${pkg}/${version}`)).dist
    ?.integrity;
  if (!/^sha512-[A-Za-z0-9+/]+={0,2}$/.test(i ?? ""))
    throw new Error(
      `${pkg}@${version} の dist.integrity が sha512 でない: ${i}`,
    );
  return i;
}

const releases = new Map();
async function ghDigest(repo, tag, asset) {
  const key = `${repo}@${tag}`;
  if (!releases.has(key)) {
    const token = process.env.GITHUB_TOKEN;
    releases.set(
      key,
      await get(`https://api.github.com/repos/${repo}/releases/tags/${tag}`, {
        Accept: "application/vnd.github+json",
        ...(token ? { Authorization: `Bearer ${token}` } : {}),
      }),
    );
  }
  const d = releases.get(key).assets?.find((a) => a.name === asset)?.digest;
  if (!/^sha256:[0-9a-f]{64}$/.test(d ?? ""))
    throw new Error(`${key} の ${asset} の digest が無い: ${d}`);
  return d;
}

for (const [file, deps] of Object.entries(FILES)) {
  let xml = readFileSync(file, "utf8");
  for (const d of deps) {
    const version = xml.match(
      // nosemgrep: javascript_dos_rule-non-literal-regexp -- d.version は上の FILES の定数
      new RegExp(`<${d.version}>([^<]+)</${d.version}>`),
    )?.[1];
    if (!version) throw new Error(`${file} に ${d.version} が無い`);
    for (const p of d.platforms ? PLATFORMS : [null]) {
      const name = p ? d.name + pascal(p) : d.name;
      // nosemgrep: javascript_dos_rule-non-literal-regexp -- name は上の FILES の定数から作る
      const re = new RegExp(`<${name}>[^<]*</${name}>`);
      if (!re.test(xml)) throw new Error(`${file} に ${name} が無い`);
      const value = d.npm
        ? await npmIntegrity(d.npm(p), version)
        : await ghDigest(...d.gh(version, p));
      xml = xml.replace(re, `<${name}>${value}</${name}>`);
    }
  }
  writeFileSync(file, xml);
}
