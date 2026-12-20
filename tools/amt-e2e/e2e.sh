#!/bin/sh
# 試験を動かす側(.NET SDK のコンテナ)。偽の AMT(名前 amt.test)を立て、mado(mado.test)に画面と API でつなぐ(tests/e2e/AmtTests.cs)。
# 先に run.sh の mado を起こしておく(同じ amtnet に置く)。画面は out/ に PNG で残る。
# 中からの道(docs/amt-local.md)のために、エージェント amt-agent を同じコンテナで動かす。偽の AMT の 16992 がエージェントから見た
# 127.0.0.1:16992(LMS の位置)になる。エージェントは https の mado にしかつながないので、socat で TLS を受けて mado.test:8080 へ流す。
#   wslc run --rm --network amtnet --network-alias amt.test -v "<リポジトリ>:/src" -w /src mcr.microsoft.com/dotnet/sdk:11.0 sh tools/amt-e2e/e2e.sh
set -e
apt-get update -qq >/dev/null && apt-get install -y -qq socat openssl >/dev/null
A=/tmp/amt-agent
rm -rf $A && mkdir -p $A
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes -days 1 -subj /CN=e2e-ca \
  -keyout $A/ca.key -out $A/ca.crt 2>/dev/null
openssl req -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes -subj /CN=localhost -keyout $A/tls.key -out $A/tls.csr 2>/dev/null
printf 'subjectAltName=DNS:localhost\n' > $A/ext
openssl x509 -req -in $A/tls.csr -CA $A/ca.crt -CAkey $A/ca.key -CAcreateserial -days 1 -extfile $A/ext -out $A/tls.crt 2>/dev/null
cat $A/tls.key $A/tls.crt > $A/tls.pem
cp $A/ca.crt /usr/local/share/ca-certificates/amt-e2e.crt
update-ca-certificates >/dev/null
socat OPENSSL-LISTEN:8443,bind=127.0.0.1,cert=$A/tls.pem,verify=0,fork,reuseaddr TCP:mado.test:8080 &
printf '\003%.0s' $(seq 1 32) > $A/agent.key
chmod 600 $A/agent.key
cat > $A/agent.json <<'JSON'
{ "server": "https://localhost:8443", "key_file": "agent.key" }
JSON

dotnet build agent -v q -nologo
dotnet build tests/e2e -v q -nologo
# 名前は --name で渡す(DaemonSet と同じ形)
dotnet agent/bin/Debug/net11.0/mado-agent.dll --config $A/agent.json --name amt-agent > $A/agent.log 2>&1 &
pwsh tests/e2e/bin/Debug/net11.0/playwright.ps1 install --with-deps chromium >/dev/null
MADO_E2E=amt dotnet run --project tests/e2e --no-build -- --output detailed || { echo "--- agent.log"; cat $A/agent.log; exit 1; }
echo "--- agent.log"
cat $A/agent.log
