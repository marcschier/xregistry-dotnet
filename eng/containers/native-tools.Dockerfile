# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

FROM mcr.microsoft.com/dotnet/sdk@sha256:d50f6bd1a60bcc7a16eb0ea542e5663a7ddba5308a35f106c53e5c4465873831 AS sdk11

FROM mcr.microsoft.com/dotnet/sdk@sha256:e70cdb7f80b0348f5cb85f19a8f670fca061f033d57eed12fa003d58b0e06317
# Keep NativeAOT linking on Ubuntu 24.04 to match the runtime-deps image.
COPY --from=sdk11 /usr/share/dotnet /usr/share/dotnet
RUN apt-get update && apt-get install --yes --no-install-recommends clang zlib1g-dev python3 python-is-python3
