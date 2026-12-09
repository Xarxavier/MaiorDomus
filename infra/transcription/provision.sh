#!/usr/bin/env bash
# Provisions the Maiordomus transcription service (infra/transcription) on a Linux host. The only step that needs the
# network: afterwards the service runs offline (HF_HUB_OFFLINE=1, local_files_only).
#
# Run as root from this directory, after generating requirements.txt (see requirements.in):
#   sudo ./provision.sh
# Re-run to upgrade the dependencies or the script; the model is downloaded again only when missing or changed.
#
# What it does:
#   * creates the system user the service runs as (no home, no shell), if missing;
#   * installs transcribe_service.py and a fresh virtual environment, from the hashed lock only (--require-hashes,
#     wheels only: no package code runs at install time);
#   * downloads the faster-whisper "small" model pinned to a Hugging Face commit and checks model.bin's SHA-256;
#   * makes everything root-owned: the service user can read the model and run the code, but change nothing;
#   * creates the shared token file the service reads, if missing (the server needs the same value).
#
# Settings (environment variables): PREFIX, SERVICE_USER, PYTHON, TOKEN_FILE, MODEL_REVISION and MODEL_SHA256 (only
# together, to move to another commit of the model repository).
set -euo pipefail

PREFIX="${PREFIX:-/opt/maiordomus-transcription}"
SERVICE_USER="${SERVICE_USER:-maiordomus-stt}"
PYTHON="${PYTHON:-python3}"
TOKEN_FILE="${TOKEN_FILE:-/etc/maiordomus/transcription.env}"
MODEL_REPO="Systran/faster-whisper-small"
# The repository's current commit (2023-11-23), the one faster-whisper 1.2.1 downloads for "small".
MODEL_REVISION="${MODEL_REVISION:-536b0662742c02347bc0e980a01041f333bce120}"
MODEL_SHA256="${MODEL_SHA256:-3e305921506d8872816023e4c273e75d2419fb89b24da97b4fe7bce14170d671}"
MODEL_DIR="$PREFIX/models/faster-whisper-small"
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

fail() {
    echo "provision: $*" >&2
    exit 1
}

[ "$(id -u)" -eq 0 ] || fail "run as root."
grep -q -- '--hash=sha256:' "$HERE/requirements.txt" \
    || fail "requirements.txt holds no hashes yet: generate it on this host first (see requirements.in)."

if ! id -u "$SERVICE_USER" >/dev/null 2>&1; then
    useradd --system --no-create-home --home-dir /nonexistent --shell /usr/sbin/nologin "$SERVICE_USER"
fi

umask 022
install -d -o root -g root -m 0755 "$PREFIX"
install -o root -g root -m 0644 "$HERE/transcribe_service.py" "$PREFIX/transcribe_service.py"

echo "Installing the virtual environment from the hashed lock..."
rm -rf "$PREFIX/venv"
"$PYTHON" -m venv "$PREFIX/venv"
"$PREFIX/venv/bin/python" -m pip install --no-cache-dir --disable-pip-version-check --require-hashes --only-binary=:all: \
    -r "$HERE/requirements.txt"

model_ok() {
    [ -f "$MODEL_DIR/model.bin" ] && echo "$MODEL_SHA256  $MODEL_DIR/model.bin" | sha256sum --check --status -
}

if model_ok && [ "$(cat "$MODEL_DIR/.revision" 2>/dev/null)" = "$MODEL_REVISION" ]; then
    echo "Model already provisioned at revision $MODEL_REVISION."
else
    echo "Downloading $MODEL_REPO at revision $MODEL_REVISION..."
    work="$(mktemp -d)"
    trap 'rm -rf "$work"' EXIT
    HF_HOME="$work/hf" "$PREFIX/venv/bin/python" -I - "$MODEL_REPO" "$MODEL_REVISION" "$work/model" <<'PY'
import sys

from huggingface_hub import snapshot_download

repo, revision, target = sys.argv[1:4]
snapshot_download(
    repo_id=repo,
    revision=revision,
    local_dir=target,
    # The files faster-whisper loads; nothing else from the repository.
    allow_patterns=["config.json", "preprocessor_config.json", "model.bin", "tokenizer.json", "vocabulary.*"],
)
PY
    echo "$MODEL_SHA256  $work/model/model.bin" | sha256sum --check --status - \
        || fail "model.bin does not match the pinned SHA-256; not installed."
    rm -rf "$work/model/.cache"
    echo "$MODEL_REVISION" > "$work/model/.revision"
    install -d -o root -g root -m 0755 "$PREFIX/models"
    rm -rf "$MODEL_DIR"
    mv "$work/model" "$MODEL_DIR"
fi

# Root owns everything; the service user only reads (group) the model and runs the code.
chown -R root:root "$PREFIX"
chmod -R go-w "$PREFIX"
chown -R root:"$SERVICE_USER" "$PREFIX/models"
find "$PREFIX/models" -type d -exec chmod 0750 {} +
find "$PREFIX/models" -type f -exec chmod 0640 {} +

if [ ! -f "$TOKEN_FILE" ]; then
    install -d -o root -g root -m 0755 "$(dirname "$TOKEN_FILE")"
    (umask 077 && printf 'TRANSCRIPTION_TOKEN=%s\n' "$("$PREFIX/venv/bin/python" -I -c 'import secrets; print(secrets.token_hex(32))')" > "$TOKEN_FILE")
    echo "Created $TOKEN_FILE (root, mode 600). Copy its TRANSCRIPTION_TOKEN line into the server's environment file."
fi

echo "Done. Install maiordomus-transcription.service.example as /etc/systemd/system/maiordomus-transcription.service,"
echo "then: systemctl daemon-reload && systemctl enable --now maiordomus-transcription"
