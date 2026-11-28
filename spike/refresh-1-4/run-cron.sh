#!/bin/sh
# Spike 1.4 of add-image-refresh, cron half. Installs a temporary user crontab
# with four every-minute entries (default PATH, stub ok, stub fail, real tool
# with a usage error), waits for each to run, prints what the job recorded and
# the exit status the crontab line captured, and restores the previous crontab.
# On the maintainer's Mac on 2026-11-28 `crontab -` hung without installing
# anything (see docs/research/2026-11-19-image-refresh-facts.md), so this
# script has not completed there.
# Usage: run-cron.sh <work-dir> <directory of installed sqlbranch tool> <directory of dotnet>
set -u
here=$(cd "$(dirname "$0")" && pwd)
work=${1:?work dir}
tooldir=${2:?directory of the installed sqlbranch tool}
dotnetdir=${3:?directory of dotnet}
sentinel=SENTINEL-$(openssl rand -hex 8)
previous=$work/previous-crontab
crontab -l > "$previous" 2>/dev/null
for n in cron-default cron-ok cron-fail cron-real; do
  mkdir -p "$work/$n"
  ( umask 077; echo "SQLBRANCH_AZURE_SAS_TOKEN=$sentinel" > "$work/$n/secret.env" )
done
line() { # name mode path
  echo "* * * * * PATH=$3 $here/stub-job.sh $work/$1 $2 >>$work/$1/cron.out 2>&1; echo \"exit=\$?\" >> $work/$1/status"
}
{
  echo 'MAILTO=""'
  echo "* * * * * $here/stub-job.sh $work/cron-default ok >>$work/cron-default/cron.out 2>&1; echo \"exit=\$?\" >> $work/cron-default/status"
  line cron-ok ok "/usr/bin:/bin:$here/bin"
  line cron-fail fail "/usr/bin:/bin:$here/bin"
  line cron-real real "/usr/bin:/bin:$tooldir:$dotnetdir"
} | crontab -
sleep 130
for n in cron-default cron-ok cron-fail cron-real; do
  echo "== $n: $(cat "$work/$n/status" 2>/dev/null | tr '\n' ' ')"
  cat "$work/$n/job.log" 2>/dev/null
done
echo "sentinel in logs: $(grep -l "$sentinel" "$work"/cron-*/job.log "$work"/cron-*/cron.out 2>/dev/null | wc -l | tr -d ' ') files"
if [ -s "$previous" ]; then crontab "$previous"; else crontab -r; fi
