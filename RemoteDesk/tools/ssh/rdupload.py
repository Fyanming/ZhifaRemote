#!/usr/bin/env python
"""Upload a local file to a RemoteDesk server over SFTP.

Usage: python rdupload.py <relay|punch> <localPath> <remotePath>
"""
import os
import sys
import paramiko

try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass

def host_config(key):
    prefix = f"RD_SSH_{key.upper()}_"
    host, user, password = (os.environ.get(prefix + n) for n in ("HOST", "USER", "PASSWORD"))
    if not host or not user or not password:
        raise SystemExit(f"请设置 {prefix}HOST、{prefix}USER、{prefix}PASSWORD")
    return dict(hostname=host, port=int(os.environ.get(prefix + "PORT", "22")),
                username=user, password=password)


def main():
    if len(sys.argv) < 4:
        print(__doc__)
        return 2
    key, local, remote = sys.argv[1], sys.argv[2], sys.argv[3]
    client = paramiko.SSHClient()
    client.set_missing_host_key_policy(paramiko.AutoAddPolicy())
    client.connect(timeout=15, banner_timeout=15, auth_timeout=15, **host_config(key))
    sftp = client.open_sftp()
    sftp.put(local, remote)
    st = sftp.stat(remote)
    print(f"uploaded {local} -> {remote} ({st.st_size} bytes)")
    sftp.close()
    client.close()
    return 0


if __name__ == "__main__":
    sys.exit(main())
