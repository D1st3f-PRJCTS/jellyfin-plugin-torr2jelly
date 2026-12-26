# syntax=docker/dockerfile:1
# Test image of the engine (the plugin runs the plain binary; this is for the shadow run next to
# TorrServer). Static binary, no shell, runs as a non-root user.
FROM golang:1.27-alpine AS build
WORKDIR /src
COPY go.mod go.sum ./
RUN go mod download
COPY . .
ARG VERSION=0.1.0-dev
ARG COMMIT=unknown
RUN CGO_ENABLED=0 go build -trimpath \
      -ldflags "-s -w -X t2j-stream/internal/config.Version=${VERSION} -X t2j-stream/internal/api.Commit=${COMMIT}" \
      -o /out/t2j-stream ./cmd/t2j-stream \
 && mkdir -p /out/data /out/cache

FROM alpine:3.21 AS certs
RUN apk add --no-cache ca-certificates

FROM scratch
COPY --from=certs /etc/ssl/certs/ca-certificates.crt /etc/ssl/certs/ca-certificates.crt
COPY --from=build /out/t2j-stream /t2j-stream
COPY --from=build --chown=65532:65532 /out/data /data
COPY --from=build --chown=65532:65532 /out/cache /cache
USER 65532:65532
ENV T2J_HTTP_ADDR=:8090 \
    T2J_DATA_DIR=/data \
    T2J_CACHE_DIR=/cache
VOLUME ["/data", "/cache"]
EXPOSE 8090
ENTRYPOINT ["/t2j-stream"]
CMD ["serve"]
