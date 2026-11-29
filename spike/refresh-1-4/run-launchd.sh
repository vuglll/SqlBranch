#!/bin/sh
# Spike 1.4 of add-image-refresh, launchd half. Installs four throwaway
# LaunchAgents (default PATH, stub ok, stub fail, real tool with a usage error),
# starts each once, prints what the job recorded and launchd's last exit code,
# checks the sentinel secret is in no log, and removes the agents.
# Usage: run-launchd.sh <work-dir> <path-of-installed-sqlbranch-dir> <dotnet-dir>
set -u
here=$(cd "$(dirname "$0")" && pwd)
work=${1:?work dir}
tooldir=${2:?directory of the installed sqlbranch tool}
dotnetdir=${3:?directory of dotnet}
uid=$(id -u)
sentinel=SENTINEL-$(openssl rand -hex 8)
mkdir -p "$work"
mk() {
  name=$1; mode=$2; jobpath=$3
  mkdir -p "$work/$name"
  cat > "$work/$name.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>Label</key><string>com.sqlbranch.spike.$name</string>
<key>ProgramArguments</key><array><string>$here/stub-job.sh</string><string>$work/$name</string><string>$mode</string></array>
<key>WorkingDirectory</key><string>$work/$name</string>
<key>EnvironmentVariables</key><dict><key>PATH</key><string>$jobpath</string><key>SQLBRANCH_AZURE_SAS_TOKEN</key><string>$sentinel</string></dict>
<key>StandardOutPath</key><string>$work/$name/launchd.out</string>
<key>StandardErrorPath</key><string>$work/$name/launchd.err</string>
<key>RunAtLoad</key><false/>
</dict></plist>
EOF
  plutil -lint "$work/$name.plist" >/dev/null
  launchctl bootstrap "gui/$uid" "$work/$name.plist"
  launchctl kickstart "gui/$uid/com.sqlbranch.spike.$name"
}
mk launchd-default ok /usr/bin:/bin
mk launchd-ok ok "/usr/bin:/bin:$here/bin"
mk launchd-fail fail "/usr/bin:/bin:$here/bin"
mk launchd-real real "/usr/bin:/bin:$tooldir:$dotnetdir"
sleep 10
for n in launchd-default launchd-ok launchd-fail launchd-real; do
  echo "== $n: $(launchctl print "gui/$uid/com.sqlbranch.spike.$n" | grep 'last exit code')"
  cat "$work/$n/job.log"
done
echo "sentinel in job logs and launchd stdout/stderr: $(grep -l "$sentinel" "$work"/launchd-*/job.log "$work"/launchd-*/launchd.out "$work"/launchd-*/launchd.err 2>/dev/null | wc -l | tr -d ' ') files"
echo "sentinel in the plists: $(grep -l "$sentinel" "$work"/*.plist | wc -l | tr -d ' ') files; in launchctl print: $(launchctl print "gui/$uid/com.sqlbranch.spike.launchd-ok" | grep -c "$sentinel") line(s)"
for n in launchd-default launchd-ok launchd-fail launchd-real; do
  launchctl bootout "gui/$uid/com.sqlbranch.spike.$n"
done
