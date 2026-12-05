#!/usr/bin/env python
"""通过 SSH 执行远程运维命令。

用法：
  export RD_SSH_RELAY_PASSWORD / RD_SSH_PUNCH_PASSWORD
  python rdssh.py <relay|punch> "<cmd shell command>"
  python rdssh.py <relay|punch> --ps "<powershell script>"

主机、端口、用户名从环境变量读取，不要把真实口令写入仓库：
  RD_SSH_RELAY_HOST / RD_SSH_RELAY_PORT / RD_SSH_RELAY_USER
  RD_SSH_PUNCH_HOST / RD_SSH_PUNCH_PORT / RD_SSH_PUNCH_USER
"""
import base64
import os
import sys
import paramiko

try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    sys.stderr.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass


def host_config(key):
    prefix = f"RD_SSH_{key.upper()}_"
    host = os.environ.get(prefix + "HOST")
    user = os.environ.get(prefix + "USER")
    password = os.environ.get(prefix + "PASSWORD")
    if not host or not user or not password:
        raise SystemExit(f"请设置 {prefix}HOST、{prefix}USER、{prefix}PASSWORD")
    return dict(
        hostname=host,
        port=int(os.environ.get(prefix + "PORT", "22")),
        username=user,
        password=password,
    )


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
    client = paramiko.SSHClient()
    client.set_missing_host_key_policy(paramiko.AutoAddPolicy())
    client.connect(timeout=15, banner_timeout=15, auth_timeout=15, **host_config(key))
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
