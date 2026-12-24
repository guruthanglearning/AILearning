#!/bin/bash
# Tests for the health checks in deploy.sh (check_endpoint, json_database_ok).
# Run from anywhere:  bash tests/deploy/deploy_sh_tests.sh
# Needs curl and Python 3.7+ (for the stub server; set HEALTH_TEST_PYTHON to pick one).
# The jq fallback cases need jq; they're skipped without it unless REQUIRE_JQ=1 (CI),
# which makes a missing jq a failure. Exits 1 if any case fails.

# Nothing here reads standard input; closing it makes any accidental read end at once
# instead of hanging (e.g. under a CI runner or a background job)
exec < /dev/null

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$HERE/../.." && pwd)"

# The deployment-config test expects the default ports, so ignore any overrides
unset NANOGPT_GRAFANA_PORT NANOGPT_PROMETHEUS_PORT

# deploy.sh skips main when sourced; it turns on set -e, which the tests don't want
# shellcheck source=/dev/null
source "$ROOT/deploy.sh"
set +e

PASSED=0
FAILED=0
SKIPPED=0
pass() { PASSED=$((PASSED + 1)); printf '  ok    %s\n' "$1"; }
fail() { FAILED=$((FAILED + 1)); printf '  FAIL  %s\n        %s\n' "$1" "$2"; }
skip() { SKIPPED=$((SKIPPED + ${3:-1})); printf '  skip  %s (%s)\n' "$1" "$2"; }
is_count() { case "$1" in ''|*[!0-9]*) return 1 ;; esac; }


# A Python 3.7+ that really runs (on Windows "python3" can be the Microsoft Store stub;
# the stub server needs ThreadingHTTPServer, new in 3.7)
REAL_PY=""
for candidate in "$HEALTH_TEST_PYTHON" python3 python /d/Study/AILearning/shared_Environment/Scripts/python.exe; do
    [ -n "$candidate" ] || continue
    # A Windows path (e.g. from setup-python on a Windows runner) becomes a Git Bash path
    case "$candidate" in *\\*|?:*) command -v cygpath >/dev/null 2>&1 && candidate="$(cygpath -u "$candidate")" ;; esac
    if command -v "$candidate" >/dev/null 2>&1 && "$candidate" -c 'import sys; sys.exit(sys.version_info < (3, 7))' >/dev/null 2>&1; then
        REAL_PY="$(command -v "$candidate")"
        break
    fi
done
if [ -z "$REAL_PY" ]; then echo "No working Python 3.7+ found (set HEALTH_TEST_PYTHON)"; exit 1; fi
REAL_JQ="$(command -v jq 2>/dev/null)"

# Scratch space: every file and folder the tests create is recorded, and only those are
# removed at the end
WORK="$(mktemp -d)" || WORK=""
if [ -z "$WORK" ] || [ ! -d "$WORK" ]; then
    echo "Can't create a temporary directory" >&2
    exit 1
fi
CREATED_FILES=()
CREATED_DIRS=()
track_file() { CREATED_FILES+=("$1"); }
track_dir() { CREATED_DIRS+=("$1"); }

PORT_FILE="$WORK/port"; track_file "$PORT_FILE"
STUB_ERR="$WORK/stub.err"; track_file "$STUB_ERR"
"$REAL_PY" -u "$HERE/health_stub_server.py" > "$PORT_FILE" 2> "$STUB_ERR" &
STUB_PID=$!
HOLDER_PID=""
cleanup() {
    kill "$STUB_PID" 2>/dev/null
    wait "$STUB_PID" 2>/dev/null
    if [ -n "$HOLDER_PID" ]; then kill "$HOLDER_PID" 2>/dev/null; wait "$HOLDER_PID" 2>/dev/null; fi
    local f d
    for f in "${CREATED_FILES[@]}"; do rm -f -- "${f:?}"; done
    for d in "${CREATED_DIRS[@]}"; do rmdir -- "${d:?}" 2>/dev/null; done
    rmdir -- "${WORK:?}" 2>/dev/null
}
trap cleanup EXIT

# check_endpoint sleeps between attempts; log each call instead of waiting. A file, not
# an array: run_check calls check_endpoint in a $(...) subshell.
SLEEP_LOG="$WORK/sleeps"; track_file "$SLEEP_LOG"
sleep() { echo "$1" >> "$SLEEP_LOG"; }
PORT=""
for _ in $(seq 1 100); do
    PORT="$(head -n 1 "$PORT_FILE" 2>/dev/null | tr -d '\r')"
    case "$PORT" in ''|*[!0-9]*) PORT="" ;; *) break ;; esac
    command sleep 0.1
