#!/usr/bin/env bash
# Build the spark_frost Windows DLLs from a macOS / Linux host using cargo-xwin.
#
# Usage:
#   ./scripts/build-native-windows.sh [path-to-spark-repo]
#
# When the path argument is omitted, the script clones the buildonspark/spark
# repository into a temporary directory.
#
# Output: copies the freshly built DLLs into
#   src/NSpark/runtimes/win-x64/native/spark_frost.dll
#   src/NSpark/runtimes/win-arm64/native/spark_frost.dll
#
# Prerequisites (one-time setup):
#   brew install llvm                                   # macOS only
#   cargo install cargo-xwin
#   rustup target add x86_64-pc-windows-msvc aarch64-pc-windows-msvc

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
SPARK_REPO="${1:-}"
SPARK_COMMIT="${SPARK_COMMIT:-467d3893d06d6d4c3c2d0c4ea83409ae9c6e9647}"
PATCH_FILE="${REPO_ROOT}/scripts/patches/spark-frost-adaptor-v2.patch"
KEEP_CLONE=true
TARGETS=(x86_64-pc-windows-msvc aarch64-pc-windows-msvc)

# Map Rust target triple -> NuGet RID. Implemented as a function to stay
# compatible with macOS-default Bash 3.2 (no associative arrays).
target_to_rid() {
    case "$1" in
        x86_64-pc-windows-msvc)  echo "win-x64" ;;
        aarch64-pc-windows-msvc) echo "win-arm64" ;;
        *) echo "unknown" ;;
    esac
}

log() { printf '\033[1;34m==>\033[0m %s\n' "$*"; }
err() { printf '\033[1;31merror:\033[0m %s\n' "$*" >&2; }

# --- Preflight checks -------------------------------------------------------

command -v cargo >/dev/null 2>&1 || { err "cargo not found — install Rust via rustup."; exit 1; }
command -v cargo-xwin >/dev/null 2>&1 || { err "cargo-xwin not found — run: cargo install cargo-xwin"; exit 1; }

for target in "${TARGETS[@]}"; do
    if ! rustup target list --installed | grep -q "^${target}$"; then
        err "Rust target '${target}' not installed. Run: rustup target add ${target}"
        exit 1
    fi
done

# --- Get the Spark source ---------------------------------------------------

if [[ -z "${SPARK_REPO}" ]]; then
    SPARK_REPO="$(mktemp -d -t spark-build-XXXXXX)"
    KEEP_CLONE=false
    log "Cloning buildonspark/spark at pinned commit ${SPARK_COMMIT} into ${SPARK_REPO}..."
    git init "${SPARK_REPO}"
    git -C "${SPARK_REPO}" remote add origin https://github.com/buildonspark/spark.git
    git -C "${SPARK_REPO}" config core.sparseCheckout true
    git -C "${SPARK_REPO}" sparse-checkout set signer protos
    git -C "${SPARK_REPO}" fetch --depth 1 --filter=blob:none origin "${SPARK_COMMIT}"
    git -C "${SPARK_REPO}" checkout FETCH_HEAD
else
    if [[ ! -d "${SPARK_REPO}/signer" ]]; then
        err "Expected ${SPARK_REPO}/signer to exist — this does not look like the buildonspark/spark repo."
        exit 1
    fi
    log "Using existing Spark checkout at ${SPARK_REPO}"
fi

if [[ -f "${PATCH_FILE}" ]]; then
    if git -C "${SPARK_REPO}" apply --check "${PATCH_FILE}" 2>/dev/null; then
        log "Applying $(basename "${PATCH_FILE}")..."
        git -C "${SPARK_REPO}" apply "${PATCH_FILE}"
    elif git -C "${SPARK_REPO}" apply --reverse --check "${PATCH_FILE}" 2>/dev/null; then
        log "Patch $(basename "${PATCH_FILE}") already applied."
    else
        err "Patch ${PATCH_FILE} does not apply cleanly to ${SPARK_REPO}."
        exit 1
    fi
