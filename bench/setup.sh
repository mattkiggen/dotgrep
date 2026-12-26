#!/bin/sh
# Builds the benchmark corpora (about 2 GB) in bench/data from the macOS SDK that ships with Xcode.
set -e
cd "$(dirname "$0")"; mkdir -p data; cd data
[ -d sdk ] || cp -R "$(xcrun --show-sdk-path)/" sdk
[ -f big.txt ] && exit 0
find sdk -type f \( -name '*.h' -o -name '*.swiftinterface' -o -name '*.[1-9]' -o -name '*.pm' -o -name '*.rb' \) -print0 | sort -z | xargs -0 cat > one.txt
for i in 1 2 3 4; do cat one.txt; done > big.txt
rm one.txt