done
if [ -z "$PORT" ]; then echo "Stub server didn't start: $(cat "$STUB_ERR")"; exit 1; fi
BASE="http://127.0.0.1:$PORT"

# How many times the stub has answered a path with a given status, or "ERR" if the
# stats couldn't be read (callers must check with is_count, so a failed read is never
# taken for "0 requests"). Parsed in the shell: Git Bash would rewrite a "/path ..."
# argument into a Windows path for a native python.exe. The stub writes flat JSON
# ({"<path> <status>": n, ...}) with no commas inside keys.
served() {
    local stats code n
    stats="$(curl -q -s --max-time 5 -w '\n%{http_code}' "$BASE/__served")" || { echo ERR; return; }
    code="${stats##*$'\n'}"
    stats="${stats%$'\n'*}"
    case "$stats" in "{"*"}") ;; *) echo ERR; return ;; esac
    [ "$code" = "200" ] || { echo ERR; return; }
    # No entry means 0; an entry whose value isn't a plain count is an error, not 0
    n="$(printf '%s' "$stats" | tr ',{}' '\n\n\n' | grep -F "\"$1 $2\":")"
    if [ -z "$n" ]; then echo 0; return; fi
    n="${n#*\":}"
    n="$(printf '%s' "$n" | tr -d ' \t\r')"
    if is_count "$n"; then echo "$n"; else echo ERR; fi
}

# A directory of parser wrappers: each logs "<name>:probe" (json_database_ok's
# "-c 'import json'" check) or "<name>:parse" to <dir>.log, then runs the real program;
# "stub" makes a Windows-Store-style python that can't run anything. Sets
# BIN_DIR (not printed: a $(...) subshell would lose the cleanup records).
make_bin() {
    local dir="$WORK/$1" spec name target
    shift
    mkdir -p "$dir"; track_dir "$dir"; track_file "$dir.log"
    for spec in "$@"; do
        name="${spec%%=*}"
        target="${spec#*=}"
        {
            printf '#!/bin/sh\n'
            printf 'if [ "$1" = "-c" ] && [ "$2" = "import json" ]; then kind=probe; else kind=parse; fi\n'
            printf 'echo "%s:$kind" >> "%s.log"\n' "$name" "$dir"
            if [ "$target" = "stub" ]; then
                printf 'echo "Python was not found; run without arguments to install from the Microsoft Store" >&2\nexit 49\n'
            else
                printf 'exec "%s" "$@"\n' "$target"
            fi
        } > "$dir/$name"
        chmod +x "$dir/$name"
        track_file "$dir/$name"
    done
    BIN_DIR="$dir"
}

# Runs check_endpoint; sets RC and OUT (stdout+stderr, colours removed)
run_check() {
    : > "$SLEEP_LOG"
    OUT="$(check_endpoint "stub" "$1" "$2" "$3" 2>&1)"
    RC=$?
    OUT="$(printf '%s' "$OUT" | sed 's/\x1b\[[0-9;]*m//g')"
}

# expect_pass NAME PATH RULE EXPECTED
expect_pass() {
    local before after
    before="$(served "$2" 200)"
    run_check "$BASE$2" "$3" "$4"
    after="$(served "$2" 200)"
    if ! is_count "$before" || ! is_count "$after"; then fail "$1" "couldn't read the stub's stats"
    elif [ "$RC" -ne 0 ]; then fail "$1" "check failed: $OUT"
    elif [ "$after" -ne $((before + 1)) ]; then fail "$1" "$2 served 200 $((after - before)) times, expected 1"
    else pass "$1"; fi
}

# expect_fail NAME PATH RULE EXPECTED STATUS REASON (REASON is a fixed string from "last result")
expect_fail() {
    local before after
    before="$(served "$2" "$5")"
    run_check "$BASE$2" "$3" "$4"
    after="$(served "$2" "$5")"
    if ! is_count "$before" || ! is_count "$after"; then fail "$1" "couldn't read the stub's stats"
    elif [ "$RC" -eq 0 ]; then fail "$1" "check passed"
    elif ! printf '%s' "$OUT" | grep -qF "last result: $6"; then fail "$1" "reason isn't '$6': $OUT"
    elif [ "$after" -ne $((before + 12)) ]; then fail "$1" "$2 served $5 $((after - before)) times, expected 12"
    else pass "$1"; fi
}

