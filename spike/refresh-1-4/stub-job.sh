#!/bin/sh
# Stub nightly job for spike 1.4 of add-image-refresh. It stands in for the
# nightly command (sqlbranch image build shop --replace --from-bak URL --post-script mask.sql)
# and records what the scheduler gave it: user, working directory, PATH, whether
# the tool is found, whether the secret reached it (length only, never the value).
# Usage: stub-job.sh <state-dir> <ok|fail|real>
# ok and fail call a stub sqlbranch from the PATH. real calls the installed tool
# with an invalid image name, which exits 2 before any Docker call.
# The state dir may hold secret.env (mode 600), which the job sources.
state=$1
mode=$2
log=$state/job.log
{
  echo "start $(date -u +%FT%TZ) mode=$mode"
  echo "user=$(id -un) uid=$(id -u)"
  echo "cwd=$(pwd)"
  echo "PATH=$PATH"
  echo "sqlbranch=$(command -v sqlbranch || echo not-found)"
  echo "dotnet=$(command -v dotnet || echo not-found)"
  if [ -f "$state/secret.env" ]; then . "$state/secret.env"; fi
  echo "secret_in_env=$([ -n "${SQLBRANCH_AZURE_SAS_TOKEN:-}" ] && echo "yes (length ${#SQLBRANCH_AZURE_SAS_TOKEN})" || echo no)"
  echo "argv of this job: $(ps -ww -o args= -p $$)"
} >>"$log" 2>&1
export SQLBRANCH_AZURE_SAS_TOKEN
export SPIKE_MODE=$mode
url="https://account.blob.core.windows.net/backups/shop.bak"
if [ "$mode" = real ]; then
  sqlbranch --version >>"$log" 2>&1
  sqlbranch image build "Bad Name" --from-bak "$url" >>"$log" 2>&1
else
  sqlbranch image build shop --replace --from-bak "$url" --post-script mask.sql >>"$log" 2>&1
fi
code=$?
echo "tool exit=$code" >>"$log"
exit $code
