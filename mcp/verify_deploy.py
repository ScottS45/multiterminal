"""Verify and synchronize the customized MCP adapter using the local protocol inventory."""

import argparse
from contextlib import contextmanager
import json
import os
from pathlib import Path
from queue import Empty, Queue
import shutil
import subprocess
from threading import Thread
from time import monotonic
from uuid import uuid4

@contextmanager
def adapter_session(index, env=None):
    """Use stdio and bound each exchange without starting MultiTerminal or a model."""
    with subprocess.Popen(
        ["node", str(index)], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
        env=dict(os.environ, **(env or {})), text=True, encoding="utf-8", creationflags=subprocess.CREATE_NO_WINDOW,
    ) as process:
        replies = Queue()

        def read_replies():
            for line in process.stdout:
                replies.put(line)
            replies.put(None)

        reader = Thread(target=read_replies, daemon=True)
        reader.start()
        sequence = 0

        def exchange(method, params=None, notification=False):
            nonlocal sequence
            sequence += 1
            message = dict(jsonrpc="2.0", method=method, params=params or {})
            if not notification:
                message["id"] = sequence
            process.stdin.write(json.dumps(message) + "\n")
            process.stdin.flush()
            if notification:
                return None
            deadline = monotonic() + 5
            while True:
                remaining = deadline - monotonic()
                try:
                    line = replies.get(timeout=max(0, remaining))
                except Empty as error:
                    raise ValueError(f"MCP {method} timed out for {index}") from error
                if line is None:
                    raise ValueError(f"MCP adapter exited during {method}: {index}")
                response = json.loads(line)
                if response.get("id") != sequence:
                    if remaining <= 0:
                        raise ValueError(f"MCP {method} timed out for {index}")
                    continue
                if "error" in response:
                    raise ValueError(f"MCP {method} failed for {index}: {response['error']}")
                return response["result"]

        try:
            exchange("initialize", dict(protocolVersion="2024-11-05", capabilities={},
                                        clientInfo=dict(name="multiterminal-deploy", version="1.0")))
            exchange("notifications/initialized", notification=True)
            yield exchange
        finally:
            process.stdin.close()
            try:
                process.wait(timeout=2)
            except subprocess.TimeoutExpired:
                process.terminate()
                process.wait(timeout=5)
            reader.join(timeout=1)


def inventory(index):
    tools = {}
    cursors = set()
    cursor = None
    with adapter_session(index) as exchange:
        while True:
            page = exchange("tools/list", {"cursor": cursor} if cursor else {})
            for tool in page["tools"]:
                name = tool["name"]
                if name in tools:
                    raise ValueError(f"Duplicate MCP tool {name}")
                tools[name] = tool
            cursor = page.get("nextCursor")
            if not cursor:
                break
            if cursor in cursors:
                raise ValueError("MCP tools/list returned a repeated cursor")
            cursors.add(cursor)
    if not tools:
        raise ValueError(f"No tools reported by {index}")
    return tools


def verify(mode, source, live, allowed_removals):
    if source == live:
        raise ValueError("Maintained and deployed indexes must be distinct.")
    for file in ("package.json", "package-lock.json"):
        if (source.parent / file).read_bytes() != (live.parent / file).read_bytes():
            raise ValueError(f"MCP {file} differs. Reconcile locked dependencies before synchronizing.")

    old_content = live.read_bytes()
    maintained_content = source.read_bytes()
    previous = inventory(live)
    expected = inventory(source)
    removed = sorted(previous.keys() - expected.keys())
    added = sorted(expected.keys() - previous.keys())
    if removed != sorted(set(allowed_removals)):
        raise ValueError(f"MCP removal check failed. Candidate removes: {', '.join(removed) or '(none)'}")

    if mode == "check" or old_content == maintained_content:
        if previous != expected or old_content != maintained_content:
            raise ValueError("Deployed MCP tool definitions or adapter bytes differ from maintained source.")
    else:
        # Same-volume snapshot uses the live dependency tree before replacing the current adapter.
        stage = live.with_name(f".adapter-stage-{uuid4().hex}.mjs")
        rollback = live.with_name(f".adapter-rollback-{uuid4().hex}.mjs")
        restore_pending = False
        try:
            shutil.copyfile(source, stage)
            shutil.copyfile(live, rollback)
            if stage.read_bytes() != maintained_content or inventory(stage) != expected:
                raise ValueError("Staged MCP adapter differs from the maintained source or tool definitions.")
            if rollback.read_bytes() != old_content or live.read_bytes() != old_content:
                raise ValueError("The installed MCP adapter changed during verification.")
            stage.replace(live)
            restore_pending = True
            if live.read_bytes() != maintained_content or inventory(live) != expected:
                raise ValueError("Deployed MCP adapter differs after synchronization.")
            restore_pending = False
        except BaseException:
            if restore_pending:
                rollback.replace(live)
                restore_pending = False
            raise
        finally:
            stage.unlink(missing_ok=True)
            if not restore_pending:
                rollback.unlink(missing_ok=True)

    return dict(mode=mode, previous=len(previous), deployed=len(expected), added=added, removed=removed)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=("check", "sync"))
    parser.add_argument("source", type=Path)
    parser.add_argument("live", type=Path)
    parser.add_argument("allowed_removals", nargs="*")
    args = parser.parse_args()
    try:
        receipt = verify(args.mode, args.source.resolve(), args.live.resolve(), args.allowed_removals)
    except (OSError, ValueError) as error:
        parser.exit(1, f"{error}\n")
    print(json.dumps(receipt))


if __name__ == "__main__":
    main()