echo "verify_deployment checks the right endpoints with the rules tested here"
# Run it with a recording check_endpoint (in a subshell, so the real one stays) and
# compare every call exactly
RECORD="$WORK/verify_calls"; track_file "$RECORD"
(
    check_endpoint() { printf '%s|%s|%s|%s\n' "$1" "$2" "$3" "$4" >> "$RECORD"; return 0; }
    verify_deployment >/dev/null 2>&1
)
verify_rc=$?
expected_calls='NanoGPT API|http://localhost:8080/health|exact|Healthy
NanoGPT Dashboard|http://localhost:5169/health|exact|Healthy
TorchSharp Inspector|http://localhost:8082/api/health|exact|Healthy
Grafana|http://localhost:3002/api/health|json_ok|
Prometheus|http://localhost:9091/-/ready|exact|Prometheus Server is Ready.'
actual_calls="$(cat "$RECORD" 2>/dev/null)"
if [ "$verify_rc" -eq 0 ] && [ "$actual_calls" = "$expected_calls" ]; then
    pass "all five checks, in order, with the expected URLs and rules"
else
    fail "all five checks, in order, with the expected URLs and rules" "rc=$verify_rc; got:"$'\n'"$actual_calls"
fi
(
    check_endpoint() { [ "$1" != "Grafana" ]; }
    verify_deployment >/dev/null 2>&1
)
if [ $? -eq 1 ]; then pass "one failing check makes verify_deployment exit 1"; else fail "one failing check makes verify_deployment exit 1" "exit wasn't 1"; fi

# HTTP cases parse Grafana JSON with the real Python, offered as python3
make_bin http "python3=$REAL_PY"
PATH="$BIN_DIR:$PATH"

echo "check_endpoint: exact rule"
expect_pass "body matches"                          /healthy             exact "Healthy"
expect_pass "leading/trailing whitespace trimmed"   /healthy-padded      exact "Healthy"
expect_pass "octet-stream body"                     /healthy-octet       exact "Healthy"
expect_fail "inner whitespace isn't trimmed"        /healthy-inner-space exact "Healthy" 200 "body isn't 'Healthy'"
expect_fail "case differs"                          /healthy-lower       exact "Healthy" 200 "body isn't 'Healthy'"
expect_fail "NUL inside the body"                   /healthy-nul         exact "Healthy" 200 "body contains NUL bytes"
expect_fail "NUL at the end of the body"            /healthy-nul-end     exact "Healthy" 200 "body contains NUL bytes"

echo "check_endpoint: status codes, redirects, connection errors"
expect_fail "HTTP 202 (a 2xx that isn't 200)"       /accepted            exact "Healthy" 202 "HTTP 202"
expect_fail "HTTP 500 with a matching body"         /server-error        exact "Healthy" 500 "HTTP 500"
expect_fail "HTTP 404"                              /missing             exact "Healthy" 404 "HTTP 404"

redirect_case() {
    local name=$1 before_r before_t after_r after_t
    before_r="$(served /redirect 302)"; before_t="$(served /redirect-target 200)"
    run_check "$BASE/redirect" exact "Healthy"
    after_r="$(served /redirect 302)"; after_t="$(served /redirect-target 200)"
    if ! is_count "$before_r" || ! is_count "$before_t" || ! is_count "$after_r" || ! is_count "$after_t"; then
        fail "$name" "couldn't read the stub's stats"
    elif [ "$RC" -eq 0 ]; then fail "$name" "check passed"
    elif ! printf '%s' "$OUT" | grep -qF "last result: HTTP 302"; then fail "$name" "reason isn't 'HTTP 302': $OUT"
    elif [ "$after_r" -ne $((before_r + 12)) ]; then fail "$name" "/redirect served 302 $((after_r - before_r)) times, expected 12"
    elif [ "$after_t" -ne "$before_t" ]; then fail "$name" "redirect target was requested $((after_t - before_t)) times"
    else pass "$name"; fi
}
redirect_case "redirect isn't followed"

