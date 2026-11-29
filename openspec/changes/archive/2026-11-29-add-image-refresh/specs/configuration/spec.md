## MODIFIED Requirements

### Requirement: Wait setting for running operations
The `publishWait` setting, environment variable `SQLBRANCH_PUBLISH_WAIT`, SHALL set one limit per wait phase, counted from that phase's start, for a command waiting for running image and branch operations before it exits 1 with `error.code` "catalog_busy". A value is a whole number followed by `m` (minutes) or `h` (hours). The default SHALL be `10m`.

#### Scenario: Wait set in the config file
- **WHEN** `.sqlbranch.yml` sets `publishWait: 30m`, the pool uses format 1, and a reset of `dev1` keeps running for 20 minutes after `sqlbranch pool upgrade --yes` starts (tested with a fake clock)
- **THEN** the upgrade waits and exits with code 0 after the reset finishes

#### Scenario: Environment beats the file
- **WHEN** `.sqlbranch.yml` sets `publishWait: 30m`, `SQLBRANCH_PUBLISH_WAIT=2m` is set, and a reset of `dev1` keeps running for 3 minutes after `sqlbranch pool upgrade --yes` starts (tested with a fake clock)
- **THEN** the upgrade exits with code 1 and `error.code` "catalog_busy" at the 2-minute mark


#### Scenario: Replacement gets a separate limit for each wait
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `publishWait` is `2m`, and a replacement of shop waits 90 seconds for prune, builds for 3 hours, then waits 90 seconds for a reset before publication (tested with a fake clock)
- **THEN** the replacement exits 0 and `image.version` names the new current version; neither wait uses time from the other wait or the build

#### Scenario: Publication phase reaches its own limit
- **WHEN** the clone mode is `copy`, the pool uses format 2, `publishWait` is `2m`, and a replacement of shop waits 90 seconds for prune, finishes its build, then meets a reset lasting 3 more minutes (tested with a fake clock)
- **THEN** the replacement exits 1 with `error.code` "catalog_busy" 2 minutes after the publication wait starts, and shop's current version is unchanged

