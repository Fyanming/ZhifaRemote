#!/usr/bin/env python
"""Upload a local file to a RemoteDesk server over SFTP.

Usage: python rdupload.py <relay|punch> <localPath> <remotePath>
"""
import sys
import paramiko

try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass

HOSTS = {
    "relay": dict(hostname="114.55.178.114", port=22266, username="root", password="luoboya666"),
    "punch": dict(hostname="47.114.87.165", port=22, username="admin", password="Fym123456"),
}


def main():
    if len(sys.argv) < 4:
        print(__doc__)
        return 2
    key, local, remote = sys.argv[1], sys.argv[2], sys.argv[3]
    client = paramiko.SSHClient()
    client.set_missing_host_key_policy(paramiko.AutoAddPolicy())
    client.connect(timeout=15, banner_timeout=15, auth_timeout=15, **HOSTS[key])
    sftp = client.open_sftp()
    sftp.put(local, remote)
    st = sftp.stat(remote)
    print(f"uploaded {local} -> {remote} ({st.st_size} bytes)")
    sftp.close()
    client.close()
    return 0


if __name__ == "__main__":
    sys.exit(main())
