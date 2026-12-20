# Linux のコンテナで動かす mado(リバースプロキシの後ろ。README の「コンテナで動かす」)。
# Native AOT なので SDK でビルドして chiseled(distroless。シェルもパッケージマネージャも無い)の上に置くだけ。
# chiseled は glibc なので、ビルドも同じ Ubuntu(resolute)の SDK で linux-x64 向けに組む。-aot の SDK には AOT のリンクに要る clang などが入っている。
# 画面(web/)は server のビルドが bun で束ねて縮めて埋め込む(Bun はビルドの段だけ。web/web.targets が取って integrity を確かめる。実行の段には入らない)
FROM mcr.microsoft.com/dotnet/sdk:11.0-resolute-aot AS build
WORKDIR /src
COPY tsconfig.json ./
COPY web/ web/
COPY server/ server/
# 版はリリースのときにタグから入れる(release.yml)
ARG VERSION=0.0.0
RUN dotnet publish server/Mado.csproj -c Release -r linux-x64 -o /out -p:Version=$VERSION

# 実行段の根は Chisel で自分で切り出す(中身は mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled と同じ作り。dotnet/dotnet-docker の Dockerfile に倣う)。
# MCR のイメージは Ubuntu の修正を取り込むまで間があく(libc6 の CVE-2026-136270 で 2.43-2ubuntu2.7 のままだった)ので、
# ビルドのたびに resolute-security / -updates の今の版から切り出す。
# 繋ぐのは glibc・libstdc++・OpenSSL(OIDC と ACME の TLS、Talos API の mTLS は libssl を直接呼ぶ)と CA 証明書だけ。
# WebTransport の libmsquic は入れない(UDP はリバースプロキシを通らないので、コンテナでは使わない。mado.json の webtransport は false)。
# chisel-wrapper は Trivy などが版を読めるよう /var/lib/dpkg/status も書く
FROM buildpack-deps:resolute-curl AS rootfs
ARG CHISEL_VERSION=v1.5.1
ARG CHISEL_SHA384=89612f46de83e850aae11fca26a32a22cc2964891f2cc538211b906787d2b83e4496fa203a5074e06a9932f1fbe84a73
ARG ROCKS_TOOLBOX_VERSION=v1.2.1
ARG CHISEL_WRAPPER_SHA256=6186db1e6a9cfb157e3a256a1eff26ba144096b02d4249eba9ac5d6681a646b9
RUN apt-get update && apt-get install -y --no-install-recommends file && rm -rf /var/lib/apt/lists/*
RUN curl --fail --show-error --location --output chisel.tar.gz "https://github.com/canonical/chisel/releases/download/$CHISEL_VERSION/chisel_${CHISEL_VERSION}_linux_amd64.tar.gz" \
    && echo "$CHISEL_SHA384  chisel.tar.gz" | sha384sum -c - \
    && tar --gzip --extract --no-same-owner --file chisel.tar.gz --directory /usr/bin/ \
    && rm chisel.tar.gz \
    && curl --fail --show-error --location --output /usr/bin/chisel-wrapper "https://raw.githubusercontent.com/canonical/rocks-toolbox/$ROCKS_TOOLBOX_VERSION/chisel-wrapper" \
    && echo "$CHISEL_WRAPPER_SHA256  /usr/bin/chisel-wrapper" | sha256sum -c - \
    && chmod 755 /usr/bin/chisel-wrapper
# 利用者は app(uid 1654。runtime-deps と同じ)
RUN groupadd --gid=1654 app \
    && useradd --no-log-init --uid=1654 --gid=1654 --shell /bin/false app \
    && install --directory --mode 0755 --owner 1654 --group 1654 /rootfs/home/app \
    && mkdir --parents /rootfs/etc /rootfs/var/lib/dpkg \
    && grep '^\(root\|app\):' /etc/passwd > /rootfs/etc/passwd \
    && grep '^\(root\|app\):' /etc/group > /rootfs/etc/group
RUN chisel-wrapper --generate-dpkg-status /rootfs/var/lib/dpkg/status -- \
        --release ubuntu-26.04 --ignore=unstable --root /rootfs \
        base-files_base \
        base-files_chisel \
        base-files_release-info \
        ca-certificates_data \
        libc6_libs \
        libgcc-s1_libs \
        libssl3t64_libs \
        libstdc++6_libs

FROM scratch
COPY --from=rootfs /rootfs /
COPY --from=build /out/mado /app/mado
USER app
EXPOSE 8080
# 設定は /etc/mado/mado.json(Kubernetes の ConfigMap を置く)。client secret・talosconfig の場所はその中に書く。
# Talos のダッシュボードと電源の操作は Talos API(gRPC、50000)を直接読むので、talosctl は入れない(docs/talos.md)
ENTRYPOINT ["/app/mado", "--config", "/etc/mado/mado.json"]
