#!/usr/bin/env python
"""Download files from RemoteDesk servers over SFTP.

Usage: python rdcopy.py <relay|punch> <remotePath> <localPath>
       python rdcopy.py <relay|punch> --dir <remoteDir> <localDir>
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
    key, mode = sys.argv[1], sys.argv[2]
    client = paramiko.SSHClient()
    client.set_missing_host_key_policy(paramiko.AutoAddPolicy())
    client.connect(timeout=15, banner_timeout=15, auth_timeout=15, **host_config(key))
    sftp = client.open_sftp()

    if mode == "--dir":
        remote_dir, local_dir = sys.argv[3], sys.argv[4]
        os.makedirs(local_dir, exist_ok=True)
        for name in sorted(sftp.listdir(remote_dir)):
            rp = remote_dir.rstrip("/") + "/" + name
            try:
                st = sftp.stat(rp)
            except IOError:
                continue
            if not st.st_size:
                continue
            lp = os.path.join(local_dir, name)
            sftp.get(rp, lp)
            print(f"{name}\t{st.st_size}")
    else:
        if mode == "--file":
            remote, local = sys.argv[3], sys.argv[4]
        else:
            remote, local = mode, sys.argv[3]
        os.makedirs(os.path.dirname(local) or ".", exist_ok=True)
        sftp.get(remote, local)
        print(f"{remote} -> {local} ({os.path.getsize(local)} bytes)")

    sftp.close()
    client.close()
    return 0


if __name__ == "__main__":
    sys.exit(main())
