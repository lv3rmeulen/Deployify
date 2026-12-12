#!/usr/bin/env bash
# PR environments. preview deploys the pull request to an environment of its own (pr-<number>,
# extending PREVIEW_BASE); preview-cleanup destroys it, with its data, when the PR closes. The
# environment is added to deployify-state.json for this run only: each run starts from a fresh
# checkout, and the environment's state lives in the state backend under its own name.
# preview-expire, on a schedule, destroys the PR environments whose Ttl ran out since their last
# deploy (deployify env expire), with their data, for PRs that went quiet or whose cleanup never ran.
# shellcheck disable=SC2034,SC2154  # common_args, extra_args and DEPLOYIFY_ENV go through common.sh
set -euo pipefail

if [ "$MODE" = preview-expire ]; then
  # shellcheck source=common.sh
  source "$GITHUB_ACTION_PATH/action/common.sh"
  args=(--auto-approve --volumes)
  [ -n "${PROJECT_PATH:-}" ] && args+=(--project-path "$PROJECT_PATH")
  set +e
  log="${RUNNER_TEMP:-/tmp}/deployify-expire.log"
  deployify env expire "${args[@]}" "${extra_args[@]}" 2>&1 | tee "$log"
  code=${PIPESTATUS[0]}
  set -e
  {
    echo "### Deployify PR environments"
    echo
    if [ "$code" = 0 ]; then
      echo "Destroyed the environments whose Ttl ran out; see the job log for which."
    else
      echo "Some expired environments weren't destroyed (exit code $code); see the job log."
    fi
  } >> "$GITHUB_STEP_SUMMARY"
  echo "exit-code=$code" >> "$GITHUB_OUTPUT"
  exit "$code"
fi

base="${PREVIEW_BASE:-preview}"
env_name="${PREVIEW_ENV:-}"
if [ -z "$env_name" ]; then
  if [ -z "${PR_NUMBER:-}" ]; then
    echo "::error title=Deployify::$MODE needs a pull_request event, or the preview-env input."
    exit 1
  fi
  env_name="pr-$PR_NUMBER"
fi

DEPLOYIFY_ENV="$env_name"
# shellcheck source=common.sh
source "$GITHUB_ACTION_PATH/action/common.sh"

project_args=()
[ -n "${PROJECT_PATH:-}" ] && project_args+=(--project-path "$PROJECT_PATH")

# The environment extends the base; adding it again on a later push is fine.
if ! out=$(deployify env add "$env_name" --extends "$base" "${project_args[@]}" 2>&1); then
  if ! grep -q "already exists" <<< "$out"; then
    echo "$out"
    echo "::error title=Deployify::Couldn't add environment $env_name extending $base. Is '$base' an environment in deployify-state.json?"
    exit 1
  fi
fi

echo "preview-env=$env_name" >> "$GITHUB_OUTPUT"
log="${RUNNER_TEMP:-/tmp}/deployify-preview.log"

case "$MODE" in
  preview)
    args=("${common_args[@]}" --auto-approve)
    [ -n "${IMAGE_TAG:-}" ] && args+=(--image-tag "$IMAGE_TAG")
    set +e
    deployify ci "${args[@]}" "${extra_args[@]}" 2>&1 | tee "$log"
    code=${PIPESTATUS[0]}
    set -e

    # Targets that give services public addresses say so; Railway prints "<service> is public at <url>."
    url=$(grep -oE 'is public at https://[^ ]+' "$log" | head -n 1 | sed -E 's/^is public at //; s/\.$//' || true)
    {
      echo "exit-code=$code"
      echo "preview-url=$url"
    } >> "$GITHUB_OUTPUT"
    {
      echo "### Deployify preview"
      echo
      if [ "$code" = 0 ]; then
        echo "Deployed \`${GITHUB_SHA:0:7}\` to \`$env_name\`${url:+: $url}."
      else
        echo "Deploying \`${GITHUB_SHA:0:7}\` to \`$env_name\` failed (exit code $code); see the job log."
      fi
    } >> "$GITHUB_STEP_SUMMARY"
    exit "$code"
    ;;
  preview-cleanup)
    deployify destroy "${common_args[@]}" --auto-approve --volumes "${extra_args[@]}"
    {
      echo "### Deployify preview"
      echo
      echo "Removed \`$env_name\` and its data."
    } >> "$GITHUB_STEP_SUMMARY"
    echo "exit-code=0" >> "$GITHUB_OUTPUT"
    ;;
  *)
    echo "::error title=Deployify::preview.sh runs in preview or preview-cleanup mode, not '$MODE'."
    exit 1
    ;;
esac
