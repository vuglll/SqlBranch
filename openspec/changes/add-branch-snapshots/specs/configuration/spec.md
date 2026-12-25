## MODIFIED Requirements

### Requirement: Default image
When `defaultImage` is set, `sqlbranch branch create <name>` without `--from` and `--from-branch` SHALL use that image.

#### Scenario: Default image used
- **WHEN** `defaultImage: shop` is set and the user runs `sqlbranch branch create dev1`
- **THEN** the command exits with code 0 and branch `dev1` is created from image `shop`

#### Scenario: Default image not used for a copy of a branch
- **WHEN** `defaultImage: crm` is set, branch `dev1` was created from image `shop`, and the user runs `sqlbranch branch create dev2 --from-branch dev1 --format json`
- **THEN** the command exits with code 0 and `branch.image` is "shop"

### Requirement: An image must be named
When `defaultImage` is not set, `sqlbranch branch create <name>` without `--from` and `--from-branch` MUST exit with code 2 and name the `--from` flag.

#### Scenario: No image given
- **WHEN** no `defaultImage` is set and the user runs `sqlbranch branch create dev1`
- **THEN** the command exits with code 2 and names `--from`
