#!/bin/sh
# mado を Linux のコンテナで動かす。AMT の電源と SOL、Talos のダッシュボードの入口の試験用(tls は off、http の 8080)。
# Talos の先は試験の側(tests/e2e/FakeTalos.cs)が amt.test:50000 に立てる偽の Talos API を読む。talosconfig は試験の側がリポジトリの obj/amt-e2e/ に書く(開くたびに読むので、mado より後でよい)。
# z440-talos-nokey は鍵が無い先(閉じた理由と「もう一度開く」を見る)。
# z440-inside は host の無い AMT の先(中からだけ。docs/amt-local.md)。e2e.sh が同じ偽の AMT の横でエージェント amt-agent(鍵は 0x03 が 32 バイト)を動かす。
# session.key は決まった値にして、試験(tests/e2e)が Cookie とトークンを作れるようにする。OIDC はログインのときにしか使わないので、でたらめな値でよい。
# 偽の AMT(amt.test)は試験の側(e2e.sh)が立てる。画面は dotnet build server が書き出して埋め込む。
#   wslc network create --subnet 10.231.77.0/24 amtnet(住所は必ず指定する。docs/rdp-client.md の試験の注意)
#   wslc run -d --rm --name mado-amt --network amtnet --network-alias mado.test -v "<リポジトリ>:/src" -w /src mcr.microsoft.com/dotnet/sdk:11.0 sh tools/amt-e2e/run.sh
#   wslc run --rm --network amtnet --network-alias amt.test -v "<リポジトリ>:/src" -w /src mcr.microsoft.com/dotnet/sdk:11.0 sh tools/amt-e2e/e2e.sh
set -e
D=/tmp/mado-amt
rm -rf $D && mkdir -p $D/data
printf '\001%.0s' $(seq 1 32) > $D/data/session.key
cat > $D/mado.json <<'EOF'
{
  "host": "mado.test",
  "tls": "off",
  "listen": { "http": 8080 },
  "oidc": { "issuer": "https://idp.invalid", "client_id": "x", "client_secret": "y" },
  "data_dir": "data",
  "targets": [
    { "name": "pc", "host": "amt.test", "mac": "00:00:5E:00:53:01" },
    { "name": "z440-amt", "type": "amt", "host": "amt.test" },
    { "name": "z440-inside", "type": "amt", "machine": "amt-agent", "key_sha256": "648aa5c579fb30f38af744d97d6ec840c7a91277a499a0d780f3e7314eca090b" },
    { "name": "z440-talos", "type": "talos", "talosconfig": "/src/obj/amt-e2e/talosconfig", "node": "amt.test", "mac": "00:00:5E:00:53:02", "wake_via": "amt-agent" },
    { "name": "z440-talos-nokey", "type": "talos", "talosconfig": "missing", "node": "amt.test" }
  ],
  "status": { "port": 0 },
  "update": { "enabled": false }
}
EOF
dotnet build server -v q -nologo
exec dotnet server/bin/Debug/net11.0/mado.dll --config $D/mado.json
