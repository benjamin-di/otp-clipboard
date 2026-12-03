#!/bin/sh
# Optional macOS/POSIX SSE listener for the OTP relay.
# Reads the bearer token from OTP_RELAY_TOKEN or macOS Keychain
# (service: otp-clipboard-relay), copies 4-8 digit codes to pbcopy,
# shows a macOS notification, and clears the clipboard after 60s if unchanged.

set -eu

RELAY_URL="${OTP_RELAY_URL:-${1:-}}"
TOKEN="${OTP_RELAY_TOKEN:-}"
CLEAR_SECONDS="${OTP_RELAY_CLEAR_SECONDS:-60}"
KEYCHAIN_SERVICE="${OTP_RELAY_KEYCHAIN_SERVICE:-otp-clipboard-relay}"

if [ -z "$RELAY_URL" ]; then
    printf 'Usage: OTP_RELAY_URL=https://relay.example.com %s [url]\n' "$0" >&2
    exit 1
fi
RELAY_URL="${RELAY_URL%/}"

if [ -z "$TOKEN" ] && command -v security >/dev/null 2>&1; then
    TOKEN="$(security find-generic-password -s "$KEYCHAIN_SERVICE" -w 2>/dev/null || true)"
fi
if [ -z "$TOKEN" ]; then
    printf 'Error: set OTP_RELAY_TOKEN or store a generic password for service "%s" in Keychain.\n' "$KEYCHAIN_SERVICE" >&2
    exit 1
fi

copy_code() {
    code="$1"
    source_label="${2:-Relay}"
    printf '%s' "$code" | pbcopy
    if command -v osascript >/dev/null 2>&1; then
        osascript -e 'on run argv' \
            -e 'display notification "Copied OTP from " & item 1 of argv with title "OTP Clipboard"' \
            -e 'end run' "$source_label" >/dev/null 2>&1 || true
    fi
    if [ "$CLEAR_SECONDS" -gt 0 ] 2>/dev/null; then
        (
            sleep "$CLEAR_SECONDS"
            if [ "$(pbpaste 2>/dev/null || true)" = "$code" ]; then
                printf '' | pbcopy
            fi
        ) &
    fi
}

backoff=1
while :; do
    event=""
    code=""
    source_label=""
    curl -sS -N --max-time 0 --connect-timeout 15 --speed-time 45 --speed-limit 1 \
        -H "Authorization: Bearer $TOKEN" \
        -H "Accept: text/event-stream" \
        -H "Cache-Control: no-cache" \
        "$RELAY_URL/api/stream" 2>/dev/null | while IFS= read -r raw_line; do
        line="${raw_line%"$(printf '\r')"}"
        if [ -z "$line" ]; then
            if [ "$event" = "otp" ] && printf '%s' "$code" | grep -Eq '^[0-9]{4,8}$'; then
                copy_code "$code" "$source_label"
            fi
            event=""
            code=""
            source_label=""
            continue
        fi
        case "$line" in
            :*) ;;
            "event: "*) event="${line#event: }" ;;
            "event:"*)  event="${line#event:}" ;;
            "data: code="*)   code="${line#data: code=}" ;;
            "data:code="*)    code="${line#data:code=}" ;;
            "data: source="*) source_label="${line#data: source=}" ;;
            "data:source="*)  source_label="${line#data:source=}" ;;
        esac
    done || true

    sleep "$backoff"
    backoff=$((backoff * 2))
    if [ "$backoff" -gt 15 ]; then
        backoff=15
    fi
done
