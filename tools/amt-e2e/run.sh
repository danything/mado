#!/bin/sh
# mado を Linux のコンテナで動かす。AMT の電源と SOL、Talos のダッシュボードの入口の試験用(tls は off、http の 8080)。
# Talos の先は偽の talosctl(受け取った引数を書いて終わるシェル)を pty で動かす。ダッシュボードは「exited 0」で閉じ、電源の操作は受け付けられる。
# session.key は決まった値にして、試験(tests/e2e)が Cookie とトークンを作れるようにする。OIDC はログインのときにしか使わないので、でたらめな値でよい。
# 偽の AMT(amt.test)は試験の側(e2e.sh)が立てる。画面は dotnet build server が書き出して埋め込む。
#   wslc network create amtnet
#   wslc run -d --rm --name mado-amt --network amtnet --network-alias mado.test -v "<リポジトリ>:/src" -w /src mcr.microsoft.com/dotnet/sdk:11.0 sh tools/amt-e2e/run.sh
#   wslc run --rm --network amtnet --network-alias amt.test -v "<リポジトリ>:/src" -w /src mcr.microsoft.com/dotnet/sdk:11.0 sh tools/amt-e2e/e2e.sh
set -e
D=/tmp/mado-amt
rm -rf $D && mkdir -p $D/data
printf '\001%.0s' $(seq 1 32) > $D/data/session.key
printf 'context: e2e\n' > $D/talosconfig
printf '#!/bin/sh\necho "talosctl $*"\n' > $D/talosctl
chmod +x $D/talosctl
cat > $D/mado.json <<'EOF'
{
  "host": "mado.test",
  "tls": "off",
  "listen": { "http": 8080 },
  "oidc": { "issuer": "https://idp.invalid", "client_id": "x", "client_secret": "y" },
  "data_dir": "data",
  "targets": [
    { "name": "pc", "host": "127.0.0.1" },
    { "name": "z440-amt", "type": "amt", "host": "amt.test" },
    { "name": "z440-talos", "type": "talos", "talosconfig": "talosconfig", "node": "10.10.0.4", "talosctl": "talosctl" }
  ],
  "status": { "port": 0 },
  "update": { "enabled": false }
}
EOF
dotnet build server -v q -nologo
exec dotnet server/bin/Debug/net11.0/mado.dll --config $D/mado.json
