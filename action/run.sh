#!/usr/bin/env bash
# The script behind action.yml. Every input and event value arrives as an environment
# variable and is only ever used as quoted data. It must work with Bash 3.2 (macOS,
# where its tests also run) and with the Bash on GitHub's Ubuntu runners.
set -euo pipefail
# No tracing, whatever the environment asks for: it would print secrets.
set +x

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

# Hides a value in the job's log from here on. Never inside a stop-commands block.
mask() {
  printf '::add-mask::%s\n' "$(escape "$1")"
}

# A source for a message, without what can hold a secret: a query and user:password@.
shown() {
  local value=${1%%\?*}
  local scheme=
  if [[ $value == *://* ]]; then
    scheme=${value%%://*}://
    value=${value#*://}
  fi
  # Without a scheme, a ':' before the '@' tells user:password@ from a folder such as @scope.
  # Through the last '@', since a password may hold one or a '/'.
  if [[ -n $scheme || ${value%@*} == *:* ]]; then
    value=${value##*@}
  fi
  printf '%s' "$scheme$value"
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
  if [[ -n ${SQLBRANCH_SA_PASSWORD:-} ]]; then
    mask "$SQLBRANCH_SA_PASSWORD"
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
  if ! command -v jq >/dev/null 2>&1; then
    fail 3 "The program 'jq' was not found, and the action reads the tool's results with it. $needs"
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

# Tool text with the values of every secret the action was given replaced by ***. The
# quoted pattern keeps '*', '?' and '[' in a secret literal.
redact() {
  local text=$1 i j swap
  local token=${SQLBRANCH_AZURE_SAS_TOKEN:-}
  local secrets=("${SQLBRANCH_SA_PASSWORD:-}" "$token" "${token#\?}"
    "${SQLBRANCH_S3_ACCESS_KEY_ID:-}" "${SQLBRANCH_S3_SECRET_ACCESS_KEY:-}")

  # Longest first, so a secret that contains another is replaced whole.
  for ((i = 0; i < ${#secrets[@]}; i++)); do
    for ((j = i + 1; j < ${#secrets[@]}; j++)); do
      if ((${#secrets[j]} > ${#secrets[i]})); then
        swap=${secrets[i]}
        secrets[i]=${secrets[j]}
        secrets[j]=$swap
      fi
    done
    if [[ -n ${secrets[i]} ]]; then
      text=${text//"${secrets[i]}"/***}
    fi
  done
  printf '%s' "$text"
}

# Text from a program, which may quote a SQL script: the runner must not take a command from it.
print_tool_text() {
  local end="sqlbranch-$RANDOM$RANDOM$RANDOM"
  printf '::stop-commands::%s\n' "$end"
  printf '%s\n' "$(redact "$1")"
  printf '::%s::\n' "$end"
}

# The tool's warning lines, from the standard error of the last call.
show_warnings() {
  local line text=
  while IFS= read -r line || [[ -n $line ]]; do
    if [[ $line == warning:* ]]; then
      text+=$line$'\n'
    fi
  done <"$errors_file"
  if [[ -n $text ]]; then
    print_tool_text "${text%$'\n'}"
  fi
}

# json <jq filter> [jq options]: reads the last result. Nothing is printed if it is not JSON.
json() {
  local filter=$1
  shift
  printf '%s' "$result" | jq -r "$@" "$filter" 2>/dev/null
}

# A failed tool call: the stage, the tool's code and message, and the tool's exit code.
report_failure() {
  local stage=$1 status=$2 code message hint=
  code=$(json '.error.code // empty') || code=
  message=$(json '.error.message // empty') || message=
  if [[ -z $code ]]; then
    fail "$status" "The '$stage' step failed with exit code $status and no readable result."
  fi
  if [[ $code == host_disk_full || $code == pool_full ]]; then
    hint=" Set the input 'pool-size' to a size that fits."
  fi
  fail "$status" "$(redact "The '$stage' step failed: $code: $message")$hint"
}

# run_tool <stage> <arguments>: one sqlbranch call. Its result is left in 'result'.
run_tool() {
  local stage=$1 status=0 started=$SECONDS
  shift
  result=$("$sqlbranch" "$@" --format json 2>"$errors_file") || status=$?
  show_warnings
  if ((status != 0)); then
    report_failure "$stage" "$status"
  fi
  printf '%s: done in %ss\n' "$stage" "$((SECONDS - started))"
}

# Into its own folder per version, so that a second call in a job finds it.
install_tool() {
  local version=$INPUT_VERSION folder=$RUNNER_TEMP/sqlbranch/$INPUT_VERSION
  local output actual started=$SECONDS

  sqlbranch=$folder/sqlbranch
  if [[ ! -x $sqlbranch ]]; then
    if ! output=$(cd "$RUNNER_TEMP" && dotnet tool install SqlBranch --version "$version" \
      --tool-path "$folder" --configfile "${GITHUB_ACTION_PATH:?}/action/nuget.config" 2>&1); then
      print_tool_text "$output"
      fail 1 "SqlBranch $version could not be installed from nuget.org. It may not be published yet; the lines above say what dotnet reported."
    fi
    printf 'install: done in %ss\n' "$((SECONDS - started))"
  fi

  export PATH="$folder:$PATH"
  printf '%s\n' "$folder" >>"${GITHUB_PATH:?}"

  actual=$("$sqlbranch" --version 2>"$errors_file") || fail 1 "'sqlbranch --version' failed after the install of $version."
  if [[ $actual != "$version" ]]; then
    fail 1 "$(redact "The installed tool reports version '$actual', not $version.")"
  fi
}

# The pool and the engine. The settings the action was given go in the environment,
# where they win over the repository's .sqlbranch.yml.
init_engine() {
  local edition notice mode
  if [[ -n ${INPUT_POOL_SIZE:-} ]]; then
    export SQLBRANCH_POOL_SIZE=$INPUT_POOL_SIZE
  fi
  if [[ $INPUT_REQUIRE_THIN == true ]]; then
    export SQLBRANCH_REQUIRE_THIN=true
  fi

  run_tool init init

  edition=$(json '.engine.edition // empty') || edition=
  notice=$(json '.notice // empty') || notice=
  print_tool_text "SqlBranch engine edition: $edition"$'\n'"$notice"

  mode=$(json '.pool.cloneMode // empty') || mode=
  if [[ $INPUT_REQUIRE_THIN == true && $mode != thin ]]; then
    fail 3 "The input 'require-thin' is true and the pool's clone mode is not thin. The warning above gives the reason."
  fi
}

create_image() {
  local source
  if [[ -n ${INPUT_FROM_SCRIPTS:-} ]]; then
    run_tool "image build" image build "$INPUT_IMAGE_NAME" "--from-scripts=$INPUT_FROM_SCRIPTS"
  elif [[ -n ${INPUT_FROM_BAK:-} ]]; then
    run_tool "image build" image build "$INPUT_IMAGE_NAME" "--from-bak=$INPUT_FROM_BAK"
  else
    # An argument of its own, so a relative path gets './': it is never read as an option.
    source=$INPUT_FROM_ARCHIVE
    if ! is_url "$source" && [[ $source != /* ]]; then
      source=./$source
    fi
    run_tool "image import" image import "$source" --as "$INPUT_IMAGE_NAME"
  fi
}

# The branch, which must be online, and its connection string.
create_branch() {
  local state line status=0 code

  run_tool "branch create" branch create "$branch_name" --from "$INPUT_IMAGE_NAME"
  clone_mode=$(json '.branch.cloneMode // empty') || clone_mode=
  if [[ $clone_mode != thin && $clone_mode != copy ]]; then
    fail 1 "The 'branch create' step reported no clone mode."
  fi

  run_tool "branch list" branch list
  # $name is jq's variable, not the shell's.
  # shellcheck disable=SC2016
  state=$(json '.branches[] | select(.name == $name) | .state' --arg name "$branch_name") || state=
  if [[ $state != online ]]; then
    fail 1 "$(redact "Branch '$branch_name' is ${state:-not listed}, not online.")"
  fi

  # This result holds the password. Neither stream of this call is ever printed.
  result=$("$sqlbranch" branch conn "$branch_name" --format json 2>"$errors_file") || status=$?
  if ((status != 0)); then
    code=$(json '.error.code // empty') || code=
    if [[ ! $code =~ ^[a-z_]+$ ]]; then
      code="no readable result"
    fi
    fail "$status" "The 'branch conn' step failed with exit code $status: $code."
  fi
  while IFS= read -r line || [[ -n $line ]]; do
    if [[ $line == warning:* ]]; then
      fail 1 "Reading the connection string of branch '$branch_name' gave a warning, so it may not work. 'sqlbranch branch list' shows its state."
    fi
  done <"$errors_file"
  connection=$(json '.connectionString | strings') || connection=
  if [[ -z $connection ]]; then
    fail 1 "The 'branch conn' step gave no connection string."
  fi
  # Asked of jq, because $(...) above would drop a trailing line break.
  if [[ $(json '.connectionString | test("[\r\n]")') != false ]]; then
    fail 1 "The connection string holds a line break."
  fi
}

# Masks the string and the password in it. A given password is masked from the variable,
# since the string may quote it; a generated one is 32 letters and digits.
mask_connection() {
  local LC_ALL=C
  local password=${SQLBRANCH_SA_PASSWORD:-}
  local generated='(^|;)Password=([A-Za-z0-9]{32})(;|$)'
  if [[ -z $password ]]; then
    if [[ ! $connection =~ $generated ]]; then
      fail 1 "The password in the connection string cannot be found, so it cannot be masked. Set SQLBRANCH_SA_PASSWORD for the whole job if an earlier step set it."
    fi
    password=${BASH_REMATCH[2]}
  fi
  mask "$connection"
  mask "$password"
  # SqlClient quotes a value that holds both kinds of quote with '"' and doubles each '"'.
  if [[ $password == *\"* && $password == *\'* ]]; then
    mask "${password//\"/\"\"}"
  fi
}

# Only values the script made or checked, in one write.
write_outputs() {
  printf 'connection-string=%s\nclone-mode=%s\nbranch-name=%s\n' \
    "$connection" "$clone_mode" "$branch_name" >>"${GITHUB_OUTPUT:?}"
}

# The order is fixed and the first problem ends the step: event, inputs, runner, .NET,
# then the install and the run.
main() {
  local branch_name sqlbranch errors_file result clone_mode connection

  check_event
  # Relative paths start at the workspace.
  if [[ -n ${GITHUB_WORKSPACE:-} && -d $GITHUB_WORKSPACE ]]; then
    cd -- "$GITHUB_WORKSPACE"
  fi
  check_inputs
  check_runner
  check_dotnet

  errors_file=$RUNNER_TEMP/sqlbranch-stderr-$$
  trap 'rm -f "$RUNNER_TEMP/sqlbranch-stderr-$$"' EXIT
  install_tool
  init_engine
  create_image
  create_branch
  mask_connection
  if [[ $clone_mode == copy ]]; then
    printf '::warning::The clone mode is copy: every branch is a full copy of the image.\n'
  fi
  write_outputs
}

main
