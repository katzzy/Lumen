"""Run with Paramiko and a fresh output directory, then pass that directory to Lumen.exe --sftp-smoke."""

import base64
import errno
import hashlib
import os
from pathlib import Path
import secrets
import socket
import sys
import threading
import time

import paramiko


root = (Path(sys.argv[1]) / "remote").resolve()
root.mkdir(parents=True, exist_ok=True)
(root / "example.txt").write_text("SFTP localhost fixture", encoding="utf-8")
(root / "folder").mkdir(exist_ok=True)
password = secrets.token_urlsafe(24)
key = paramiko.RSAKey.generate(2048)


class Login(paramiko.ServerInterface):
    def check_auth_password(self, username, supplied):
        return paramiko.AUTH_SUCCESSFUL if username == "lumen-test" and supplied == password else paramiko.AUTH_FAILED

    def check_channel_request(self, kind, channel_id):
        return paramiko.OPEN_SUCCEEDED if kind == "session" else paramiko.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED

    def check_channel_pty_request(self, *args):
        return True

    def check_channel_shell_request(self, channel):
        threading.Thread(target=self.shell, args=(channel,), daemon=True).start()
        return True

    @staticmethod
    def shell(channel):
        try:
            while channel.recv(4096):
                pass
        except EOFError:
            pass


class Files(paramiko.SFTPServerInterface):
    @staticmethod
    def local(path):
        result = (root / path.lstrip("/")).resolve()
        if not result.is_relative_to(root):
            raise OSError(errno.EACCES, "outside fixture")
        return result

    def list_folder(self, path):
        try:
            entries = []
            for file in self.local(path).iterdir():
                attrs = paramiko.SFTPAttributes.from_stat(file.stat())
                attrs.filename = file.name
                entries.append(attrs)
            return entries
        except OSError as exc:
            return paramiko.SFTPServer.convert_errno(exc.errno)

    def stat(self, path):
        try:
            return paramiko.SFTPAttributes.from_stat(self.local(path).stat())
        except OSError as exc:
            return paramiko.SFTPServer.convert_errno(exc.errno)

    lstat = stat

    def open(self, path, flags, attr):
        try:
            fd = os.open(self.local(path), flags | getattr(os, "O_BINARY", 0), 0o600)
            mode = "r+b" if flags & os.O_RDWR else "wb" if flags & os.O_WRONLY else "rb"
            file = os.fdopen(fd, mode)
            handle = paramiko.SFTPHandle(flags)
            handle.readfile = handle.writefile = file
            return handle
        except OSError as exc:
            return paramiko.SFTPServer.convert_errno(exc.errno)

    def rename(self, oldpath, newpath):
        return self.mutate(lambda: self.local(oldpath).rename(self.local(newpath)))

    def mkdir(self, path, attr):
        return self.mutate(lambda: self.local(path).mkdir())

    def rmdir(self, path):
        return self.mutate(lambda: self.local(path).rmdir())

    def remove(self, path):
        return self.mutate(lambda: self.local(path).unlink())

    @staticmethod
    def mutate(operation):
        try:
            operation()
            return paramiko.SFTP_OK
        except OSError as exc:
            return paramiko.SFTPServer.convert_errno(exc.errno)


def serve(connection):
    with paramiko.Transport(connection) as transport:
        transport.add_server_key(key)
        transport.set_subsystem_handler("sftp", paramiko.SFTPServer, Files)
        transport.start_server(server=Login())
        channels = []
        while transport.is_active():
            channel = transport.accept(0.4)
            if channel is not None:
                channels.append(channel)
            time.sleep(0.01)


with socket.socket() as server:
    server.bind(("127.0.0.1", 0))
    server.listen()
    digest = base64.b64encode(hashlib.sha256(key.asbytes()).digest()).decode().rstrip("=")
    fixture = Path(sys.argv[1]) / "fixture.txt"
    temporary = fixture.with_suffix(".tmp")
    temporary.write_text(f"{server.getsockname()[1]}\n{password}\nSHA256:{digest}\n", encoding="utf-8")
    temporary.replace(fixture)
    while True:
        connection, _ = server.accept()
        threading.Thread(target=serve, args=(connection,), daemon=True).start()
