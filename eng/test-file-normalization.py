#!/usr/bin/env python3
# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

"""Run File binding checks against a read-only Linux FUSE directory with NFC lookup."""

import errno
import os
import stat
import sys
import tempfile
import unicodedata

import pyfuse3
import trio


class NormalizingDirectory(pyfuse3.Operations):
    name = "caf\u00e9.bin"
    alias_observed = False

    async def getattr(self, inode, ctx=None):
        entry = pyfuse3.EntryAttributes()
        entry.st_ino = inode
        entry.st_uid = os.getuid()
        entry.st_gid = os.getgid()
        entry.st_mode = stat.S_IFDIR | 0o555 if inode == pyfuse3.ROOT_INODE else stat.S_IFREG | 0o444
        entry.st_size = 0 if inode == pyfuse3.ROOT_INODE else 1
        entry.st_nlink = 1
        return entry

    async def lookup(self, parent_inode, name, ctx=None):
        if parent_inode != pyfuse3.ROOT_INODE or unicodedata.normalize("NFC", os.fsdecode(name)) != self.name:
            raise pyfuse3.FUSEError(errno.ENOENT)
        if name != os.fsencode(self.name):
            self.alias_observed = True
        return await self.getattr(2)

    async def opendir(self, inode, ctx):
        return inode

    async def readdir(self, fh, start_id, token):
        if not start_id:
            pyfuse3.readdir_reply(token, os.fsencode(self.name), await self.getattr(2), 1)

    async def open(self, inode, flags, ctx):
        return pyfuse3.FileInfo(fh=inode)

    async def read(self, fh, off, size):
        return b"*"[off:off + size]


async def run(command):
    with tempfile.TemporaryDirectory(prefix="xregistry-nfc-") as directory:
        peer = NormalizingDirectory()
        pyfuse3.init(peer, directory, pyfuse3.default_options | {"ro"})
        try:
            async with trio.open_nursery() as nursery:
                nursery.start_soon(pyfuse3.main)
                try:
                    result = await trio.run_process(command, env=os.environ | {"XREGISTRY_TEST_NFC": directory},
                                                    check=False)
                    if not result.returncode and not peer.alias_observed:
                        raise RuntimeError("The test command did not exercise the normalizing lookup.")
                    return result.returncode
                finally:
                    pyfuse3.terminate()
        finally:
            pyfuse3.close(unmount=True)


if __name__ == "__main__":
    if len(sys.argv) < 3 or sys.argv[1] != "--":
        raise SystemExit("Usage: python3 eng/test-file-normalization.py -- <test command>")
    sys.exit(trio.run(run, sys.argv[2:]))
