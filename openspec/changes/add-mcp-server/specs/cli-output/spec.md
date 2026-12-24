# Spec Delta

## MODIFIED Requirements

### Requirement: Text and JSON formats
Every command SHALL print human-readable text by default and SHALL print a single JSON document on standard output when `--format json` is given. The exception is `mcp` while it serves: its standard output carries protocol messages only.

#### Scenario: JSON output parses
- **WHEN** the user runs `sqlbranch branch list --format json`
- **THEN** standard output is one valid JSON document and nothing else

#### Scenario: Wrong option for the tool server
- **WHEN** the user runs `sqlbranch mcp --port 1 --format json`
- **THEN** the command exits with code 2 without serving, and standard output is one JSON document with `error.code` "usage_error"

### Requirement: Commands never prompt
No command SHALL wait for interactive input. A command that needs a decision MUST fail and name the flag that supplies it. Only `mcp` reads standard input, for protocol messages, and it never asks a person for input.

#### Scenario: Forced removal needs a flag
- **WHEN** the user runs `sqlbranch image rm shop` while branches use the image and standard input is not a terminal
- **THEN** the command exits with code 1 without waiting and names `--force`

#### Scenario: Tool server with empty input
- **WHEN** `sqlbranch mcp` starts with standard input that is already at its end
- **THEN** it exits with code 0 and standard output is empty
