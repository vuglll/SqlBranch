#!/usr/bin/env bash
# The script behind action.yml. Every input and event value arrives as an environment
# variable and is only ever used as quoted data. It must work with Bash 3.2 (macOS,
# where its tests also run) and with the Bash on GitHub's Ubuntu runners.
set -euo pipefail

# Text of an annotation, with the characters the runner reads as command data escaped.
escape() {
  local text=$1
  text=${text//\%/%25}
  text=${text//$'\r'/%0D}
  text=${text//$'\n'/%0A}
  printf '%s' "$text"
}

# fail <exit code> <message>: one error annotation, then stop.
fail() {
  printf '::error::%s\n' "$(escape "$2")"
  exit "$1"
}

# A source for a message, without what can hold a secret: a query and user:password@.
shown() {
  local value=${1%%\?*}
  local scheme=
  if [[ $value == *://* ]]; then
    scheme=${value%%://*}://
    value=${value#*://}
  fi
  # Through the last '@', since a password may hold one or a '/'.
  printf '%s' "$scheme${value##*@}"
}

check_event() {
  if [[ ${GITHUB_EVENT_NAME:-} == pull_request_target ]]; then
    fail 2 "This action does not run on pull_request_target, which gives text chosen by a pull request access to secrets. Use the pull_request event."
  fi
}

check_line_breaks() {
  local pair name value
  for pair in \
    from-scripts:INPUT_FROM_SCRIPTS \
    from-bak:INPUT_FROM_BAK \
    from-archive:INPUT_FROM_ARCHIVE \
    image-name:INPUT_IMAGE_NAME \
    branch-name:INPUT_BRANCH_NAME \
    require-thin:INPUT_REQUIRE_THIN \
    pool-size:INPUT_POOL_SIZE \
    version:INPUT_VERSION; do
    name=${pair%%:*}
    value=${pair#*:}
    value=${!value:-}
    if [[ $value == *$'\n'* || $value == *$'\r'* ]]; then
      fail 2 "The input '$name' holds a line break."
    fi
  done
}

is_url() {
  case $1 in
    [Hh][Tt][Tt][Pp][Ss]://* | [Ss]3://*) return 0 ;;
    *) return 1 ;;
  esac
}

check_source() {
  local count=0 value
  for value in "${INPUT_FROM_SCRIPTS:-}" "${INPUT_FROM_BAK:-}" "${INPUT_FROM_ARCHIVE:-}"; do
    if [[ -n $value ]]; then
      count=$((count + 1))
    fi
  done
  if ((count != 1)); then
    fail 2 "Give exactly one of the inputs 'from-scripts', 'from-bak' and 'from-archive'."
  fi

  value=${INPUT_FROM_SCRIPTS:-}
  if [[ -n $value ]]; then
    if is_url "$value" || [[ ! -d $value ]]; then
      fail 2 "The input 'from-scripts' must be a folder in the workspace, and '$(shown "$value")' is not one."
    fi
  fi

  value=${INPUT_FROM_BAK:-}
  if [[ -n $value ]] && ! is_url "$value" && [[ ! -f $value ]]; then
    fail 2 "The input 'from-bak' names a file that does not exist: '$(shown "$value")'."
  fi

  value=${INPUT_FROM_ARCHIVE:-}
  if [[ -n $value ]] && ! is_url "$value" && [[ ! -f $value ]]; then
    fail 2 "The input 'from-archive' names a file that does not exist: '$(shown "$value")'."
  fi
}

# check_name <input> <value> <image|branch>: the naming rules of the tool.
check_name() {
  local LC_ALL=C
  local input=$1 value=$2 kind=$3
  local pattern='^[a-z0-9][a-z0-9_-]{0,62}$'
  local rule="Names are 1 to 63 characters: lowercase letters, digits, hyphen and underscore, starting with a letter or digit."

  if [[ $value == sqlbranch_* ]]; then
    fail 2 "The input '$input' uses the prefix 'sqlbranch_', which SqlBranch keeps for itself."
  fi
  if [[ ! $value =~ $pattern ]]; then
    fail 2 "The input '$input' is not a valid name. $rule"
  fi
  if [[ $kind == branch ]]; then
    case $value in
      master | model | msdb | tempdb)
        fail 2 "The input '$input' is the name of a SQL Server system database."
        ;;
    esac
  fi
}

# Three numbers with an optional pre-release suffix, 0.2.2 or later, or 0.0.0-ci.
check_version() {
  local LC_ALL=C
  local value=${INPUT_VERSION:-}
  local number='(0|[1-9][0-9]{0,8})'
  local pattern="^$number\\.$number\\.$number(-[0-9A-Za-z-]+(\\.[0-9A-Za-z-]+)*)?\$"
  local message="The input 'version' must be one exact version, 0.2.2 or later, such as 0.2.2 or 0.3.0-rc.1."

  if [[ $value == 0.0.0-ci ]]; then
    return 0
  fi
  if [[ ! $value =~ $pattern ]]; then
    fail 2 "$message"
  fi

  local major=${BASH_REMATCH[1]} minor=${BASH_REMATCH[2]} patch=${BASH_REMATCH[3]} suffix=${BASH_REMATCH[4]}
  # A pre-release of 0.2.2 comes before 0.2.2.
  if ((major == 0 && (minor < 2 || (minor == 2 && patch < 2)))) ||
    { ((major == 0 && minor == 2 && patch == 2)) && [[ -n $suffix ]]; }; then
    fail 2 "$message"
  fi
}

check_inputs() {
  check_line_breaks
  check_source
  check_name image-name "${INPUT_IMAGE_NAME:-}" image

  branch_name=${INPUT_BRANCH_NAME:-}
  if [[ -z $branch_name ]]; then
    if [[ -n ${EVENT_PR_NUMBER:-} ]]; then
      branch_name=pr-$EVENT_PR_NUMBER
    else
      branch_name=run-${GITHUB_RUN_ID:-}
    fi
  fi
  check_name branch-name "$branch_name" branch

  case ${INPUT_REQUIRE_THIN:-} in
    true | false) ;;
    *) fail 2 "The input 'require-thin' must be true or false." ;;
  esac

  check_version

  # Never print the value. A line break would let it add lines to later commands.
  if [[ ${SQLBRANCH_SA_PASSWORD:-} == *$'\n'* || ${SQLBRANCH_SA_PASSWORD:-} == *$'\r'* ]]; then
    fail 2 "SQLBRANCH_SA_PASSWORD holds a line break."
  fi
}

# Best effort: it relies on what the runner and Docker report.
check_runner() {
  local needs="It needs a GitHub-hosted x64 Linux runner such as ubuntu-latest."
  local endpoint

  if [[ ${RUNNER_ENVIRONMENT:-} != github-hosted ]]; then
    fail 3 "This action does not support self-hosted runners (the runner reports '${RUNNER_ENVIRONMENT:-unknown}'). $needs On your own machine, use the sqlbranch commands described in docs/github-action.md of the SqlBranch repository."
  fi
  if [[ ${RUNNER_OS:-} != Linux ]]; then
    fail 3 "This action cannot run on ${RUNNER_OS:-an unknown system}. $needs"
  fi
  if [[ ${RUNNER_ARCH:-} != X64 ]]; then
    fail 3 "This action cannot run on the ${RUNNER_ARCH:-unknown} architecture. $needs"
  fi
  # ACTION_CONTAINER_MARKER exists for the tests.
  if [[ -e ${ACTION_CONTAINER_MARKER:-/.dockerenv} ]]; then
    fail 3 "This action cannot run in a container job: the engine listens on the runner's own 127.0.0.1. Remove 'container:' from the job. $needs"
  fi

  if ! endpoint=$(docker context inspect --format '{{.Endpoints.docker.Host}}' 2>/dev/null); then
    fail 3 "Docker is not available: 'docker context inspect' failed. $needs"
  fi
  if [[ $endpoint != unix://* ]]; then
    fail 3 "Docker must be local, and the current Docker endpoint is '$endpoint'. $needs"
  fi
  if ! docker version >/dev/null 2>&1; then
    fail 3 "Docker does not answer at '$endpoint'. $needs"
  fi
}

# Run from the folder the install uses, so that a global.json in the workspace has no say.
check_dotnet() {
  local advice="Add a step with actions/setup-dotnet and dotnet-version 10.0.x before this action."
  local sdk runtimes major line found=false

  if [[ -z ${RUNNER_TEMP:-} || ! -d $RUNNER_TEMP || ! -w $RUNNER_TEMP || ! -x $RUNNER_TEMP ]]; then
    fail 3 "RUNNER_TEMP is not set to a folder the action can write to. It needs a GitHub-hosted x64 Linux runner such as ubuntu-latest."
  fi
  if ! sdk=$(cd "$RUNNER_TEMP" && dotnet --version 2>/dev/null); then
    fail 3 "No .NET SDK was found. $advice"
  fi
  major=${sdk%%.*}
  if [[ ! $major =~ ^[0-9]+$ ]] || ((10#$major < 10)); then
    fail 3 "The .NET SDK must be version 10 or later. $advice"
  fi

  if ! runtimes=$(cd "$RUNNER_TEMP" && dotnet --list-runtimes 2>/dev/null); then
    runtimes=
  fi
  while IFS= read -r line; do
    if [[ $line == "Microsoft.NETCore.App 10.0."* ]]; then
      found=true
    fi
  done <<<"$runtimes"
  if [[ $found != true ]]; then
    fail 3 "The .NET 10 runtime was not found. $advice"
  fi
}

# The order is fixed and the first problem ends the step: event, inputs, runner, .NET.
main() {
  local branch_name

  check_event
  # Relative paths start at the workspace.
  if [[ -n ${GITHUB_WORKSPACE:-} && -d $GITHUB_WORKSPACE ]]; then
    cd -- "$GITHUB_WORKSPACE"
  fi
  check_inputs
  check_runner
  check_dotnet

  # Only values the script made or checked, in one write.
  printf 'branch-name=%s\n' "$branch_name" >>"${GITHUB_OUTPUT:?}"
}

main
