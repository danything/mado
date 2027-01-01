#!/bin/sh
# エージェント(agent/)を Linux のコンテナで動かす。mado の中継と WebRTC の試験用(tests/e2e/RelayTests.cs の Agent と AgentRtc)。
# run.sh の mado(mado.test)に名前 xrdp-agent で張る。鍵は run.sh と同じ 0x02 が 32 バイト(平文のファイル)。
# エージェントがつなぐのは 127.0.0.1 だけなので、socat で 127.0.0.1:3389 を xrdp:3389 へ流す。
# mado の証明書は run.sh の CA(tools/relay-e2e/.ca.crt)を OS に信頼させる。run.sh が待ち受けてから動かす。
# WebRTC の libdatachannel は、リリースに Linux のものが無いのでソースから作る。版と sha256 は agent/libdatachannel.targets のもの。
# 作ったものは obj/vendor/libdatachannel/<版>/linux-x64/ に置き、2 回目からは作らない(初回は数分かかる)。
#   wslc run -d --rm --name mado-agent --network madonet -v "<リポジトリ>:/src" -w /src mcr.microsoft.com/dotnet/sdk:11.0 sh tools/relay-e2e/agent.sh
set -e
apt-get update -qq >/dev/null && apt-get install -y -qq socat >/dev/null
cp /src/tools/relay-e2e/.ca.crt /usr/local/share/ca-certificates/mado-e2e.crt
update-ca-certificates >/dev/null
socat TCP-LISTEN:3389,bind=127.0.0.1,fork,reuseaddr TCP:xrdp:3389 &

T=/src/agent/libdatachannel.targets
V=$(sed -n 's|.*<LibDataChannelVersion>\(.*\)</LibDataChannelVersion>.*|\1|p' $T)
SHA=$(sed -n 's|.*<LibDataChannelSha256Source>sha256:\(.*\)</LibDataChannelSha256Source>.*|\1|p' $T)
L=/src/obj/vendor/libdatachannel/$V/linux-x64
if [ "$(cat $L/verified 2>/dev/null)" != "$SHA" ] || [ ! -f $L/libdatachannel.so ]; then
  echo "libdatachannel $V をソースから作る"
  apt-get install -y -qq cmake g++ libssl-dev unzip >/dev/null
  B=/tmp/ldc && rm -rf $B && mkdir -p $B && cd $B
  curl -fsSL -o src.zip "https://github.com/paullouisageneau/libdatachannel/releases/download/v$V/libdatachannel-v$V.zip"
  echo "$SHA  src.zip" | sha256sum -c - >/dev/null || { echo "libdatachannel-v$V.zip の sha256 が agent/libdatachannel.targets と合わない" >&2; exit 1; }
  unzip -q src.zip && rm src.zip
  # zip の直下がソース(上に 1 段あってもよい)
  S=.; [ -f CMakeLists.txt ] || S=$(dirname "$(ls -d */CMakeLists.txt | head -1)")
  # DataChannel だけ使う(メディアと WebSocket は要らない)
  cmake -S "$S" -B build -DCMAKE_BUILD_TYPE=Release -DNO_MEDIA=ON -DNO_WEBSOCKET=ON -DNO_EXAMPLES=ON -DNO_TESTS=ON >/dev/null
  cmake --build build -j"$(nproc)" >/dev/null
  rm -rf $L && mkdir -p $L
  cp -L build/libdatachannel.so $L/libdatachannel.so
  echo "$SHA" > $L/verified
  cd / && rm -rf $B
fi
# .NET は "libdatachannel.so" の名前で dlopen する。ldconfig のキャッシュには soname(.so.0.25)しか載らないので、探す既定の場所に置く
cp $L/libdatachannel.so /usr/lib/

D=/tmp/mado-agent
rm -rf $D && mkdir -p $D
printf '\002%.0s' $(seq 1 32) > $D/agent.key
chmod 600 $D/agent.key
cat > $D/agent.json <<'JSON'
{ "server": "https://mado.test", "name": "xrdp-agent", "key_file": "agent.key", "rdp_port": 3389 }
JSON

cd /src
dotnet build agent -v q -nologo
exec dotnet agent/bin/Debug/net11.0/mado-agent.dll --config $D/agent.json
