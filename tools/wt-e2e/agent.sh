#!/bin/sh
# エージェント(agent/)を Linux のコンテナで動かす。mado の中継の試験用(tests/e2e/WebTransportTests.cs の Agent)。
# run.sh の mado(mado.test)に名前 xrdp-agent で張る。鍵は run.sh と同じ 0x02 が 32 バイト(平文のファイル)。
# エージェントがつなぐのは 127.0.0.1 だけなので、socat で 127.0.0.1:3389 を xrdp:3389 へ流す。
# mado の証明書は run.sh の CA(tools/wt-e2e/.ca.crt)を OS に信頼させる。run.sh が待ち受けてから動かす。
#   wslc run -d --rm --name mado-agent --network wtnet -v "<リポジトリ>:/src" -w /src mcr.microsoft.com/dotnet/sdk:11.0 sh tools/wt-e2e/agent.sh
set -e
apt-get update -qq >/dev/null && apt-get install -y -qq socat >/dev/null
cp /src/tools/wt-e2e/.ca.crt /usr/local/share/ca-certificates/mado-e2e.crt
update-ca-certificates >/dev/null
socat TCP-LISTEN:3389,bind=127.0.0.1,fork,reuseaddr TCP:xrdp:3389 &

D=/tmp/mado-agent
rm -rf $D && mkdir -p $D
printf '\002%.0s' $(seq 1 32) > $D/agent.key
chmod 600 $D/agent.key
cat > $D/agent.json <<'EOF'
{ "server": "https://mado.test", "name": "xrdp-agent", "key_file": "agent.key", "rdp_port": 3389 }
EOF

cd /src
dotnet build agent -v q -nologo
exec dotnet agent/bin/Debug/net11.0/mado-agent.dll --config $D/agent.json
