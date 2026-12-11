# Build environment only: compilers and tools. No game files, no project source.
# The source is cloned at run time by fetch_source, so script fixes don't need an image rebuild.
FROM ubuntu:24.04

ENV DEBIAN_FRONTEND=noninteractive
RUN apt-get update \
 && apt-get install -y --no-install-recommends \
        bash ca-certificates git python3 cmake ninja-build make \
        gcc-mingw-w64-x86-64 g++-mingw-w64-x86-64 \
 && rm -rf /var/lib/apt/lists/*

# TODO: project-specific tools. If the project needs clang-cl/MSVC, see the
# "Building Windows programs" section in docs/recipe-format.md.
