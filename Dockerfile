# --- Stage 1: Builder (Shard CLI + GCC + Linux glibc/epoll) ---
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS builder

RUN apt-get update && apt-get install -y --no-install-recommends gcc libc6-dev && rm -rf /var/lib/apt/lists/*

WORKDIR /src
COPY . .

# 1. Собираем сам компилятор Shard
RUN dotnet publish Shard.Cli/Shard.Cli.csproj -c Release -o /opt/shard
RUN cp -r Shard.Cli/std /opt/shard/std

# 2. Собираем сервис на Shard в --release (кэш std + rt ляжет в SHARD_HOME)
ARG APP_DIR=examples/hello-http
ARG BIN_NAME=hello_http
ENV SHARD_HOME=/opt/shard/cache

RUN dotnet /opt/shard/shard.dll build "${APP_DIR}" --release -o /out \
    && cp "/out/${BIN_NAME}" /out/service \
    && ls -lh /out/service

# --- Stage 2: Минимальный прод-образ (без shell, без .NET, без GCC) ---
FROM gcr.io/distroless/base-debian12:nonroot

COPY --from=builder /out/service /service

ENV PORT=8080
EXPOSE 8080

ENTRYPOINT ["/service"]