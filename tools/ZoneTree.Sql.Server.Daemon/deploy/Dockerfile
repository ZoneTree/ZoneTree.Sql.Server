# ztsqld in a container: the native executable on a minimal image, without .NET.
#
# The server builds against the source of ZoneTree.Sql and PureGate.Socket cloned next to it
# (Directory.Build.props), so the build context is the directory that holds the three repositories side by side
# (keep their bin/ and obj/ out of it with a .dockerignore there):
#   docker build -f ZoneTree.Sql.Server/tools/ZoneTree.Sql.Server.Daemon/deploy/Dockerfile -t ztsqld .
# Make the data root once (the password is read without echo, or from ZTSQLD_ADMIN_PASSWORD), then run:
#   docker volume create ztsqld
#   docker run --rm -it -v ztsqld:/data ztsqld init --admin admin
#   docker run -d --name ztsqld -v ztsqld:/data -p 9663:9663 \
#     -e ZTSQLD_LISTEN=0.0.0.0:9663 -e ZTSQLD_TLS_PFX=/data/server.pfx -e ZTSQLD_TLS_PASSWORD=... ztsqld
# A network address other than loopback needs TLS (or ZTSQLD_ALLOW_PLAINTEXT_NETWORK_ACCESS=true).
# docker stop sends SIGTERM, which drains: allow more than the drain timeout (docker stop -t 60).

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
# Native AOT links with clang.
RUN apt-get update \
 && apt-get install -y --no-install-recommends clang zlib1g-dev \
 && rm -rf /var/lib/apt/lists/*
WORKDIR /src
COPY . .
ARG TARGETARCH
RUN case "$TARGETARCH" in arm64) rid=linux-arm64 ;; *) rid=linux-x64 ;; esac \
 && dotnet publish ZoneTree.Sql.Server/tools/ZoneTree.Sql.Server.Daemon -c Release -r "$rid" -o /out \
 && mkdir /data

FROM mcr.microsoft.com/dotnet/runtime-deps:11.0-noble-chiseled
COPY --from=build /out/ztsqld /usr/local/bin/ztsqld
# The image's non-root user (app, $APP_UID, 1654) owns the data root; a new volume takes this ownership.
COPY --from=build --chown=1654:1654 /data /data
USER $APP_UID
ENV ZTSQLD_DATA_ROOT=/data
VOLUME /data
EXPOSE 9663
ENTRYPOINT ["/usr/local/bin/ztsqld"]
CMD ["run"]
