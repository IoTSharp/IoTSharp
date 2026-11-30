#!/usr/bin/python3
"""将演示站 SonnetDB 的存储就绪状态发送到 Healthchecks.Cloud。"""

import json
import os
from pathlib import Path
import re
import sys
import urllib.error
import urllib.request


class RejectRedirects(urllib.request.HTTPRedirectHandler):
    """拒绝重定向，确保请求只到达配置的检查地址。"""

    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


READINESS_URL = "http://127.0.0.1:35080/healthz/ready"
STORAGE_CHECKS = ("relational_table_warmup", "segment_store_writable", "wal_writable")
GUID = r"[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}"
PING_URL = re.compile(rf"https://healthchecks\.cloud/i/{GUID}/ping/{GUID}")
HTTP = urllib.request.build_opener(urllib.request.ProxyHandler({}), RejectRedirects())


def unhealthy_storage_checks():
    """返回未通过或未出现在就绪报告中的存储检查。"""
    with HTTP.open(READINESS_URL, timeout=4) as response:
        if response.status != 200:
            raise ValueError("Unexpected readiness response")
        body = response.read(65537)
        if len(body) > 65536:
            raise ValueError("Readiness response too large")
        entries = json.loads(body)["entries"]
    return [name for name in STORAGE_CHECKS if entries.get(name, {}).get("status") != "Healthy"]


def main():
    credential_dir = os.environ.get("CREDENTIALS_DIRECTORY")
    if not credential_dir:
        print("SonnetDB heartbeat credential directory is missing", file=sys.stderr)
        return 2
    try:
        with (Path(credential_dir) / "ping-url").open(encoding="ascii") as credential:
            url = credential.read(512).strip()
        if not PING_URL.fullmatch(url):
            raise ValueError("Unexpected ping URL")
    except (OSError, ValueError):
        print("SonnetDB heartbeat credential is missing or invalid", file=sys.stderr)
        return 2

    try:
        failed_checks = unhealthy_storage_checks()
        healthy = not failed_checks
        detail = ", ".join(failed_checks) if failed_checks else "all storage checks healthy"
    except (OSError, ValueError, KeyError, TypeError, AttributeError) as error:
        healthy = False
        detail = f"readiness request failed ({type(error).__name__})"

    request = urllib.request.Request(url if healthy else url + "/fail", data=b"")
    try:
        with HTTP.open(request, timeout=8) as response:
            accepted = response.status == 200 and response.read(3) == b"OK"
    except urllib.error.HTTPError as error:
        print(f"SonnetDB heartbeat rejected with HTTP {error.code} ({detail})", file=sys.stderr)
        return 2
    except (OSError, ValueError) as error:
        print(f"SonnetDB heartbeat delivery failed ({type(error).__name__}; {detail})", file=sys.stderr)
        return 2

    if not accepted:
        print(f"SonnetDB heartbeat response was not HTTP 200 OK ({detail})", file=sys.stderr)
        return 2
    if not healthy:
        print(f"SonnetDB failure signal accepted by Healthchecks.Cloud ({detail})", file=sys.stderr)
        return 1
    print("SonnetDB heartbeat accepted by Healthchecks.Cloud (HTTP 200 OK; all storage checks healthy)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
