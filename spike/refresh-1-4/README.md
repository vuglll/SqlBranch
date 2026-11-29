# Spike 1.4: scheduler checks for `add-image-refresh`

Probe scripts only, no product code. `stub-job.sh` stands in for the nightly
`sqlbranch image build ... --replace` command. `bin/sqlbranch` is a stub of the
tool (success, or a masking failure). `run-launchd.sh` and `run-cron.sh` run
the job under launchd and cron. Results and the "not verified" marks are in
`docs/research/2026-11-19-image-refresh-facts.md`.
