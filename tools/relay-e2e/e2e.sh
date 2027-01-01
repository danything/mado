#!/bin/sh
# 試験を動かす側(.NET SDK のコンテナ)。run.sh が書いた CA を Chromium(NSS)に信頼させてから、tests/e2e/RelayTests.cs を動かす
#   wslc run --rm --network madonet -v "<リポジトリ>:/src" -w /src mcr.microsoft.com/dotnet/sdk:11.0 sh tools/relay-e2e/e2e.sh
set -e
apt-get update -qq >/dev/null && apt-get install -y -qq libnss3-tools >/dev/null
mkdir -p "$HOME/.pki/nssdb"
certutil -d "sql:$HOME/.pki/nssdb" -N --empty-password 2>/dev/null || true
certutil -d "sql:$HOME/.pki/nssdb" -A -t "C,," -n mado-e2e -i /src/tools/relay-e2e/.ca.crt
dotnet build tests/e2e -v q -nologo
pwsh tests/e2e/bin/Debug/net11.0/playwright.ps1 install --with-deps chromium >/dev/null
MADO_E2E=relay dotnet run --project tests/e2e --no-build -- --output detailed
