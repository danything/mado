# Linux のコンテナで動かす mado(リバースプロキシの後ろ。README の「コンテナで動かす」)。
# Native AOT なので SDK でビルドして chiseled(distroless。シェルもパッケージマネージャも無い)の上に置くだけ。
# chiseled は glibc なので、ビルドも同じ Ubuntu(resolute)の SDK で linux-x64 向けに組む。-aot の SDK には AOT のリンクに要る clang などが入っている。
# 画面(web/)は server のビルドが bun で束ねて縮めて埋め込む(Bun はビルドの段だけ。web/web.targets が取って integrity を確かめる。実行の段には入らない)
FROM mcr.microsoft.com/dotnet/sdk:11.0-resolute-aot AS build
WORKDIR /src
COPY tsconfig.json ./
COPY web/ web/
COPY server/ server/
COPY agent/ agent/
# 版はリリースのときにタグから入れる(release.yml)
ARG VERSION=0.0.0
RUN dotnet publish server/Mado.csproj -c Release -r linux-x64 -o /out -p:Version=$VERSION
# エージェント(AMT の中からの道。docs/amt-local.md)。Kubernetes では DaemonSet が /app/mado-agent を動かす。WebRTC の libdatachannel は入れない
RUN dotnet publish agent/MadoAgent.csproj -c Release -r linux-x64 -o /out-agent -p:Version=$VERSION

# 実行段は runtime-deps の chiseled(glibc・libstdc++・OpenSSL・CA 証明書。利用者は app、uid 1654)。
# OpenSSL は OIDC と ACME の TLS と、Talos API の mTLS(libssl を直接呼ぶ)に使う。
# WebTransport の libmsquic は入れない(UDP はリバースプロキシを通らないので、コンテナでは使わない。mado.json の webtransport は false)。
# 版は /var/lib/dpkg/status にあり、Trivy などが読める
FROM mcr.microsoft.com/dotnet/runtime-deps:11.0.1-resolute-chiseled
COPY --from=build /out/mado /app/mado
COPY --from=build /out-agent/mado-agent /app/mado-agent
EXPOSE 8080
# chiseled の既定も app (uid 1654) だが、明示する (Trivy DS-0002)。Kubernetes のエージェントは securityContext で uid 0 にする (/dev/mei* が root の 0600)
USER $APP_UID
# 設定は /etc/mado/mado.json(Kubernetes の ConfigMap を置く)。client secret・talosconfig の場所はその中に書く。
# Talos のダッシュボードと電源の操作は Talos API(gRPC、50000)を直接読むので、talosctl は入れない(docs/talos.md)
ENTRYPOINT ["/app/mado", "--config", "/etc/mado/mado.json"]
