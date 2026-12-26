#!/bin/sh
# Builds the native binary to dist/cgrep
cd "$(dirname "$0")" && dotnet publish -c Release -o dist --nologo -v q "$@"
