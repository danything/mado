#!/bin/sh
# 試験を動かす側(.NET SDK のコンテナ)。偽の AMT(名前 amt.test)を立て、mado(mado.test)に画面と API でつなぐ(tests/e2e/AmtTests.cs)。
# 先に run.sh の mado を起こしておく(同じ amtnet に置く)。画面は out/ に PNG で残る。
#   wslc run --rm --network amtnet --network-alias amt.test -v "<リポジトリ>:/src" -w /src mcr.microsoft.com/dotnet/sdk:11.0 sh tools/amt-e2e/e2e.sh
set -e
dotnet build tests/e2e -v q -nologo
pwsh tests/e2e/bin/Debug/net11.0/playwright.ps1 install --with-deps chromium >/dev/null
MADO_E2E=amt dotnet run --project tests/e2e --no-build -- --output detailed
