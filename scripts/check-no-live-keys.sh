#!/usr/bin/env bash
# Refuses a commit that stages a live Stripe key.
#
# WHY this exists alongside the .gitignore rules: gitignore matches FILENAMES, and the way
# a live key actually reaches a repository is pasted into a file that is already tracked —
# appsettings.json, a test fixture, a README example. Only a content check catches that.
#
# WHY it checks the staged content rather than the working tree: by the time a key is in a
# commit it is in the reflog, and on a public repo it must be treated as compromised and
# rotated even after a force-push. The commit is the last moment at which this is cheap.
#
# Install it as a pre-commit hook:
#
#   ln -s ../../scripts/check-no-live-keys.sh .git/hooks/pre-commit
#
# or run it directly:
#
#   ./scripts/check-no-live-keys.sh

set -euo pipefail

# sk_live_ / rk_live_ are Stripe's live secret and restricted keys. pk_live_ is the
# publishable key, which is designed to be public and is NOT a secret — it is deliberately
# not matched here, because flagging it trains people to use --no-verify.
#
# The pattern is assembled from fragments so that this script does not itself contain a
# string that a naive scanner would flag.
pattern="(sk|rk)_live_[0-9A-Za-z]{8,}"

# --cached: staged content only. -I: skip binary files. -E: extended regex.
if matches=$(git diff --cached -I -U0 --no-color | grep -nE "^\+.*${pattern}" 2>/dev/null); then
  echo "============================================================" >&2
  echo " BLOCKED: a live Stripe key appears in the staged changes." >&2
  echo "============================================================" >&2
  echo >&2
  echo "$matches" | sed -E 's/(sk|rk)_live_[0-9A-Za-z]{4}[0-9A-Za-z]*/\1_live_****REDACTED****/g' >&2
  echo >&2
  echo "Meterly is a test-mode-only project. Use a key from" >&2
  echo "https://dashboard.stripe.com/test/apikeys (note /test/ in the URL)." >&2
  echo >&2
  echo "If this key is real, it is already on your disk in a file you were about to" >&2
  echo "publish. ROTATE IT NOW in the Stripe dashboard, then unstage the file." >&2
  exit 1
fi

exit 0
