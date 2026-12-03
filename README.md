# AIM - AI-powered Git Commit Message Generator

> **A**utomatically **G**enerate **C**ommit **M**essages using **AI**

AIM is a command-line tool that leverages AI to generate meaningful, semantic commit messages based on your Git changes. Say goodbye to generic "update files" commits and hello to clear, professional commit history.

`aim review` uses the same OpenAI-compatible setup to comment on a diff: staged changes by default, a commit range when you pass refs, or the current branch against the default branch with `--branch`. `aim describe` and `aim explain` read that same diff. `aim ask` answers a question about the repository. `aim apply` writes `suggestion_code` from a review into the worktree.

## ✨ Features

- 🤖 **AI-Powered**: Uses OpenAI-compatible APIs to analyze your git diff and generate contextual commit messages
- ⚡ **Fast & Efficient**: Built with .NET 11 AOT compilation for blazing-fast performance
- 🎯 **Semantic Commits**: Follows best practices with imperative mood and proper structure
- ⚙️ **Configurable**: Customize model, endpoint, message length, and behavior
- 🔄 **Auto-commit**: Optional automatic commit after message generation
- 📝 **Amend Support**: Generate messages for amending previous commits
- 🔍 **Diff review**: `aim review` prints line comments for staged changes, a triple-dot range, the current branch against the default branch, or one commit. Large diffs are split into directory groups and reviewed together
- 🛠️ **Review agent**: `aim review` reads files, searches the repo, and prints a short status before it answers. On by default. `--no-agent` turns it off
- ✍️ **Describe**: `aim describe` writes a pull request description, changelog entry, or release notes from the same diff `aim review` reads
- 💬 **Explain**: `aim explain` says what changed and why. It is not a review
- 🧩 **Apply**: `aim apply` previews `suggestion_code` and writes it after you confirm, or with `--yes`. It does not push
- ❓ **Ask**: `aim ask` answers a question about the repo with the same file, search, and skill tools as review
- 🪝 **Commit hook**: `aim hook install` fills an empty commit message. It skips when you already passed one
- 🔎 **Code search**: `aim search` runs [ngrep](https://github.com/huiyuanai709/ngrep) in-process, including its SIMD scanners and `.ngrep/index`
- 🎨 **Clean Output**: Beautiful, readable console output

## 🚀 Quick Start

### Installation

```bash
# Clone the repository
git clone https://github.com/yourusername/aim.git
cd aim

# Build the project
dotnet build

# Publish as native AOT (optional, for optimal performance)
dotnet publish -c Release
```

### First-Time Setup

1. Configure your OpenAI API key:
```bash
aim config --set apikey=YOUR_API_KEY
```

2. (Optional) Set a custom API endpoint:
```bash
aim config --set apiendpoint=https://api.openai.com/v1
```

3. (Optional) Choose your preferred model:
```bash
aim config --set model=gpt-4
```

### Basic Usage

```bash
# Stage your changes
git add .

# Generate and preview commit message
aim commit

# Or stage all changes and commit in one go
aim commit --all

# Auto-commit without manual confirmation
aim config --set autocommit=true
aim commit
```

## 📖 Commands

### `aim commit`

Generate AI-powered commit messages for staged changes.

**Options:**
- `-a, --all`: Stage all changes (`git add .`) before generating message
- `--amend`: Generate message for amending the last commit
- `-v, --verbose`: Print the raw AI API response on stderr. API keys and authorization headers are redacted. The flag is recursive, so `aim --verbose`, `aim review -v`, `aim describe -v`, `aim explain -v`, `aim ask -v`, and `aim hook prepare -v` all use it.

**Examples:**
```bash
# Generate message for staged changes
aim commit

# Stage everything and generate message
aim commit --all

# Generate message to amend last commit
aim commit --amend

# Print the raw API response when a provider returns an unexpected body
aim commit -v
```

### `aim review`

Review a diff and print AI line comments. The default input is staged changes (`git diff --cached`), the same set `aim commit` reads.

**Options:**
- `--from <ref>` / `--to <ref>`: review the triple-dot range. That is the changes on `--to` since it diverged from `--from`. The two flags must be passed together.
- `--commit [rev]`: review the patch of one commit. With no revision, reviews the latest commit on `HEAD` (the same as `--commit HEAD`). Cannot be combined with `--from` / `--to`.
- `--branch`: review changes on the current `HEAD` since it diverged from the repository default branch. The diff is the triple-dot range `<default>...HEAD`. Do not combine it with `--from`, `--to`, or `--commit`. Omitting every range flag still reviews staged changes.
- `--first-commit`: review only the oldest commit that is on `HEAD` and not on the default branch. Do not combine it with `--from`, `--to`, `--commit`, or `--branch`.
- `--rule <file>`: extra rules text, appended to the built-in checklist.
- `--background "..."`: extra product context for the model.
- `--format text|json`: human-readable text (default) or a JSON array of comments.
- `--agent`: use a Microsoft Agent Framework review agent (`ChatClientAgent`) that may call `file_read`, `code_search`, and `report_progress`, and load file-based skills, before the final answer. On by default. The final answer is still the same JSON comment array.
- `--no-agent`: turn the review agent off. The diff is reviewed without those tools. Not with `--agent`.
- `--max-rounds <n>`: cap agent tool rounds (1–40). Overrides `maxreviewrounds`. With `--no-agent`, a valid value is ignored after a note on stderr.
- `--concurrency <n>`: how many groups to review at the same time when a diff is split (1–32). Default: `8`, or `reviewconcurrency`.
- `--timeout <minutes>`: optional limit on each review call, in minutes (1–60). Pass `0` for no limit. Default: no limit. When the flag is omitted, `reviewtimeoutminutes` is used (`0` means no limit). A positive limit also raises the HTTP timeout above the OpenAI client's about 100 second default.
- `--max-tokens-budget <n>`: optional cap on how much diff text is sent. Aim estimates tokens as the group diff length divided by 4. The first group is always sent. Aim does not start a later group when the estimate would pass this number. Comments from the groups that finished are still printed.
- `--preview`: print the files and groups that would be reviewed, then exit. Does not call the model and does not need an API key.
- `-v, --verbose`: print the raw AI API response on stderr, with API keys and authorization headers redacted.

Line numbers refer to the **new file** in the diff. Aim writes those numbers onto the diff before calling the model. It does not relocate comments afterward, so a line that does not match the file on disk is best-effort.

A diff that already fits in one model call stays one call. That is true when `maxdiffchars` is greater than 0 and the whole diff fits in that budget (default `80000`), or when `maxdiffchars` is `0` and the diff has at most 10 files. Splitting those reviews would add calls without covering more of the diff.

A larger diff is split by directory. Each group has at most 10 files. When `maxdiffchars` is greater than 0, each group also stays within that many characters. The groups run at the same time, for the review agent and for `--no-agent`. When a timeout is set, it covers every tool round in that group. With no timeout, a group is not stopped for taking too long.

A single file longer than 80% of `maxdiffchars` is skipped. Aim prints a warning on stderr and reviews the other files. One oversized file does not fail the run. If every file is oversized, the command exits with code 1. `maxdiffchars` of `0` does not skip files for size; a review with more than 10 files is still grouped by directory.

Comments from every finished group are combined. Duplicates are removed. `maxreviewcomments` applies to the combined list. Text and JSON both use that list. If some groups fail or time out, Aim keeps the comments from the groups that succeeded and writes the reason on stderr. The command fails when no group succeeds.

`diffnameonly=true` still sends one list of file names. A diff with no per-file `diff --git` headers also stays one call. For that call, Aim still warns and sends a prefix of the patch when it is longer than `maxdiffchars`, keeping whole files when they fit. If the budget cannot hold a hunk, it falls back to file names.

Each comment has `path`, `start_line`, `end_line`, `severity` (`critical`, `high`, `medium`, `low`), `category` (`bug`, `security`, `performance`, `maintainability`, `style`, `other`), `content`, and an optional `suggestion_code`. At most `maxreviewcomments` comments are printed (default 20). Set `reviewmodel` when review should use a different model than `model`.

A comment whose point is that the change breaks a common best practice is omitted when the project already follows that practice. Checked-in secrets or private keys, layout, style, and how config is stored are examples. Adding another file the same way, such as another private key under config when other private keys are already committed there, is not reported at any severity or category. A practice with no established example in the repository is still reported. A concrete defect that is not a project convention, such as a newly broken path or an injection the code did not already use as a pattern, is still reported. With the review agent on, the model is told to check `code_search` and `file_read` first, including the reviewed revision's tree for a commit or range, and to send independent lookups in one turn. With `--no-agent` the model cannot search, so it skips the comment only when the diff itself continues an already-tracked file or an already-present practice. A newly added file can still be reported in that mode.

By default, each group gets its own agent. A one-call review still uses one agent. `--no-agent` sends the same groups without tools. The agent may call these tools before that JSON array:

- `file_read` reads a repo-relative file. For `--commit` or `--first-commit`, it uses `git show` of that commit. For `--from`/`--to` or `--branch`, it uses `git show` of the head ref (`--to`, or `HEAD` for `--branch`). A staged review reads the working tree. Paths must stay inside the repository. A read returns at most 200 lines.
- `code_search` finds a fixed string (not a shell command and not a regular expression) and returns at most 80 lines. A worktree review searches with ngrep and stops at that cap. That includes untracked files that are not ignored. If `.ngrep/index` already exists it is used; otherwise ngrep scans. Aim does not build the index for you. A `--commit` or range review (`--from`/`--to`, `--branch`) uses `git grep` on that revision, because ngrep reads the filesystem and not a historical git tree.
- `report_progress` prints one short status line on stderr and returns immediately. It does not submit a review comment. The agent is instructed to call it with a half-sentence of plain language for a meaningful step (reading files, searching, loading a skill, or writing the final findings). That status can share a turn with the calls it describes. It does not need a turn of its own, and it does not make the other tools wait. The wording follows the code, its comments, and the user context. A long or multiline message is collapsed to a single line and capped.

When the model returns several tool calls in one response, Aim runs those calls at the same time and then continues with all of their results. The instructions tell the model to send independent `file_read`, `code_search`, and skill reads or scripts in that single turn, and to wait only when a later call needs an earlier result. This is separate from `--concurrency`, which is how many directory groups run at once. Same-turn parallelism still depends on the model emitting more than one tool call in that response. The request asks the provider to allow multiple tool calls; a provider may ignore that.

Tool progress is printed on stderr (`▶ file_read …`, `▶ code_search …`, `▶ report_progress …`, and `▶ run_skill_script …` when a skill script runs). Those lines share one lock, including when several groups run at once and when several tools from one turn run at once, so they do not tear. Tool text is truncated to `maxtoolresultchars` (default 12000). Agent rounds default to `maxreviewrounds` (10). `report_progress` is a status line, separate from that tool-text cap.

If the model stops on planning or status prose instead of the JSON array, Aim prints a short excerpt of that prose on stderr and continues the same conversation. The model can still call tools, and it must then return the JSON array. That continuation is bounded. If the JSON is still missing, the review fails and prints the raw response.

If a turn has no assistant text and no tool call, or the API returns no message at all, Aim stays on that same conversation and asks again. That retry is bounded separately from the prose continuation. `[]` is a finished review with nothing to report, not an empty response. If the empty replies continue, the review fails. When the API sent a finish reason, or the body had no message, the error says so.

Aim also registers a Microsoft Agent Framework `AgentSkillsProvider` when the review agent is on and it finds skill directories. `--no-agent` does not load skills. Discovery order is:

1. Paths in the repository's `.aim/config.json` (`skills`, then `skillspaths`). Each value may be a string or an array of strings. A string is split on `;`. Relative paths are relative to the git repository root.
2. `skillspaths` in Aim's user `config.ini`, also semicolon-separated.
3. `<repo>/.aim/skills` and `<repo>/skills`, when those directories exist.

Duplicate directories are skipped. The first skill name wins. A missing configured path is a warning on stderr; a missing default directory is ignored. Each directory is scanned for `SKILL.md` files (a skill folder directly under the directory).

`load_skill`, `read_skill_resource`, and `run_skill_script` do not ask for a second approval. Aim discovers `.py`, `.sh`, `.js`, `.cs`, and `.csx` scripts under the skill directory. The script path is passed on the process argument list, not through a shell. The working directory is the skill directory. Microsoft Agent Framework rejects script paths that leave that directory, including symlink escapes, and Aim checks the path again before starting the process.

When the file has no shebang, the extension selects the command:

| Extension | Command |
|-----------|---------|
| `.py` | `python3 <script> <args>` (`python` on Windows) |
| `.sh` | `/bin/sh <script> <args>` |
| `.js` | `node <script> <args>` |
| `.cs`, `.csx` | `dotnet run --file <script> -- <args>` |

The C# command is the .NET 11 file-based app host. Arguments after `--` are for the script, not for `dotnet`.

If the first line starts with `#!`, that interpreter is used instead of the table. Aim parses the line the way the kernel does: an absolute interpreter path, one optional argument, then the script path, then the user arguments. `#!/bin/sh` and `#!/usr/bin/env dotnet` are both accepted. The interpreter must exist, must be absolute, and must not contain `..`. A relative shebang is rejected.

This is not a container. A script runs as your user, inherits the environment, and can read files or use the network. Output is capped by `maxtoolresultchars`, and the process is stopped after 20 seconds, including C# compile time. Only point the review agent at skill directories you trust. Other script types, including `.ps1`, are not run.

```text
.aim/skills/explicit-errors/SKILL.md
.aim/skills/explicit-errors/references/notes.txt
.aim/skills/explicit-errors/scripts/check.sh
skills/api-contracts/SKILL.md
.aim/config.json
```

```json
{
  "skills": [".aim/skills", "../shared-skills"]
}
```

```markdown
---
name: explicit-errors
description: Flag swallowed exceptions in the diff.
---
Prefer an explicit error over an empty catch.
```

An empty diff prints a message and exits with code 1. A review that finds nothing to say exits 0.

**Default branch.** `--branch` and `--first-commit` choose the base ref locally. They do not contact the network. The remote they read is `origin` only.

1. `git symbolic-ref --quiet --short refs/remotes/origin/HEAD`, when that name points at a commit. After a normal clone this is usually `origin/main`.
2. Otherwise the first of `main`, `master`, `origin/main`, and `origin/master` that points at a commit.

If none of those refs exist, Aim exits and names the refs it tried. It also exits when the directory is not a git repository, or when `HEAD` is not a commit yet.

`--branch` then runs the same comparison as `--from <default> --to HEAD`.

`--first-commit` finds the merge base of that default ref and `HEAD`, then reviews the oldest commit in `merge-base..HEAD`. That commit is the first line of:

```bash
git rev-list --reverse "$(git merge-base <default> HEAD)"..HEAD
```

Do not add `--max-count=1` next to `--reverse`. Git applies the count first, so that prints the newest commit. If `HEAD` has no commit of its own since the merge base, Aim says so and exits. If the two histories never meet, it reports that there is no merge base.

**Examples:**
```bash
# Review staged changes
aim review

# Review the current branch against the default branch
aim review --branch

# Review only the first commit that is unique to this branch
aim review --first-commit

# Review commits on feature since it diverged from main
aim review --from main --to feature

# Review the latest commit
aim review --commit

# Review one commit
aim review --commit HEAD

# JSON for scripts
aim review --format json

# The review agent is on by default. Cap its tool rounds.
aim review --max-rounds 8

# Review the diff without tools
aim review --no-agent

# See which files and groups would be reviewed, without calling the model
aim review --branch --preview

# Review a large branch in parallel. No --timeout means no time limit.
aim review --branch --concurrency 8

# Stop starting later groups after an approximate token budget
aim review --branch --max-tokens-budget 80000

# The agent uses the same groups. Pass --timeout to cap each group, in minutes.
aim review --branch --concurrency 4 --timeout 10

# Product context and a local rules file
aim review --background "Payments service. Prefer explicit errors." --rule ./REVIEW.md

# After the review, preview suggestion_code and ask before writing it
aim review --apply

# Skip the prompt. Still does not commit or push
aim review --apply --yes

# Also create a local fixup commit. Nothing is pushed
aim review --apply --yes --commit-suggestions
```

`--apply` runs only after the review comments are printed. The patch preview is written to stderr so `--format json` stays a JSON array on stdout. `--yes` skips the confirmation. Without `--yes`, a terminal asks `Apply these suggestions to the worktree? [y/N]`. If standard input is not a terminal, Aim refuses to write unless `--yes` is set. `--commit-suggestions` then creates one local commit, `fixup: apply review suggestions`, and only when the index was clean before the apply. It does not amend, push, or force-push. `--apply` cannot be combined with `--preview`.

Suggestions are applied only when the path stays inside the repository, the file exists, and the cited lines are inside that file. Overlapping hunks, missing files, binary files, and paths such as `../` or `.git` are skipped and reported. Aim does not call the network again to apply the suggestions it just produced.

### `aim describe`

Write one document a person can paste: a pull request description, a changelog entry, or release notes. The diff target is the same as `aim review` (staged changes by default, plus `--branch`, `--from`/`--to`, `--commit`, and `--first-commit`).

This is not a review. The output is prose (markdown when that is the natural shape), not a JSON array of findings. Describe does not use the review agent. A diff that fits in one call is one model call. A diff Aim splits into groups is summarized per group, then rewritten into a single document. The group notes are not printed.

**Options:**
- `--kind pr|changelog|release`: what to write. The default is `pr`. `changelog` uses Added, Changed, and Fixed only for groups the diff actually contains. `release` leads with what a user should know and mentions a breaking change only when the diff shows one.
- `--preview`: print the files and groups, then exit. Does not call the model and does not need an API key.
- `--background`, `--timeout`, `--concurrency`, `--max-tokens-budget`: same ideas as review. `--timeout` defaults to no limit and does not read `reviewtimeoutminutes`. `--concurrency` defaults to `reviewconcurrency`.
- `-v, --verbose`: print the raw AI API response on stderr, with API keys and authorization headers redacted.

Describe uses `model`, `apikey`, `apiendpoint`, and `maxdiffchars`. It does not use `reviewmodel`.

```bash
aim describe
aim describe --kind changelog --branch
aim describe --kind release --from main --to HEAD
aim describe --commit --preview
```

### `aim explain`

Explain what changed and, when the diff or the surrounding code supports it, why. Same targeting flags as `aim describe` and `aim review`. This is not a review: it does not list bugs, security findings, or convention and style nits.

The agent is on by default and may call `file_read`, `code_search`, skills, and `report_progress`, the same tools as `aim review`. `--no-agent` sends the diff without those tools. `--max-rounds` works the same way. A split diff is explained in groups, then rewritten into one explanation. Only that explanation is printed. Group notes use the same completion check as the final explanation.

If the model stops on planning or status prose instead of the explanation, Aim prints a short excerpt of that prose on stderr and continues the same conversation. The model can still call tools, and the final message must be the explanation. That continuation is separate from an empty reply, and it is bounded. If the reply is still only a plan, explain fails and prints the raw response. It does not print the plan as the explanation. A one-line explanation, such as a rename, is a finished answer. `--max-rounds` stays at the review default (10). The cap ends one tool loop, including its last tool-free round. A plan at that point is continued on the same session, which starts another loop. `--no-agent` has no tool session to continue, so a plan is the same error.

**Options:**
- `--format text|json`: prose (default) or one JSON object, `{"summary","changes":[{"path","what","why"}]}`, for scripts. That object is not the review comment schema.
- `--agent` / `--no-agent`, `--max-rounds`, `--preview`, `--background`, `--timeout`, `--concurrency`, `--max-tokens-budget`.
- `-v, --verbose`: print the raw AI API response on stderr, with API keys and authorization headers redacted.

Explain uses `model`, not `reviewmodel`. `--timeout` does not read `reviewtimeoutminutes`.

```bash
aim explain
aim explain --commit
aim explain --branch --no-agent
aim explain --format json --from main --to HEAD
```

### `aim apply`

Apply `suggestion_code` from a file produced by `aim review --format json`. This command does not call the model and does not use the network.

```bash
aim apply review.json          # preview, then ask
aim apply review.json --yes    # preview, then write
aim apply review.json --preview
aim apply --yes --commit -     # JSON on stdin, then a local fixup commit
```

**Options:**
- `--yes`: skip the confirmation prompt. Documented as the non-interactive switch. Does not push.
- `--preview`: print the patch and exit without writing or asking.
- `--commit`: after a successful write, `git add` only the files that changed and `git commit -m "fixup: apply review suggestions"`. Off by default. Refuses when the index already has staged changes. Does not amend and does not push.

The same placement rules as `aim review --apply` apply: the path must stay inside the repo, the file must exist, and the cited lines must be inside the file. Anything else is skipped and reported.

### `aim ask`

Answer a question about the repository. This is not limited to the current diff and it is not a review. The final answer is prose.

If the model stops on planning or status prose instead of the answer, Aim prints a short excerpt on stderr and continues the same conversation. The model can still call tools, and the final message must be the answer. That continuation is bounded and separate from an empty reply. If the reply is still only a plan, ask fails and prints the raw response instead of using the plan as the answer. A short answer is finished. `--max-rounds` is the same cap as review. A plan returned when that cap ends the tool loop is continued on the same session. `--no-agent` has no tool session to continue, so a plan is an error.

```bash
aim ask "why is the diff annotated before the model sees it?"
aim ask "where is the default branch chosen?" --path Aim/Review
aim ask "what does file_read refuse to open?" --max-rounds 6 --no-agent
```

**Options:**
- `--path <path>`: repo-relative file or directory to focus on. Repeat for another path. The answer may still read other files when it needs them. A path outside the repository is rejected.
- `--agent`: on by default. Uses `file_read`, `code_search`, skills (`load_skill`, `read_skill_resource`, `run_skill_script`) when skills are configured, and `report_progress` on stderr.
- `--no-agent`: do not read or search the repo. Not with `--agent`.
- `--max-rounds <n>`: same 1–40 cap as review. Overrides `maxreviewrounds`.
- `--background`, `--timeout`: extra context, and an optional minute limit. `--timeout` does not read `reviewtimeoutminutes`.
- `-v, --verbose`: print the raw AI API response on stderr, with API keys and authorization headers redacted.

Ask uses `apikey`, `apiendpoint`, and `model`. It does not use `reviewmodel`. The answer follows the language of the code, its comments, and the question.

### `aim hook`

Install a `prepare-commit-msg` hook so an empty `git commit` can be filled by Aim. The hook does not push.

```bash
aim hook install
aim hook uninstall
```

`aim hook install` writes `.git/hooks/prepare-commit-msg` (or the directory from `git rev-parse --git-path hooks` when `core.hooksPath` is set). It refuses to replace a hook it did not write unless you pass `--force`. `aim hook uninstall` removes the file only when it contains the `aim-hook: prepare-commit-msg` marker.

The hook skips when git already has a message: `git commit -m`, `--amend`, a merge, a squash, or a template. It also skips when `AIM_COMMIT_HOOK` is already set, so it cannot call itself. A missing `aim` on `PATH` aborts the commit with a clear error. A missing API key aborts the commit and tells you to run `aim config --set apikey=...`.

Disable it without deleting your config:

```bash
aim hook uninstall
# or
chmod -x .git/hooks/prepare-commit-msg
```

`aim commit --hook --message-file <file>` writes a message and does not run `git commit`, even when `autocommit` is true. The installed hook calls `aim hook prepare`, which is the same write path. `aim commit` refuses to run `git commit` while `AIM_COMMIT_HOOK=1`. `aim hook prepare -v` prints the raw API response, with API keys and authorization headers redacted.

### `aim search`

Search file contents with [ngrep](https://github.com/huiyuanai709/ngrep), linked into Aim. Nothing is shelled out to an `ngrep` binary. Patterns are .NET regular expressions unless you pass `-F` / `--fixed-strings`.

```bash
aim search <pattern> [PATH...]
aim search index <path>
aim search watch <path>
aim search --files [PATH...]
```

`aim search <pattern> [PATH...]` is the same command as `aim search search`. Each path is a separate root. With no path, a terminal searches the working directory and a pipe searches stdin.

Search uses `<root>/.ngrep/index` when that index covers the path. It does not create the index. `aim search index <path>` builds or updates `<path>/.ngrep/index`. A later search then skips files the trigram index can reject. `aim search watch <path>` refreshes the index as the tree changes.

Ignore rules are ngrep's: `.gitignore`, `.ignore`, `.rgignore`, git `info/exclude`, and the global excludes file. `.git` and `.ngrep` stay skipped. Hidden names are skipped unless `--hidden`. A file with a NUL in the first 8 KiB is skipped unless `--binary` or `-a` / `--text`.

`aim search --help` lists the flags (`-F`, `-i`, `-S`, `-g`, `-t`, `-m`, `--no-column`, `--no-heading`, `--color never`, and the rest). Text output includes the column by default. `--no-column --no-heading` prints `path:line:text`. `--color auto` does not color a pipe.

The published binary is still one file per RID. SSE2, AVX2, and AVX-512 stay in that file and the scanner is chosen at runtime.

```bash
aim search index .
aim search TODO src
aim search -F 'a.b' .
aim search --files -g '*.cs'
```

### `aim config`

Manage configuration settings.

**Options:**
- `--show`: Display current configuration (default)
- `--set key=value`: Set a configuration value
- `--reset`: Reset to default configuration

**Configurable Settings:**

| Key | Description | Default                     |
|-----|-------------|-----------------------------|
| `apikey` | OpenAI API key | _(required)_                |
| `apiendpoint` | API endpoint URL | `https://api.openai.com/v1` |
| `model` | AI model to use | `gpt-4o`                    |
| `autocommit` | Auto-commit after generation | `false`                     |
| `maxsubjectlength` | Max characters in subject line | `72`                        |
| `diffnameonly` | Show only file names in diff | `false`                     |
| `maxdiffchars` | Size budget. `aim commit` falls back to file names above this. `aim review` keeps each call or group within it and splits a larger diff by directory. `0` = no character cap | `80000` |
| `reviewmodel` | Model for `aim review`. Empty uses `model`. `describe`, `explain`, and `ask` use `model` | _(empty)_ |
| `maxreviewcomments` | Maximum review comments to print | `20` |
| `maxreviewrounds` | Maximum review agent tool rounds | `10` |
| `maxtoolresultchars` | Maximum characters returned by one review tool | `12000` |
| `skillspaths` | Extra review agent skill directories, separated by `;`. Relative paths use the repository root | _(empty)_ |
| `reviewconcurrency` | Groups reviewed at the same time when a diff is split | `8` |
| `reviewtimeoutminutes` | Minutes to wait for each review call. `0` means no limit. A positive value also raises the HTTP timeout | `0` |

**Examples:**
```bash
# View current config
aim config --show

# Set API key
aim config --set apikey=sk-...

# Set multiple values at once
aim config --set apikey=sk-... model=gpt-4o maxdiffchars=80000

# Use a separate model for review and cap the comment count
aim config --set reviewmodel=gpt-4o maxreviewcomments=20 maxreviewrounds=10 maxtoolresultchars=12000

# Add skill directories for the review agent
aim config --set skillspaths=/opt/team-skills;../shared-skills

# Review at most four groups at once, and wait up to 10 minutes for each call
aim config --set reviewconcurrency=4 reviewtimeoutminutes=10

# Or repeat --set
aim config --set apikey=sk-... --set model=gpt-4o --set autocommit=true

# Enable auto-commit
aim config --set autocommit=true

# Use GPT-4
aim config --set model=gpt-4

# Reset to defaults
aim config --reset
```

## ⚙️ Configuration File

Configuration is stored in:
- **Windows**: `%APPDATA%\aim\config.ini`
- **Linux/Mac**: `~/.config/aim/config.ini`

Example `config.ini`:
```ini
[General]
ApiKey = your-api-key-here
ApiEndpoint = https://api.openai.com/v1
Model = gpt-4

[Behavior]
AutoCommit = false
AutoPush = false

[Rules]
MaxSubjectLength = 72
DiffNameOnly = false
MaxDiffChars = 80000

[Review]
ReviewModel =
MaxReviewComments = 20
MaxReviewRounds = 10
MaxToolResultChars = 12000
SkillsPaths =
ReviewConcurrency = 8
ReviewTimeoutMinutes = 0
```

## 🎯 Commit Message Rules

AIM generates commit messages following these conventions:

- ✅ **Imperative mood**: "Fix bug" not "Fixed bug"
- ✅ **Concise subject**: Under 72 characters by default
- ✅ **Semantic structure**: Clear subject line with optional detailed body
- ✅ **Issue references**: Automatically includes issue numbers when detected
- ✅ **Proper formatting**: Subject line separated from body by blank line

## 🔧 Technology Stack

- **.NET 11**: Native AOT compilation. Code search is the vendored [ngrep](https://github.com/huiyuanai709/ngrep) library (v0.20.0), SIMD scanners included
- **OpenAI SDK**: Official OpenAI .NET library (v2.14.0)
- **Microsoft Agent Framework**: `ChatClientAgent` for the `aim review`, `aim explain`, and `aim ask` tool loop (on by default; `--no-agent` turns it off), and `AgentSkillsProvider` for `SKILL.md` skills (v1.25.0). Microsoft.Extensions.AI is the chat client underneath that agent. `aim describe` is one model call, or group notes plus one document when the diff is split.
- **System.CommandLine**: Modern command-line parsing (v2.0.12)
- **Microsoft.Extensions.Configuration**: Robust configuration management

## 📋 Requirements

- .NET 11 SDK (`11.0.100` or a later 11.0 feature band; see `global.json`)
- Git installed and available in PATH
- OpenAI API key or compatible API endpoint

## GitHub Action

Aim does not run a model on its own pull requests. The example workflow is [docs/examples/aim-review.yml](docs/examples/aim-review.yml). Copy that file to `.github/workflows/aim-review.yml` in a repository you want reviewed, and copy [`.github/actions/aim-review`](.github/actions/aim-review) next to it (or call `huiyuanai709/Aim/.github/actions/aim-review` at a ref that contains the action).

The action runs `aim review --format json` on the pull request and posts the comments. `--no-agent` is the default so the runner does not execute skill scripts. Set the `agent` input to `true` to leave the agent on.

The workflow should set:

```yaml
permissions:
  contents: read
  pull-requests: write
```

Secrets:

- `AIM_API_KEY`: the model key. The example passes it as `api-key`. Do not commit a key.
- `GITHUB_TOKEN`: provided by Actions. It is enough to post the review when `pull-requests: write` is granted. You do not need a personal access token.

The `version` input downloads a release archive for the runner (`aim-linux-x64.tar.gz`, `aim-win-x64.zip`, `aim-osx-arm64.tar.gz`, or `aim-osx-x64.tar.gz`). `v1.12.0` already includes `aim review --format json`. To use a build that is not released yet, publish Aim yourself and pass `aim-path`.

Inline comments that GitHub rejects, because the line is not in the pull request diff, are posted as one summary comment instead. The action does not apply `suggestion_code` and does not push.

## 🤝 Contributing

Contributions are welcome! Please feel free to submit a Pull Request.

1. Fork the repository
2. Create your feature branch (`git checkout -b feature/amazing-feature`)
3. Commit your changes (`git commit -m 'Add some amazing feature'`)
4. Push to the branch (`git push origin feature/amazing-feature`)
5. Open a Pull Request

## 📝 License

This project is open source. Please check the LICENSE file for details.

## 🙏 Acknowledgments

- Built with [OpenAI](https://openai.com/) API
- Powered by [.NET](https://dot.net/)
- Inspired by the need for better commit messages everywhere

## 🐛 Troubleshooting

### "No changes to commit" / "No staged changes to review"
Make sure you've staged your changes with `git add` first, or use `aim commit --all`. For review, you can also pass `--branch`, `--from` and `--to`, `--commit`, or `--first-commit`.

### "API key is required"
Set your API key with: `aim config --set apikey=YOUR_KEY`

A `prepare-commit-msg` hook aborts `git commit` with the same error when the key is missing. Uninstall it with `aim hook uninstall`, or skip the hook for one commit by passing `-m`.

### "Refusing to modify the worktree without --yes"
`aim apply` and `aim review --apply` ask before they write. Pass `--yes` when standard input is not a terminal.

### "Error calling AI API"
Check your API endpoint and ensure your API key is valid. Verify network connectivity.

---

**Made with ❤️ by [huiyuanai709](https://github.com/huiyuanai709)**

*Stop writing boring commit messages. Let AI do it for you.* 🚀