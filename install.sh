#!/bin/sh
set -eu

if [ "$#" -ne 1 ]; then
    echo "Usage: ./install.sh NEW_DIRECTORY" >&2
    exit 2
fi
source_dir=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
destination=$1
mkdir -- "$destination"
for file in ps5_vm.py 'Open VM.command' README.md; do
    cp -p -- "$source_dir/$file" "$destination/"
done
printf 'Installed PS5-VM in %s\n' "$destination"
