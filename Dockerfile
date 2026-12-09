# Linux のコンテナで動かす mado(リバースプロキシの後ろ。README の「コンテナで動かす」)。
# Native AOT なので SDK でビルドして runtime-deps に置くだけ。実行段は Ubuntu の chiseled(distroless。シェルもパッケージマネージャも無い)。
# chiseled は glibc なので、ビルドも同じ Ubuntu(resolute)の SDK で linux-x64 向けに組む。-aot の SDK には AOT のリンクに要る clang などが入っている。
# 画面(web/)は server のビルドが tsc で書き出して埋め込む(道具は web/web.targets が取って integrity を確かめる)
FROM mcr.microsoft.com/dotnet/sdk:11.0-resolute-aot AS build
WORKDIR /src
COPY tsconfig.json ./
COPY web/ web/
COPY server/ server/
# 版はリリースのときにタグから入れる(release.yml)
ARG VERSION=0.0.0
RUN dotnet publish server/Mado.csproj -c Release -r linux-x64 -o /out -p:Version=$VERSION

# Talos のダッシュボードと電源の操作に使う talosctl(Go の静的なバイナリ 1 つ)。公式のイメージから取り、digest で中身を固定する。
# 版はノードの Talos と揃える(gitops の bootstrap/talos.sops.yaml)。Renovate が版と digest を一緒に上げる
FROM ghcr.io/siderolabs/talosctl:v1.15.0-beta.1@sha256:0d065732406aba493f41f28e8c8a58d3a987b6ca5afbc31bba6f9f2a538a0c58 AS talosctl

# 繋ぐのは glibc・libstdc++・OpenSSL(OIDC と ACME の TLS)と CA 証明書だけで、どれも chiseled の runtime-deps にある。
# WebTransport の libmsquic は入れない(UDP はリバースプロキシを通らないので、コンテナでは使わない。mado.json の webtransport は false)。
# 利用者は app(uid 1654)
FROM mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled
COPY --from=build /out/mado /app/mado
COPY --from=talosctl /talosctl /usr/local/bin/talosctl
USER app
EXPOSE 8080
# 設定は /etc/mado/mado.json(Kubernetes の ConfigMap を置く)。client secret・talosconfig の場所はその中に書く
ENTRYPOINT ["/app/mado", "--config", "/etc/mado/mado.json"]