# A .curlrc with "location" turns on redirect-following for plain curl calls;
# check_endpoint's "curl -q" must ignore it
CURL_HOME_DIR="$WORK/home"
mkdir -p "$CURL_HOME_DIR"; track_dir "$CURL_HOME_DIR"
printf 'location\n' > "$CURL_HOME_DIR/.curlrc"; track_file "$CURL_HOME_DIR/.curlrc"
cp "$CURL_HOME_DIR/.curlrc" "$CURL_HOME_DIR/_curlrc"; track_file "$CURL_HOME_DIR/_curlrc"
SAVED_HOME="$HOME"; SAVED_CURL_HOME="${CURL_HOME-}"
export HOME="$CURL_HOME_DIR" CURL_HOME="$CURL_HOME_DIR"
plain_code="$(curl -s -o /dev/null -w '%{http_code}' --max-time 5 "$BASE/redirect")"
if [ "$plain_code" = "200" ]; then
    pass ".curlrc is live: plain curl follows the redirect (got 200)"
    redirect_case "redirect isn't followed even with a .curlrc that says 'location'"
else
    fail ".curlrc is live: plain curl follows the redirect" "plain curl got $plain_code, so this curl doesn't read the test .curlrc"
fi
export HOME="$SAVED_HOME"
if [ -n "$SAVED_CURL_HOME" ]; then export CURL_HOME="$SAVED_CURL_HOME"; else unset CURL_HOME; fi

# A port that refuses connections: Python binds a socket without listening and keeps it
# open while we connect, so no other process can take the port meanwhile
REFUSED_PORT_FILE="$WORK/refused"; track_file "$REFUSED_PORT_FILE"
# The holder runs until cleanup kills it (it exits by itself only after an hour)
"$REAL_PY" -c 'import socket,sys,time
s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1], flush=True); time.sleep(3600)' > "$REFUSED_PORT_FILE" &
HOLDER_PID=$!
REFUSED_PORT=""
for _ in $(seq 1 50); do
    REFUSED_PORT="$(head -n 1 "$REFUSED_PORT_FILE" 2>/dev/null | tr -d '\r')"
    is_count "$REFUSED_PORT" && break
    REFUSED_PORT=""
    command sleep 0.1
done
if ! is_count "$REFUSED_PORT" || ! kill -0 "$HOLDER_PID" 2>/dev/null; then
    RC=0; OUT="the port holder didn't start"
else
    run_check "http://127.0.0.1:$REFUSED_PORT/health" exact "Healthy"
    kill -0 "$HOLDER_PID" 2>/dev/null || { RC=0; OUT="the port holder exited during the check"; }
fi
kill "$HOLDER_PID" 2>/dev/null; wait "$HOLDER_PID" 2>/dev/null; HOLDER_PID=""
if [ "$OUT" = "the port holder didn't start" ] || [ "$OUT" = "the port holder exited during the check" ]; then fail "refused connection" "$OUT"
elif [ "$RC" -eq 0 ]; then fail "refused connection" "check passed"
elif printf '%s' "$OUT" | grep -qiE "last result: .*(connect|refused)"; then pass "refused connection"
else fail "refused connection" "reason doesn't mention the connection: $OUT"; fi

echo "check_endpoint: retries"
before="$(served /retry-count 200)"
run_check "$BASE/retry-count" exact "Healthy"
after="$(served /retry-count 200)"
sleeps="$(wc -l < "$SLEEP_LOG" | tr -d ' ')"
if is_count "$before" && is_count "$after" && [ "$RC" -ne 0 ] && [ "$after" -eq $((before + 12)) ] &&
   [ "$sleeps" -eq 11 ] && [ "$(sort -u "$SLEEP_LOG")" = "5" ] &&
   printf '%s' "$OUT" | grep -qF "last result: body isn't 'Healthy'"; then
    pass "12 attempts, 11 sleeps of 5 s"
else
    fail "12 attempts, 11 sleeps of 5 s" "rc=$RC before=$before after=$after sleeps=$sleeps ($(tr '\n' ' ' < "$SLEEP_LOG")) out=$OUT"
fi

echo "check_endpoint: Grafana json_ok rule"
expect_pass "database ok"                 /grafana-ok           json_ok ""
expect_pass "multiline JSON"              /grafana-ok-multiline json_ok ""
expect_pass "octet-stream body"           /grafana-octet        json_ok ""
for route in grafana-failing grafana-nested grafana-nested-only grafana-array grafana-trailing \
             grafana-two-objects grafana-key-case grafana-value-case grafana-non-string grafana-nul grafana-text; do
    expect_fail "rejects /$route" "/$route" json_ok "" 200 'not a JSON object with "database": "ok"'