fi

SIGNER_DIR="${SPARK_REPO}/signer"
if ! grep -q '"spark-frost-uniffi"' "${SIGNER_DIR}/Cargo.toml"; then
    sed -i.bak 's/# *"spark-frost-uniffi"/"spark-frost-uniffi"/' "${SIGNER_DIR}/Cargo.toml" && rm -f "${SIGNER_DIR}/Cargo.toml.bak"
fi

# --- Build each target ------------------------------------------------------

CARGO_HOME_RESOLVED="${CARGO_HOME:-$HOME/.cargo}"
RUSTUP_HOME_RESOLVED="${RUSTUP_HOME:-$HOME/.rustup}"
SPARK_DIR_REAL="$(cd "${SPARK_REPO}" && pwd -P)"
# rustc and clang/gcc match remap prefixes in reverse order (last match wins): broadest ($HOME) first, most specific last.
REMAP_RUSTFLAGS="--remap-path-prefix=${HOME}=/home/builder --remap-path-prefix=${CARGO_HOME_RESOLVED}=/cargo --remap-path-prefix=${RUSTUP_HOME_RESOLVED}=/rustup --remap-path-prefix=${SPARK_REPO}=/build/spark --remap-path-prefix=${SPARK_DIR_REAL}=/build/spark"
REMAP_CFLAGS="-ffile-prefix-map=${HOME}=/home/builder -ffile-prefix-map=${CARGO_HOME_RESOLVED}=/cargo -ffile-prefix-map=${SPARK_REPO}=/build/spark -ffile-prefix-map=${SPARK_DIR_REAL}=/build/spark"

for target in "${TARGETS[@]}"; do
    rid="$(target_to_rid "${target}")"
    log "Building spark-frost-uniffi for ${target} (-> ${rid})"
    (
        cd "${SIGNER_DIR}"
        CARGO_INCREMENTAL=0 \
        RUSTFLAGS="${RUSTFLAGS:+${RUSTFLAGS} }${REMAP_RUSTFLAGS}" \
        CFLAGS="${CFLAGS:+${CFLAGS} }${REMAP_CFLAGS}" \
        cargo xwin build --release -p spark-frost-uniffi --target "${target}"
    )

    artifact="${SIGNER_DIR}/target/${target}/release/spark_frost.dll"
    if [[ ! -f "${artifact}" ]]; then
        err "Build succeeded but ${artifact} is missing — check the workspace members list in signer/Cargo.toml."
        exit 1
    fi

    dest_dir="${REPO_ROOT}/src/NSpark/runtimes/${rid}/native"
    mkdir -p "${dest_dir}"
    cp "${artifact}" "${dest_dir}/spark_frost.dll"

    if strings "${dest_dir}/spark_frost.dll" | grep -E "(${HOME}|/Users/|antigravity|scratch/)" | head -n 1 | grep -q .; then
        err "Host or checkout paths leaked into ${dest_dir}/spark_frost.dll"
        strings "${dest_dir}/spark_frost.dll" | grep -E "(${HOME}|/Users/|antigravity|scratch/)" | head -n 10 >&2
        exit 1
    fi

    size=$(wc -c <"${dest_dir}/spark_frost.dll" | tr -d ' ')
    sha=$(shasum -a 256 "${dest_dir}/spark_frost.dll" | awk '{print $1}')
    log "  -> ${dest_dir}/spark_frost.dll (${size} bytes, sha256=${sha})"
done

# --- Cleanup ---------------------------------------------------------------

if [[ "${KEEP_CLONE}" == false ]]; then
    log "Removing temporary clone at ${SPARK_REPO}"
    rm -rf "${SPARK_REPO}"
fi

log "Done. Verify the DLLs work end-to-end:"
log "  dotnet test tests/NSpark.IntegrationTests/NSpark.IntegrationTests.csproj --framework net8.0"
log ""
log "Next step: Authenticode-sign the DLLs before shipping. See docs/native-build.md."
