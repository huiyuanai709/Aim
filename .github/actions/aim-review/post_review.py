#!/usr/bin/env python3
"""Post aim review --format json comments on a pull request.

Uses only the Python standard library. GITHUB_TOKEN is read from the
environment and is never printed.
"""

import json
import os
import sys
import urllib.error
import urllib.request


def main() -> int:
    if len(sys.argv) != 5:
        print("usage: post_review.py <json> <owner/repo> <pr> <sha>", file=sys.stderr)
        return 1

    path, repo, pr, sha = sys.argv[1:]
    token = os.environ.get("GITHUB_TOKEN", "").strip()
    if not token:
        print("Error: GITHUB_TOKEN is required to post review comments.", file=sys.stderr)
        return 1

    try:
        with open(path, encoding="utf-8") as handle:
            raw = handle.read()
    except OSError as exc:
        print(f"Error: Could not read review JSON: {exc}", file=sys.stderr)
        return 1

    try:
        data = json.loads(raw) if raw.strip() else []
    except json.JSONDecodeError as exc:
        print(f"Error: aim review JSON could not be parsed: {exc}", file=sys.stderr)
        return 1

    if isinstance(data, dict) and isinstance(data.get("comments"), list):
        data = data["comments"]
    if not isinstance(data, list):
        print("Error: aim review JSON must be an array of comments.", file=sys.stderr)
        return 1

    inline = []
    lines = []
    for item in data:
        if not isinstance(item, dict):
            continue
        body = format_body(item)
        file_path = str(item.get("path") or "").strip()
        end = item.get("end_line", item.get("start_line"))
        start = item.get("start_line")
        summary = body.split("\n", 1)[0]
        lines.append(f"- `{file_path or '?'}`: {summary}")
        if not file_path or not isinstance(end, int) or end < 1:
            continue
        comment = {"path": file_path, "line": end, "side": "RIGHT", "body": body}
        if isinstance(start, int) and 1 <= start < end:
            comment["start_line"] = start
            comment["start_side"] = "RIGHT"
        inline.append(comment)

    if not inline:
        return post_issue_comment(token, repo, pr, summary_body(lines, posted=False))

    status, text = request(
        token,
        f"/repos/{repo}/pulls/{pr}/reviews",
        {
            "commit_id": sha,
            "event": "COMMENT",
            "body": "Aim review",
            "comments": inline,
        },
    )
    if status in (200, 201):
        print(f"Posted {len(inline)} review comment(s).")
        return 0

    print(
        f"Inline review was not posted (HTTP {status}). Falling back to one summary comment.",
        file=sys.stderr,
    )
    if text:
        print(text[:2000], file=sys.stderr)
    note = (
        "\n\nGitHub did not accept the inline comments. "
        "They have to sit on lines that are part of the pull request diff."
    )
    return post_issue_comment(token, repo, pr, summary_body(lines, posted=False) + note)


def format_body(item: dict) -> str:
    severity = str(item.get("severity") or "note")
    category = str(item.get("category") or "other")
    content = str(item.get("content") or "").strip()
    parts = [f"**{severity}** `{category}`", "", content]
    suggestion = item.get("suggestion_code")
    if isinstance(suggestion, str) and suggestion.strip() and "```" not in suggestion:
        parts.extend(["", "```suggestion", suggestion.rstrip("\n"), "```"])
    return "\n".join(parts).strip() + "\n"


def summary_body(lines: list[str], posted: bool) -> str:
    if not lines:
        return "Aim review finished and found nothing to report.\n"
    heading = "Aim review" if posted else "Aim review (summary)"
    return heading + "\n\n" + "\n".join(lines) + "\n"


def post_issue_comment(token: str, repo: str, pr: str, body: str) -> int:
    status, text = request(
        token,
        f"/repos/{repo}/issues/{pr}/comments",
        {"body": body},
    )
    if status in (200, 201):
        print("Posted a pull request comment.")
        return 0
    print(f"Error: Could not post a pull request comment (HTTP {status}).", file=sys.stderr)
    if text:
        print(text[:2000], file=sys.stderr)
    return 1


def request(token: str, route: str, payload: dict) -> tuple[int, str]:
    api = os.environ.get("GITHUB_API_URL", "https://api.github.com").rstrip("/")
    data = json.dumps(payload).encode("utf-8")
    req = urllib.request.Request(
        api + route,
        data=data,
        method="POST",
        headers={
            "Authorization": f"Bearer {token}",
            "Accept": "application/vnd.github+json",
            "Content-Type": "application/json",
            "X-GitHub-Api-Version": "2022-11-28",
            "User-Agent": "aim-review-action",
        },
    )
    try:
        with urllib.request.urlopen(req) as response:
            return response.status, response.read().decode("utf-8", errors="replace")
    except urllib.error.HTTPError as exc:
        detail = exc.read().decode("utf-8", errors="replace")
        return exc.code, detail


if __name__ == "__main__":
    sys.exit(main())
