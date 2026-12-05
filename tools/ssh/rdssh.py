#!/usr/bin/env python
"""Tiny SSH runner for RemoteDesk servers.

Usage:
  python rdssh.py <relay|punch> "<cmd shell command>"
  python rdssh.py <relay|punch> --ps "<powershell script>"
"""
import base64
import sys
import paramiko

try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    sys.stderr.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass

HOSTS = {
    "relay": dict(hostname="114.55.178.114", port=22266, username="root", password="luoboya666"),
    "punch": dict(hostname="47.114.87.165", port=22, username="admin", password="Fym123456"),
}


def main():
    if len(sys.argv) < 3:
        print(__doc__)
        return 2
    key = sys.argv[1]
    if sys.argv[2] == "--ps":
        script = sys.argv[3]
        script = (
            "$ProgressPreference='SilentlyContinue';"
            "[Console]::OutputEncoding=[System.Text.Encoding]::UTF8;"
            "$OutputEncoding=[System.Text.Encoding]::UTF8;\n" + script
        )
        enc = base64.b64encode(script.encode("utf-16-le")).decode()
        cmd = f'powershell -NoProfile -ExecutionPolicy Bypass -EncodedCommand {enc}'
    else:
        cmd = sys.argv[2]
    cfg = HOSTS[key]
    client = paramiko.SSHClient()
    client.set_missing_host_key_policy(paramiko.AutoAddPolicy())
    client.connect(timeout=15, banner_timeout=15, auth_timeout=15, **cfg)
    stdin, stdout, stderr = client.exec_command(cmd, timeout=180)
    out = stdout.read().decode("utf-8", "replace")
    err = stderr.read().decode("utf-8", "replace")
    code = stdout.channel.recv_exit_status()
    print(out)
    if err.strip():
        print("--- stderr ---")
        print(err)
    print(f"--- exit {code} ---")
    client.close()
    return 0


if __name__ == "__main__":
    sys.exit(main())