done

echo "check_endpoint: Prometheus readiness text"
expect_pass "ready"                       /prom-ready           exact "Prometheus Server is Ready."
expect_fail "not ready"                   /prom-not-ready       exact "Prometheus Server is Ready." 200 "body isn't 'Prometheus Server is Ready.'"
expect_fail "ready text with a prefix"    /prom-ready-prefixed  exact "Prometheus Server is Ready." 200 "body isn't 'Prometheus Server is Ready.'"

echo "json_database_ok: parser fallback"
GOOD_BODIES=('{"database": "ok"}' $'{\n "database":\n  "ok"}')
BAD_BODIES=('{"database": "error", "nested": {"database": "ok"}}' '[{"database": "ok"}]' '{"database": "ok"} garbage'
            '{"database": "ok"}{"database": "ok"}' '{"Database": "ok"}' '{"database": "o\u0000k"}' '{"database": ["ok"]}' 'ok')

# parser_case NAME DIR EXPECTED_PARSER: every body must be judged right, the expected
# parser must have parsed every one, and no other program may have parsed anything
# (probes are allowed: that's how a Store stub is detected)
parser_case() {
    local name=$1 dir=$2 want=$3 body bad="" used parses others
    : > "$dir.log"
    for body in "${GOOD_BODIES[@]}"; do PATH="$dir" json_database_ok "$body" >/dev/null 2>&1 || bad="$bad accepted-fail:[$body]"; done
    for body in "${BAD_BODIES[@]}"; do PATH="$dir" json_database_ok "$body" >/dev/null 2>&1 && bad="$bad rejected-pass:[$body]"; done
    used="$(sort "$dir.log" | uniq -c | tr -s ' \n' ' ')"
    parses="$(grep -cx "$want:parse" "$dir.log")"
    others="$(grep ':parse$' "$dir.log" | grep -vx "$want:parse" | sort -u | tr '\n' ' ')"
    total=$(( ${#GOOD_BODIES[@]} + ${#BAD_BODIES[@]} ))
    if [ -n "$bad" ]; then fail "$name" "wrong verdicts:$bad"
    elif [ "$parses" -ne "$total" ]; then fail "$name" "$want parsed $parses of $total bodies (log: $used)"
    elif [ -n "$others" ]; then fail "$name" "other parsers ran: $others(log: $used)"
    else pass "$name (log: $used)"; fi
}

# jq is offered alongside Python when available, so preferring jq would be caught
JQ_SPEC=(); [ -n "$REAL_JQ" ] && JQ_SPEC=("jq=$REAL_JQ")
make_bin p3 "python3=$REAL_PY" "python=$REAL_PY" "${JQ_SPEC[@]}"
parser_case "python3 works: uses python3${REAL_JQ:+ (jq also present)}" "$BIN_DIR" python3
make_bin p2 "python3=stub" "python=$REAL_PY" "${JQ_SPEC[@]}"
parser_case "python3 is a Store stub: falls back to python${REAL_JQ:+ (jq also present)}" "$BIN_DIR" python
if [ -n "$REAL_JQ" ]; then
    make_bin jq1 "python3=stub" "jq=$REAL_JQ"
    parser_case "no working python: falls back to jq" "$BIN_DIR" jq
    make_bin jq2 "python3=stub" "python=stub" "jq=$REAL_JQ"
    parser_case "python3 and python both stubs: uses jq" "$BIN_DIR" jq
elif [ "${REQUIRE_JQ:-0}" = "1" ]; then
    fail "jq fallback" "jq isn't installed and REQUIRE_JQ=1"
else
    skip "jq fallback (2 cases)" "jq isn't installed" 2
fi
make_bin none "python3=stub"
msg="$(PATH="$BIN_DIR" json_database_ok '{"database": "ok"}' 2>&1)"; rc=$?
if [ "$rc" -ne 0 ] && printf '%s' "$msg" | grep -qF "needs python3, python or jq"; then
    pass "no parser at all: fails and says what to install"
else
    fail "no parser at all: fails and says what to install" "rc=$rc output=$msg"
fi

echo
echo "Passed: $PASSED  Failed: $FAILED  Skipped: $SKIPPED"
[ "$FAILED" -eq 0 ]
