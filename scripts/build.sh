#!/bin/sh
# Builds the static release binaries into dist/ with SHA-256 sums:
#   t2j-stream_<os>_<arch>[.exe] for linux/amd64, linux/arm64, windows/amd64, darwin/amd64, darwin/arm64.
# Usage: scripts/build.sh [version]
set -eu
cd "$(dirname "$0")/.."
VERSION=${1:-$(git describe --tags --always --dirty 2>/dev/null || echo 0.1.0-dev)}
COMMIT=$(git rev-parse --short HEAD 2>/dev/null || echo unknown)
LDFLAGS="-s -w -X t2j-stream/internal/config.Version=${VERSION} -X t2j-stream/internal/api.Commit=${COMMIT}"
rm -rf dist && mkdir -p dist
for target in linux/amd64 linux/arm64 windows/amd64 darwin/amd64 darwin/arm64; do
	os=${target%/*}
	arch=${target#*/}
	out="dist/t2j-stream_${os}_${arch}"
	[ "$os" = windows ] && out="$out.exe"
	echo "building $out"
	CGO_ENABLED=0 GOOS=$os GOARCH=$arch go build -trimpath -ldflags "$LDFLAGS" -o "$out" ./cmd/t2j-stream
done
(cd dist && sha256sum t2j-stream_* > SHA256SUMS)
cat dist/SHA256SUMS
